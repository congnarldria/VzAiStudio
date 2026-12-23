using VzAiStudio.Core.Classification;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>第 8 階段：檢測與分類的標注、後處理、評估、續訓與防呆。</summary>
public sealed class DetectionClassificationPhase8Tests
{
    [Fact]
    public void FreeBoxAndStandardBox_NormalizeAndClamp()
    {
        var palette = DetectionPaletteService.CreateDefault();
        palette.StandardBoxWidth = 20;
        palette.StandardBoxHeight = 10;
        var editor = new DetectionEditorState(100, 80, palette);

        var free = editor.AddFreeBox(40, 30, 10, 8);
        Assert.Equal(10, free.X);
        Assert.Equal(8, free.Y);
        Assert.Equal(30, free.Width);
        Assert.Equal(22, free.Height);

        var standard = editor.AddStandardBox(50, 40);
        Assert.Equal(20, standard.Width);
        Assert.Equal(10, standard.Height);
        Assert.Equal(40, standard.X);
        Assert.Equal(35, standard.Y);
        Assert.Equal(2, editor.Boxes.Count);
        Assert.True(editor.Undo());
        Assert.Single(editor.Boxes);
    }

    [Fact]
    public void DetectionPalette_RejectsDuplicateColors()
    {
        var palette = DetectionPaletteService.CreateDefault();
        var first = palette.Classes[0].Color;
        var ex = Assert.Throws<StudioException>(() => DetectionPaletteService.Add(palette, "刮痕", first));
        Assert.Contains("不可重複", ex.Message);
        DetectionPaletteService.Add(palette, "刮痕", "#112233");
        Assert.Equal(2, palette.Classes.Count);
        Assert.Throws<StudioException>(() => DetectionPaletteService.SetColor(palette, palette.Classes[1].Id, first));
    }

    [Fact]
    public void GeometryAugment_SyncsBoxCoordinates()
    {
        var box = new DetectionBox { ClassId = 1, X = 10, Y = 8, Width = 20, Height = 12 };
        var flipped = DetectionBoxGeometry.FlipHorizontal(box, 100);
        Assert.Equal(70, flipped.X);
        Assert.Equal(20, flipped.Width);

        var rotated = DetectionBoxGeometry.Rotate90Cw(box, 100, 80);
        Assert.Equal(80 - 8 - 12, rotated.X);
        Assert.Equal(10, rotated.Y);
        Assert.Equal(12, rotated.Width);
        Assert.Equal(20, rotated.Height);

        var geometry = new GeometryAugmentConfig { FlipHorizontal = true, ShiftHorizontal = true, Scale = true };
        var sample = new GeometryAugmentSample { FlipHorizontal = true, ShiftX = 4, Scale = 1.0 };
        var (boxes, w, h) = DetectionBoxGeometry.ApplyGeometry([box], 100, 80, geometry, sample);
        Assert.Equal(100, w);
        Assert.Equal(80, h);
        Assert.Single(boxes);
        Assert.Equal(74, boxes[0].X, 3);
    }

    [Fact]
    public void Nms_AppliesConfidenceMinSizeMaxObjectsClassScoreAndFeatureThresholds()
    {
        var raw = new List<DetectionBox>
        {
            new() { ClassId = 1, X = 0, Y = 0, Width = 20, Height = 20, Score = 0.95 },
            new() { ClassId = 1, X = 2, Y = 2, Width = 20, Height = 20, Score = 0.80 },
            new() { ClassId = 1, X = 50, Y = 50, Width = 3, Height = 3, Score = 0.90 },
            new() { ClassId = 2, X = 10, Y = 10, Width = 30, Height = 8, Score = 0.70 },
            new() { ClassId = 2, X = 60, Y = 10, Width = 40, Height = 20, Score = 0.40 }
        };
        var cfg = new DetectionInferConfig
        {
            ConfidenceThreshold = 0.5,
            MinObjectSize = 5,
            MaxObjects = 2,
            NmsIou = 0.3,
            ClassThresholds =
            [
                new DetectionClassThreshold { ClassId = 2, ScoreThreshold = 0.6, FeatureEnabled = true, MinArea = 100, MinLongSide = 20 }
            ]
        };
        var kept = DetectionNmsEngine.Apply(raw, cfg);
        Assert.Equal(2, kept.Count);
        Assert.Equal(0.95, kept[0].Score);
        Assert.DoesNotContain(kept, b => b.Width == 3);
        Assert.DoesNotContain(kept, b => b.ClassId == 2 && b.Score == 0.40);
        Assert.Contains(kept, b => b.ClassId == 2 && b.Area >= 100);
    }

