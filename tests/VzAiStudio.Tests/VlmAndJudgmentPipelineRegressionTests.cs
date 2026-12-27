using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Classification;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Inference;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Tooling;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Core.VlmDetection;
using VzAiStudio.Sdk;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// VLM 檢測與多模組綜合判定管線端到端實測回歸測試：
/// 1. FactoryResultMapper 的 VLM 檢測與檢測依已保存閾值與 NMS 過濾低分雜訊框。
/// 2. JudgmentSampleBuilder 讀取上游多視圖快取並將檢測／VLM／定位座標映回原圖，同時套用已保存閾值。
/// 3. JudgmentSampleBuilder 支援多視圖分類／非監督分類匯總與非監督分割保存閾值。
/// 4. SdkFlowPipeline（CPU-only）載入檢測／分類類別調色盤名稱，讓綜合判定依真實類別名稱正確判定 OK／NG。
/// </summary>
public sealed class VlmAndJudgmentPipelineRegressionTests
{
    [Fact]
    public void FactoryResultMapper_VlmAndDetection_ApplySavedThresholds()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("工廠閾值過濾");
        var inputId = project.Flow.Nodes.First(n => n.TypeId == ToolRegistry.InputTypeId).Id;
        var vlmNode = AddNode(tmp.Session, project, "vlm-detection", "VLM檢測", inputId);
        var detNode = AddNode(tmp.Session, project, "detection", "缺陷檢測", inputId);

        var vlmDoc = tmp.Session.VlmDetections.LoadOrCreate(project, vlmNode.Id);
        vlmDoc.Palette.Classes = [new VlmLabelClass { Id = 1, Name = "生鏽", Color = "#E74C3C", Prompt = "rust" }];
        tmp.Session.VlmDetections.SaveDocument(project.RootPath, vlmDoc);

        tmp.Session.VlmTraining.SavePrediction(project.RootPath, vlmNode.Id, new VlmPredictionCache
        {
            ImageId = "fac01",
            Width = 200,
            Height = 200,
            ElapsedMs = 5.5,
            RawBoxes =
            [
                new VlmBox { ClassId = 1, ClassName = "生鏽", X = 10, Y = 20, Width = 30, Height = 25, Score = 0.08 }
            ]
        });

        // 預設閾值 0.30：0.08 雜訊框應被過濾並判 OK
        var vlmCfg = new VlmInferConfig { Backend = VlmBackendKind.LocalLibTorchAdapter };
        VlmTrainingService.EnsureClassFilters(vlmCfg, vlmDoc.Palette);
        tmp.Session.VlmTraining.SaveThresholds(project.RootPath, vlmNode.Id, vlmCfg);

        var vlmOk = FactoryResultMapper.FromInference(tmp.Session, project, vlmNode, "fac01",
            new NativeCallResult { Success = true, Message = "ok" });
        Assert.True(vlmOk.Success);
        Assert.True(vlmOk.PredictedOk);
        Assert.Equal("OK", vlmOk.PredictedClass);
        Assert.Empty(vlmOk.Items);

        // 調低閾值至 0.05：應保留該框並判 NG
        vlmCfg.ClassFilters[0].ScoreThreshold = 0.05;
        tmp.Session.VlmTraining.SaveThresholds(project.RootPath, vlmNode.Id, vlmCfg);
        var vlmNg = FactoryResultMapper.FromInference(tmp.Session, project, vlmNode, "fac01",
            new NativeCallResult { Success = true, Message = "ok" });
        Assert.True(vlmNg.Success);
        Assert.False(vlmNg.PredictedOk);
        Assert.Equal("生鏽", vlmNg.PredictedClass);
        Assert.Single(vlmNg.Items);

        // 檢測模組同樣應依保存閾值過濾
        var detDoc = tmp.Session.Detections.LoadOrCreate(project, detNode.Id);
        detDoc.Palette.Classes = [new DetectionLabelClass { Id = 1, Name = "牙傷", Color = "#F39C12" }];
        tmp.Session.Detections.SaveDocument(project.RootPath, detDoc);
        tmp.Session.DetectionTraining.SavePrediction(project.RootPath, detNode.Id, new DetectionPredictionCache
        {
            ImageId = "fac01",
            Width = 200,
            Height = 200,
            ElapsedMs = 4.2,
            RawBoxes = [new DetectionBox { ClassId = 1, X = 12, Y = 14, Width = 20, Height = 20, Score = 0.12 }]
        });
        tmp.Session.DetectionTraining.SaveThresholds(project.RootPath, detNode.Id, new DetectionInferConfig { ConfidenceThreshold = 0.40 });
        var detOk = FactoryResultMapper.FromInference(tmp.Session, project, detNode, "fac01",
            new NativeCallResult { Success = true, Message = "ok" });
        Assert.True(detOk.PredictedOk);
        Assert.Empty(detOk.Items);
    }

    [Fact]
    public void JudgmentSampleBuilder_MultiViewDetectionAndVlm_MapsBoxesToOriginalCoordsAndAppliesThresholds()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("綜合判定多視圖映回");
        var inputId = project.Flow.Nodes.First(n => n.TypeId == ToolRegistry.InputTypeId).Id;
        var vcNode = AddNode(tmp.Session, project, ToolRegistry.ViewConverterTypeId, "視圖轉換", inputId);
        var detNode = AddNode(tmp.Session, project, "detection", "缺陷檢測", vcNode.Id);
        var vlmNode = AddNode(tmp.Session, project, "vlm-detection", "VLM檢測", vcNode.Id);
        var imgId = "img01";

        // 設定 2 個已套用視圖：左 ROI (80,60,100x80)、右 ROI (220,100,100x80)
        var vcDoc = tmp.Session.ViewConverters.LoadOrCreate(project, vcNode.Id);
        vcDoc.Images[imgId] = new ImageViewState
        {
            ImageId = imgId,
            Views =
            [
                new ViewItem { ViewId = "v1", Cx = 130, Cy = 100, Width = 100, Height = 80, AngleDeg = 0 },
                new ViewItem { ViewId = "v2", Cx = 270, Cy = 140, Width = 100, Height = 80, AngleDeg = 0 }
            ]
        };
        vcDoc.Applied = true;
        vcDoc.LastApplied =
        [
            new AppliedViewSnapshot { ImageId = imgId, Views = vcDoc.Images[imgId].Views.Select(v => v.Clone()).ToList() }
        ];
        tmp.Session.ViewConverters.Save(project.RootPath, vcDoc);

        // 檢測調色盤 + 閾值 0.5 + 兩視圖快取（含一筆 0.1 雜訊與一筆 0.85 真實框）
        var detDoc = tmp.Session.Detections.LoadOrCreate(project, detNode.Id);
        detDoc.Palette.Classes = [new DetectionLabelClass { Id = 1, Name = "生鏽", Color = "#E74C3C" }];
        tmp.Session.Detections.SaveDocument(project.RootPath, detDoc);
        tmp.Session.DetectionTraining.SaveThresholds(project.RootPath, detNode.Id, new DetectionInferConfig { ConfidenceThreshold = 0.50 });
        tmp.Session.DetectionTraining.SavePrediction(project.RootPath, detNode.Id, new DetectionPredictionCache
        {
            ImageId = UpstreamViewResolver.MakeSampleId(imgId, "v1"),
            Width = 100,
            Height = 80,
            RawBoxes = [new DetectionBox { ClassId = 1, X = 10, Y = 5, Width = 20, Height = 15, Score = 0.10 }]
        });
        tmp.Session.DetectionTraining.SavePrediction(project.RootPath, detNode.Id, new DetectionPredictionCache
        {
            ImageId = UpstreamViewResolver.MakeSampleId(imgId, "v2"),
            Width = 100,
            Height = 80,
            RawBoxes = [new DetectionBox { ClassId = 1, X = 15, Y = 10, Width = 30, Height = 20, Score = 0.85 }]
        });

        // VLM 調色盤 + 兩視圖快取
        var vlmDoc = tmp.Session.VlmDetections.LoadOrCreate(project, vlmNode.Id);
        vlmDoc.Palette.Classes = [new VlmLabelClass { Id = 1, Name = "牙傷", Color = "#F39C12", Prompt = "thread" }];
        tmp.Session.VlmDetections.SaveDocument(project.RootPath, vlmDoc);
        var vlmCfg = new VlmInferConfig();
        VlmTrainingService.EnsureClassFilters(vlmCfg, vlmDoc.Palette);
        tmp.Session.VlmTraining.SaveThresholds(project.RootPath, vlmNode.Id, vlmCfg);
        tmp.Session.VlmTraining.SavePrediction(project.RootPath, vlmNode.Id, new VlmPredictionCache
        {
            ImageId = UpstreamViewResolver.MakeSampleId(imgId, "v1"),
            Width = 100,
            Height = 80,
            RawBoxes = [new VlmBox { ClassId = 1, ClassName = "牙傷", X = 10, Y = 12, Width = 25, Height = 18, Score = 0.72 }]
        });

        var sample = JudgmentSampleBuilder.Build(project, project.Flow, imgId,
            new JudgmentImage { Width = 400, Height = 300, GrayPixels = new byte[400 * 300] });

        var detRegion = Assert.Single(sample.GetRegions(detNode.Id));
        Assert.Equal("生鏽", detRegion.ClassName);
        Assert.Equal(235, detRegion.X, 1); // 220 + 15
        Assert.Equal(110, detRegion.Y, 1); // 100 + 10

        var vlmRegion = Assert.Single(sample.GetRegions(vlmNode.Id));
        Assert.Equal("牙傷", vlmRegion.ClassName);
        Assert.Equal(90, vlmRegion.X, 1); // 80 + 10
        Assert.Equal(72, vlmRegion.Y, 1); // 60 + 12
    }

    [Fact]
    public void JudgmentSampleBuilder_MultiViewClassifyAndLocationCache_WorksCorrectly()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("多視圖分類與定位快取");
        var inputId = project.Flow.Nodes.First(n => n.TypeId == ToolRegistry.InputTypeId).Id;
        var vcNode = AddNode(tmp.Session, project, ToolRegistry.ViewConverterTypeId, "視圖轉換", inputId);
        var clsNode = AddNode(tmp.Session, project, "classify", "螺絲分類", vcNode.Id);
        var locNode = AddNode(tmp.Session, project, "location", "螺絲定位", vcNode.Id);
        var unsegNode = AddNode(tmp.Session, project, "unsuper-segment", "非監督分割", inputId);
        var imgId = "img02";

        var vcDoc = tmp.Session.ViewConverters.LoadOrCreate(project, vcNode.Id);
        vcDoc.Images[imgId] = new ImageViewState
        {
            ImageId = imgId,
            Views =
            [
                new ViewItem { ViewId = "v1", Cx = 100, Cy = 100, Width = 80, Height = 80, AngleDeg = 0 },
                new ViewItem { ViewId = "v2", Cx = 240, Cy = 120, Width = 80, Height = 80, AngleDeg = 0 }
            ]
        };
        vcDoc.Applied = true;
        vcDoc.LastApplied =
        [
            new AppliedViewSnapshot { ImageId = imgId, Views = vcDoc.Images[imgId].Views.Select(v => v.Clone()).ToList() }
        ];
        tmp.Session.ViewConverters.Save(project.RootPath, vcDoc);

        // 分類兩視圖：v1=OK, v2=NG_Rust -> 應優先回傳 NG_Rust
        var clsDoc = tmp.Session.Classifications.LoadOrCreate(project, clsNode.Id);
        clsDoc.Palette.Classes =
        [
            new ClassificationLabelClass { Id = 1, Name = "OK", Color = "#2ECC71" },
            new ClassificationLabelClass { Id = 2, Name = "NG_Rust", Color = "#E74C3C" }
        ];
        tmp.Session.Classifications.SaveDocument(project.RootPath, clsDoc);
        tmp.Session.ClassificationTraining.SavePrediction(project.RootPath, clsNode.Id, new ClassificationPredictionCache
        {
            ImageId = UpstreamViewResolver.MakeSampleId(imgId, "v1"),
            PredictedClassId = 1,
            Confidence = 0.95
        });
        tmp.Session.ClassificationTraining.SavePrediction(project.RootPath, clsNode.Id, new ClassificationPredictionCache
        {
            ImageId = UpstreamViewResolver.MakeSampleId(imgId, "v2"),
            PredictedClassId = 2,
            Confidence = 0.82
        });

        // 定位快取：v2 內 (20, 15) 應映回原圖 (220, 95)
        var locDoc = tmp.Session.Locations.LoadOrCreate(project, locNode.Id);
        locDoc.Palette.Classes = [new LocationLabelClass { Id = 1, Name = "螺絲頭", Color = "#3498DB" }];
        tmp.Session.Locations.SaveDocument(project.RootPath, locDoc);
        tmp.Session.LocationTraining.SavePrediction(project.RootPath, locNode.Id, new LocationPredictionCache
        {
            ImageId = UpstreamViewResolver.MakeSampleId(imgId, "v2"),
            RawPoints = [new LocationPoint { ClassId = 1, X = 20, Y = 15, Width = 30, Height = 20, Score = 0.9 }]
        });

        // 非監督分割保存閾值 0.8：分數 0.65 不應產出缺陷區域
        var scores = new float[16 * 16];
        Array.Fill(scores, 0.1f);
        scores[8 * 16 + 8] = 0.65f;
        UnsupervisedSegTrainingService.SaveScoreCache(project.RootPath, unsegNode.Id, new UnsupervisedScoreCache
        {
            ImageId = imgId,
            Width = 16,
            Height = 16,
            ImageScore = 0.65,
            Scores = scores
        });
        tmp.Session.UnsuperSegTraining.SaveInfer(project.RootPath, unsegNode.Id, new UnsupervisedSegInferConfig
        {
            PixelThreshold = 0.8,
            RegionThreshold = 0.8
        });

        var sample = JudgmentSampleBuilder.Build(project, project.Flow, imgId,
            new JudgmentImage { Width = 320, Height = 240, GrayPixels = new byte[320 * 240] });

        Assert.Equal("NG_Rust", sample.GetClassResult(clsNode.Id)?.ClassName);
        var loc = Assert.Single(sample.GetLocations(locNode.Id));
        Assert.Equal("螺絲頭", loc.ClassName);
        Assert.Equal(220, loc.X, 1); // (240 - 40) + 20
        Assert.Equal(95, loc.Y, 1);  // (120 - 40) + 15
        Assert.Empty(sample.GetRegions(unsegNode.Id));
    }

    [Fact]
    public void SdkFlowPipeline_MultiModuleJudgment_LoadsPaletteNames_CpuOnly()
    {
        if (!new NativeSegmentationBridge().EnsureReadyForCompute().Success)
            return;

        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("SDK綜合判定類別名稱");
        var inputId = project.Flow.Nodes.First(n => n.TypeId == ToolRegistry.InputTypeId).Id;
        var clsNode = AddNode(tmp.Session, project, "classify", "螺絲分類", inputId);
        var intNode = AddNode(tmp.Session, project, ToolRegistry.IntegrationTypeId, "綜合判定", clsNode.Id);

        var clsDoc = tmp.Session.Classifications.LoadOrCreate(project, clsNode.Id);
        clsDoc.Palette.Classes =
        [
            new ClassificationLabelClass { Id = 1, Name = "OK", Color = "#2ECC71" },
            new ClassificationLabelClass { Id = 2, Name = "NG_Rust", Color = "#E74C3C" }
        ];
        tmp.Session.Classifications.SaveDocument(project.RootPath, clsDoc);

        static byte[] SolidRgb(int w, int h, byte r, byte g, byte b)
        {
            var buf = new byte[w * h * 3];
            for (int i = 0; i < w * h; i++) { buf[i * 3] = r; buf[i * 3 + 1] = g; buf[i * 3 + 2] = b; }
            return buf;
        }

        var okRgb = SolidRgb(32, 32, 40, 180, 60);
        var ngRgb = SolidRgb(32, 32, 210, 70, 30);
        var samples = new List<ClassificationTrainSample>
        {
            new() { ImageId = "ok1", Image = okRgb, Width = 32, Height = 32, Channels = 3, ClassId = 1 },
            new() { ImageId = "ok2", Image = okRgb, Width = 32, Height = 32, Channels = 3, ClassId = 1 },
            new() { ImageId = "ng1", Image = ngRgb, Width = 32, Height = 32, Channels = 3, ClassId = 2 },
            new() { ImageId = "ng2", Image = ngRgb, Width = 32, Height = 32, Channels = 3, ClassId = 2 }
        };
        var train = tmp.Session.ClassificationTraining.Train(project, clsNode.Id,
            // 原本只訓練 8 輪：訓練曲線最後一輪準確率雖常為 1，
            // 但 8 輪的模型在推理時仍未真正收斂，
            // 推理信心常落在 0.5 附近，加上權重初始值未套用 Seed，導致同一 Seed 每次結果不同而偶發判錯。
            // 提高到 40 輪讓推理真正收斂（實測信心約 0.99），不改變任何斷言。
            new ClassificationTrainConfig { DeviceMode = ComputeDeviceMode.Cpu, Epochs = 40, BatchSize = 2, InputWidth = 32, InputHeight = 32, Seed = 7, CpuThreads = 2 },
            clsDoc, samples);
        Assert.True(train.Success, train.Message);

        var jDoc = tmp.Session.Judgments.LoadOrCreate(project, intNode.Id);
        jDoc.Mode = JudgmentMode.UiConditions;
        jDoc.Participants =
        [
            new JudgmentParticipant { NodeId = inputId, DisplayName = "輸入", TypeId = ToolRegistry.InputTypeId, Participates = true, IsInputLocked = true },
            new JudgmentParticipant { NodeId = clsNode.Id, DisplayName = clsNode.DisplayName, TypeId = clsNode.TypeId, Participates = true }
        ];
        jDoc.Classes =
        [
            new JudgmentClassRule
            {
                Name = "NG",
                Color = "#E74C3C",
                Priority = 0,
                IsFallback = false,
                Conditions = [new JudgmentCondition { ModuleNodeId = clsNode.Id, ClassName = "NG_Rust", Existence = JudgmentExistence.Exists }]
            },
            new JudgmentClassRule { Name = "OK", Color = "#2ECC71", Priority = 1, IsFallback = true }
        ];
        tmp.Session.Judgments.Save(project.RootPath, jDoc);

        using var runner = new VzInferenceRunner(new VzInferenceOptions { DeviceMode = VzDeviceMode.Cpu, CpuThreads = 2 });
        runner.LoadProject(project.RootPath);
        var ngRes = runner.Infer(VzImageInput.FromRawPixels(ngRgb, 32, 32, 3));
        var okRes = runner.Infer(VzImageInput.FromRawPixels(okRgb, 32, 32, 3));

        Assert.True(ngRes.Ok);
        Assert.Equal("NG_Rust", ngRes.Nodes.First(n => n.NodeId == clsNode.Id).Classifications[0].ClassName);
        Assert.Equal("NG", ngRes.Judgment.Verdict);

        Assert.True(okRes.Ok);
        Assert.Equal("OK", okRes.Nodes.First(n => n.NodeId == clsNode.Id).Classifications[0].ClassName);
        Assert.Equal("OK", okRes.Judgment.Verdict);
    }

    private static FlowNodeRecord AddNode(StudioSession session, OpenProjectState project, string typeId, string name, string parentId)
    {
        var node = new FlowNodeRecord
        {
            Id = $"{typeId}-{Guid.NewGuid():N}"[..16],
            TypeId = typeId,
            DisplayName = name
        };
        project.Flow.Nodes.Add(node);
        project.Flow.Edges.Add(new FlowEdgeRecord { FromNodeId = parentId, ToNodeId = node.Id });
        session.Flows.Save(project.RootPath, project.Flow);
        return node;
    }
}