    [Fact]
    public void DetectionEval_MapAtIou05_AndConfusionJumpIds()
    {
        var images = new List<DetectionEvalImage>
        {
            new()
            {
                ImageId = "a", FileName = "ok.png", InTrainSet = true, InTestSet = false,
                GroundTruth = [new DetectionBox { ClassId = 1, X = 0, Y = 0, Width = 10, Height = 10 }],
                Prediction = [new DetectionBox { ClassId = 1, X = 0, Y = 0, Width = 10, Height = 10, Score = 0.9 }]
            },
            new()
            {
                ImageId = "b", FileName = "miss.png", InTrainSet = false, InTestSet = true,
                GroundTruth = [new DetectionBox { ClassId = 1, X = 0, Y = 0, Width = 10, Height = 10 }],
                Prediction = []
            },
            new()
            {
                ImageId = "c", FileName = "over.png", ImageTagIds = ["t1"], InTrainSet = false, InTestSet = true,
                GroundTruth = [],
                Prediction = [new DetectionBox { ClassId = 1, X = 20, Y = 20, Width = 8, Height = 8, Score = 0.8 }]
            }
        };
        var names = new Dictionary<byte, string> { [1] = "目標" };
        var report = DetectionEvaluationEngine.Evaluate("n1", images, names);
        Assert.Equal(1, report.Aggregate.ImageCorrect);
        Assert.Equal(2, report.Aggregate.ImageWrong);
        Assert.Contains("b", report.Aggregate.MissImageIds);
        Assert.Contains("c", report.Aggregate.OverImageIds);
        Assert.True(report.Aggregate.TestRecall < 1);

        double map = DetectionEvaluationEngine.MeanAveragePrecision(images, names.Keys);
        Assert.InRange(map, 0.54, 0.55); // 一筆完美命中、一筆過檢，11 點插值為 6/11

        var matrix = DetectionEvaluationEngine.BuildConfusion(
            images, names, ConfusionScope.TestSet, ConfusionLevel.Image, ConfusionDisplayMode.Count, null, null, null);
        Assert.Contains(matrix.Cells, c => c.ImageIds.Contains("b") || c.ImageIds.Contains("c"));
        var region = DetectionEvaluationEngine.BuildConfusion(
            images, names, ConfusionScope.All, ConfusionLevel.Region, ConfusionDisplayMode.Probability, null, null, null);
        Assert.Equal(ConfusionLevel.Region, region.Level);
        Assert.True(region.Cells.Sum(c => c.Probability) > 0.99);
    }

    [Fact]
    public void SmartAnnotator_ProducesBoundingBox_AndHonestAlgorithmText()
    {
        var image = RgbImageBuffer.CreateSolid(48, 32, 220, 220, 220);
        image.FillRect(8, 6, 20, 20, 25, 25, 25);
        Assert.Contains("純影像演算法", DetectionSmartAnnotator.AlgorithmDescription);
        Assert.Contains("不依賴訓練模型", DetectionSmartAnnotator.AlgorithmDescription);

        var proposal = DetectionSmartAnnotator.Propose(image,
        [
            new SmartAnnotationStroke { Kind = SmartStrokeKind.Foreground, Radius = 1, Points = [new MaskPoint(16, 16)] }
        ], classId: 1);
        Assert.True(proposal.Success, proposal.Message);
        Assert.NotNull(proposal.Box);
        Assert.True(proposal.Box!.Width >= 10);
        Assert.True(proposal.Box.Height >= 10);
        Assert.InRange(proposal.Box.X, 4, 12);
    }

    [Fact]
    public void ResumeCheckpoint_RoundTrip_MergesCurves()
    {
        var dir = Path.Combine(Path.GetTempPath(), "VzAiStudioTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, StudioFormat.DetectionWeightsFileName), "weights");
            File.WriteAllText(Path.Combine(dir, StudioFormat.DetectionOptimizerFileName), "optim");
            var meta = new ResumeMetaDocument
            {
                NodeId = "n1",
                Module = "detection",
                CompletedEpochs = 3,
                TargetEpochs = 10,
                Seed = 7,
                Device = "CPU",
                DeviceMode = "cpu",
                Architecture = "Simple",
                WeightsFile = StudioFormat.DetectionWeightsFileName,
                OptimizerFile = StudioFormat.DetectionOptimizerFileName,
                Curves = [new TrainingCurvePoint { Epoch = 1, Loss = 1.2 }, new TrainingCurvePoint { Epoch = 2, Loss = 0.9 }, new TrainingCurvePoint { Epoch = 3, Loss = 0.7 }]
            };
            ResumeCheckpointStore.Save(dir, meta);
            Assert.True(ResumeCheckpointStore.CanResume(dir, StudioFormat.DetectionWeightsFileName, StudioFormat.DetectionOptimizerFileName));
            var loaded = ResumeCheckpointStore.Load(dir);
            Assert.Equal(3, loaded.CompletedEpochs);
            Assert.Equal(7, loaded.Seed);
            Assert.Equal(3, loaded.Curves.Count);

            var merged = ResumeCheckpointStore.MergeCurves(loaded, [new TrainingCurvePoint { Epoch = 4, Loss = 0.5 }], 4, 12);
            Assert.Equal(4, merged.Curves.Count);
            Assert.Equal(4, merged.CompletedEpochs);
            Assert.Equal(12, merged.TargetEpochs);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Classification_ClickLabelAndIgnoreMask_Persist()
    {
        using var tmp = new TempWorkspace();
        var (project, nodeId, imageId) = CreateClassifyProject(tmp);
        var document = tmp.Session.Classifications.LoadOrCreate(project, nodeId);
        tmp.Session.Classifications.AssignLabel(project.RootPath, document, imageId, 2);
        Assert.Equal(ClassificationImageStatus.Labeled, document.Images[imageId].Status);
        Assert.Equal(2, document.Images[imageId].ClassId);

        var ignore = new byte[8 * 8];
        ignore[10] = 1;
        tmp.Session.Classifications.SaveIgnore(project.RootPath, document, imageId, ViewClipBuilder.FullViewId, 8, 8, ignore);
        var loaded = tmp.Session.Classifications.LoadIgnore(project.RootPath, nodeId, imageId, ViewClipBuilder.FullViewId, 8, 8);
        Assert.Equal(1, loaded[10]);

        var pixels = new byte[8 * 8 * 3];
        Array.Fill(pixels, (byte)200);
        ClassificationService.WeakenIgnore(pixels, 8, 8, 3, loaded);
        Assert.True(pixels[10 * 3] < 200);
        Assert.Equal(200, pixels[0]);
    }

    [Fact]
    public void ClassificationDistribution_CountsTrainGreenAndTestRed()
    {
        Assert.Equal("#2ECC71", ClassificationDistributionEngine.TrainBarColor);
        Assert.Equal("#E74C3C", ClassificationDistributionEngine.TestBarColor);
        var document = ClassificationService.CreateEmpty("n1");
        document.Images["a"] = new ClassificationImageRecord { ImageId = "a", ClassId = 1, Status = ClassificationImageStatus.Labeled };
        document.Images["b"] = new ClassificationImageRecord { ImageId = "b", ClassId = 1, Status = ClassificationImageStatus.Labeled };
        document.Images["c"] = new ClassificationImageRecord { ImageId = "c", ClassId = 2, Status = ClassificationImageStatus.Labeled };
        var split = new DatasetSplitDocument
        {
            TrainImageIds = ["a", "c"],
            TestImageIds = ["b"]
        };
        var rows = ClassificationDistributionEngine.Build(document, split);
        var ok = rows.Single(r => r.ClassId == 1);
        var ng = rows.Single(r => r.ClassId == 2);
        Assert.Equal(1, ok.TrainCount);
        Assert.Equal(1, ok.TestCount);
        Assert.Equal(1, ng.TrainCount);
        Assert.Equal(0, ng.TestCount);
    }

    [Fact]
    public void ContrastiveLearning_BlocksSingleImageProject()
    {
        var single = new[]
        {
            new ClassificationImageRecord { ImageId = "a", ClassId = 1, Status = ClassificationImageStatus.Labeled }
        };
        var blocked = ContrastiveLearningGuard.Evaluate(true, single);
        Assert.False(blocked.Allowed);
        Assert.Contains("單圖專案", blocked.Message);

        var mixed = new[]
        {
            new ClassificationImageRecord { ImageId = "a", ClassId = 2, Status = ClassificationImageStatus.Labeled, HasReferenceImage = true, ReferenceImageId = "ref" }
        };
        var allowed = ContrastiveLearningGuard.Evaluate(true, mixed);
        Assert.True(allowed.Allowed);
        Assert.True(ContrastiveLearningGuard.Evaluate(false, single).Allowed);
    }

    [Fact]
    public void ClassificationSplitBalance_AndRecommendClearsWhenModelChanges()
    {
        var hints = new List<DatasetSplitService.ImageClassHint>
        {
            new() { ImageId = "a", DefectClassIds = [1] },
            new() { ImageId = "b", DefectClassIds = [1] },
            new() { ImageId = "c", DefectClassIds = [2] },
            new() { ImageId = "d", DefectClassIds = [2] }
        };
        var balanced = DatasetSplitService.SplitByClassBalance(hints, 2, "n1");
        Assert.Equal(2, balanced.TrainImageIds.Count);
        Assert.Contains(balanced.TrainImageIds, id => id is "a" or "b");
        Assert.Contains(balanced.TrainImageIds, id => id is "c" or "d");

        var ids = Enumerable.Range(1, 40).Select(i => "img" + i).ToList();
        Assert.False(DatasetSplitService.MeetsRecommendedTrainRatio(1, 40));
        Assert.True(DatasetSplitService.MeetsRecommendedTrainRatio(2, 40));
        var split = DatasetSplitService.SplitByRatio(ids, 0.5, "n1");
        split.RecommendedImageIds = DatasetSplitService.RecommendTrainSet(ids, [], DatasetSplitService.DefaultRecommendPickRatio);
        split.ModelFingerprint = "Fast|128x128";
        Assert.True(DatasetSplitService.ClearRecommendationsIfModelChanged(split, "FineGrained|128x128"));
        Assert.Empty(split.RecommendedImageIds);
    }

    [Fact]
    public void CamHeatmap_NormalizesAndComputesFromFeatureWeights()
    {
        var raw = new float[] { -2, 0, 2, 4 };
        var norm = CamHeatmapNormalizer.Normalize(raw);
        Assert.Equal(0, norm[0], 5);
        Assert.Equal(1, norm[3], 5);

        var features = new float[2 * 2 * 2];
        features[0] = 1; features[1] = 0; features[2] = 0; features[3] = 0;
        features[4] = 0; features[5] = 0; features[6] = 0; features[7] = 3;
        var cam = CamHeatmapNormalizer.ComputeCam(features, 2, 2, 2, [1f, 1f]);
        Assert.Equal(4, cam.Length);
        Assert.Equal(1, cam.Max(), 5);
        Assert.True(cam[3] > cam[1]);
    }

    [Fact]
    public void DeviceSelector_CpuForcesFp32_AndCudaFailsHonestly()
    {
        var cpu = ComputeDeviceSelector.Resolve(ComputeDeviceMode.Cpu, cudaAvailable: true, requestedFp16: true);
        Assert.True(cpu.Success);
        Assert.False(cpu.UseFp16);
        Assert.False(ComputeDeviceSelector.ShouldUseFp16(ComputeDeviceMode.Cpu, requestedFp16: true));

        var cuda = ComputeDeviceSelector.Resolve(ComputeDeviceMode.Cuda, cudaAvailable: false, requestedFp16: true);
        Assert.False(cuda.Success);
        Assert.Equal(ComputeDeviceSelector.CudaUnavailableMessage, cuda.Message);

        var auto = ComputeDeviceSelector.Resolve(ComputeDeviceMode.Auto, cudaAvailable: false, requestedFp16: true);
        Assert.True(auto.Success);
        Assert.Equal(ComputeDeviceMode.Cpu, auto.Resolved);
        Assert.Equal(ComputeDeviceSelector.AutoFallbackMessage, auto.Message);
    }

    [Fact]
    public void DetectionLabels_VersionSnapshotRollback_AndOldProjectOpens()
    {
        using var tmp = new TempWorkspace();
        var (project, nodeId, imageId) = CreateDetectionProject(tmp);
        var document = tmp.Session.Detections.LoadOrCreate(project, nodeId);
        var boxes = new List<DetectionBox> { new() { ClassId = 1, X = 1, Y = 2, Width = 6, Height = 5 } };
        tmp.Session.Detections.SaveView(project.RootPath, document, imageId, ViewClipBuilder.FullViewId, 16, 12, boxes, new byte[16 * 12]);
        var version = tmp.Session.SaveActiveProjectVersion("檢測基準");

        tmp.Session.Detections.SaveView(project.RootPath, document, imageId, ViewClipBuilder.FullViewId, 16, 12, [], new byte[16 * 12], DetectionImageStatus.Ok);
        Assert.Empty(tmp.Session.Detections.LoadBoxes(project.RootPath, nodeId, imageId, ViewClipBuilder.FullViewId));

        tmp.Session.RollbackActiveProject(version.Id);
        tmp.Session.CloseCurrentProject();
        var reopened = tmp.Session.OpenProject(project.RootPath);
        var restored = tmp.Session.Detections.LoadBoxes(reopened.RootPath, nodeId, imageId, ViewClipBuilder.FullViewId);
        Assert.Single(restored);
        Assert.Equal(6, restored[0].Width);

        // 舊專案沒有檢測目錄時，開啟不報錯。
        using var old = new TempWorkspace();
        old.CreateWorkspaceFolder();
        var oldProject = old.Session.CreateProject("舊專案");
        old.Session.CloseCurrentProject();
        var opened = old.Session.OpenProject(oldProject.RootPath);
        Assert.False(Directory.Exists(Path.Combine(opened.RootPath, "labels", "missing-node")));
        Assert.True(File.Exists(Path.Combine(opened.RootPath, StudioFormat.ProjectDescriptorFileName)));
    }

    [Fact]
    public void NativeAbi_MissingDllOrNoLibTorch_DetectionAndClassificationAreHonest()
    {
        var bridge = new NativeSegmentationBridge();
        var probe = bridge.Probe();
        Assert.False(string.IsNullOrWhiteSpace(probe.Message));

        var detTrain = bridge.TrainDetection("{}", "{\"samples\":[]}", Path.GetTempPath(), null, null);
        Assert.False(detTrain.Success);
        Assert.False(string.IsNullOrWhiteSpace(detTrain.Message));
        Assert.DoesNotContain("假曲線", detTrain.Message ?? "");

        var clsTrain = bridge.TrainClassification("{}", "{\"samples\":[]}", Path.GetTempPath(), null, null);
        Assert.False(clsTrain.Success);

        int api = bridge.GetApiVersion();
        if (!probe.HasLibTorch)
        {
            var detSelf = bridge.RunDetectionSelfTest(Path.GetTempPath(), "cpu");
            Assert.False(detSelf.Success);
            var clsSelf = bridge.RunClassificationSelfTest(Path.GetTempPath(), "cuda");
            Assert.False(clsSelf.Success);
            Assert.True(api is 0 or 2);
            if (probe.DllLoaded)
                Assert.Equal(2, api);
        }
        else
        {
            Assert.True(probe.DllLoaded);
            Assert.Equal(2, api);
        }
    }

    [Fact]
    public void SaveDetectionTestResult_HonestWhenMissing_AndConvertsWhenPresent()
    {
        var missing = SaveDetectionTestResultAsLabel.Convert(null, out var empty);
        Assert.False(missing.Success);
        Assert.Contains("沒有檢測推理結果", missing.Message);
        Assert.Empty(empty);

        var ok = SaveDetectionTestResultAsLabel.Convert(
            [new DetectionBox { ClassId = 1, X = 3, Y = 4, Width = 8, Height = 9, Score = 0.77 }],
            out var boxes);
        Assert.True(ok.Success);
        Assert.Single(boxes);
        Assert.Equal(1, boxes[0].Score);
        Assert.Equal(8, boxes[0].Width);
    }

    [Fact]
    public void IgnoreRegion_ExcludesCenterHitAndIouOverlap()
    {
        var ignore = new byte[20 * 20];
        for (int y = 4; y <= 10; y++)
        for (int x = 4; x <= 10; x++)
            ignore[y * 20 + x] = 1;
        var hit = new DetectionBox { X = 5, Y = 5, Width = 4, Height = 4 };
        var far = new DetectionBox { X = 15, Y = 15, Width = 3, Height = 3 };
        Assert.True(DetectionBoxGeometry.OverlapsIgnore(hit, ignore, 20, 20));
        Assert.False(DetectionBoxGeometry.OverlapsIgnore(far, ignore, 20, 20));
    }

    [Fact]
    public void TrainConfig_ClampsDetectionAndClassificationRanges()
    {
        var det = new DetectionTrainConfig { Epochs = 0, BatchSize = 999, MaxSide = 10 };
        det.Clamp();
        Assert.Equal(1, det.Epochs);
        Assert.Equal(512, det.BatchSize);
        Assert.Equal(64, det.MaxSide);

        var cls = new ClassificationTrainConfig { Epochs = 30000, BatchSize = 0, InputWidth = 8, InputHeight = 20000 };
        cls.Clamp();
        Assert.Equal(20000, cls.Epochs);
        Assert.Equal(1, cls.BatchSize);
        Assert.Equal(32, cls.InputWidth);
        Assert.Equal(10240, cls.InputHeight);
        Assert.Equal(32, new ClassificationTrainConfig().BatchSize);
    }

    private static (OpenProjectState Project, string NodeId, string ImageId) CreateDetectionProject(TempWorkspace tmp)
    {
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("檢測專案");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("det.png", "det"u8.ToArray()) });
        project.Catalog.Images[0].Width = 16;
        project.Catalog.Images[0].Height = 12;
        tmp.Session.SaveActiveProjectCatalog();
        var flow = new FlowEditorState(project.Flow);
        flow.AddNode("detection", flow.Document.Nodes[0].Id);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var nodeId = project.Flow.Nodes.First(n => n.TypeId == "detection").Id;
        return (project, nodeId, project.Catalog.Images[0].Id);
    }

    private static (OpenProjectState Project, string NodeId, string ImageId) CreateClassifyProject(TempWorkspace tmp)
    {
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("分類專案");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("cls.png", "cls"u8.ToArray()) });
        project.Catalog.Images[0].Width = 8;
        project.Catalog.Images[0].Height = 8;
        tmp.Session.SaveActiveProjectCatalog();
        var flow = new FlowEditorState(project.Flow);
        flow.AddNode("classify", flow.Document.Nodes[0].Id);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var nodeId = project.Flow.Nodes.First(n => n.TypeId == "classify").Id;
        return (project, nodeId, project.Catalog.Images[0].Id);
    }
}
