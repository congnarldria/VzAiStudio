using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.AssemblyCheck;
using VzAiStudio.Core.Classification;
using VzAiStudio.Core.Deployment;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Pipeline;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Runtime;
using VzAiStudio.Tests.TestSupport;
using RuntimeDeviceMode = VzAiStudio.Runtime.VzDeviceMode;

namespace VzAiStudio.Tests;

/// <summary>
/// 無頭端對端測試：專案開存、彩色／灰階／非 4 倍數 BMP／繁中路徑、流程裁切、
/// 八大模組資料→訓練→推論→指標→匯出 .vzmodel→Runtime 重載，以及標註往返與預訓練微調。
/// 全程不彈出 GUI。無 LibTorch 時訓練／推論必須誠實失敗，不產生假結果。
/// </summary>
public sealed class FullPipelineE2ETests
{
    private const int ImgW = 32;
    private const int ImgH = 32;

    [Fact]
    public void Project_CreateSaveOpen_RoundTripKeepsNameAndImages()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var created = tmp.Session.CreateProject("端對端專案");
        string root = created.RootPath;
        var png = WriteRgbPng(tmp, "彩色樣品.png", ImgW, ImgH, 40, 80, 120);
        tmp.Session.ImportImages([png]);
        tmp.Session.SaveActiveProjectCatalog();
        tmp.Session.SaveActiveProjectFlow();

        var opened = tmp.Session.OpenProject(root);
        Assert.Equal("端對端專案", opened.Document.Name);
        Assert.Single(opened.Catalog.Images);
        Assert.Equal(ImgW, opened.Catalog.Images[0].Width);
        Assert.Equal(ImgH, opened.Catalog.Images[0].Height);
    }

    [Fact]
    public void Import_ColorGrayNonMultipleOf4Bmp_AndTraditionalChinesePath()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        tmp.Session.CreateProject("匯入路徑");

        var colorDir = Path.Combine(tmp.Root, "繁中路徑");
        Directory.CreateDirectory(colorDir);
        var colorPng = Path.Combine(colorDir, "彩色.png");
        File.WriteAllBytes(colorPng, EncodeRgbPng(ImgW, ImgH, SolidRgb(ImgW, ImgH, 12, 34, 56)));

        var grayPng = Path.Combine(colorDir, "灰階.png");
        GrayPngCodec.Write(grayPng, 13, 9, SolidGray(13, 9, 90));

        var bmp = Path.Combine(colorDir, "非四倍寬.bmp");
        File.WriteAllBytes(bmp, Build24BitBmp(13, 9, SolidRgb(13, 9, 200, 10, 10)));

        var imported = tmp.Session.ImportImages([colorPng, grayPng, bmp]);
        Assert.True(imported.ImportedCount >= 3, string.Join("；", imported.Messages));

        var color = StudioImageCodec.DecodeFile(colorPng);
        Assert.False(color.IsGrayscale);
        Assert.Equal(3, color.Channels);

        var gray = StudioImageCodec.DecodeFile(grayPng);
        Assert.True(gray.IsGrayscale);
        Assert.Equal(1, gray.Buffer.ModelChannels);
        Assert.Equal(13, gray.Width);
        Assert.Equal(9, gray.Height);

        var decodedBmp = StudioImageCodec.DecodeFile(bmp);
        Assert.Equal(13, decodedBmp.Width);
        Assert.Equal(9, decodedBmp.Height);
        decodedBmp.Buffer.GetPixel(0, 0, out byte r, out byte g, out byte b);
        Assert.Equal(200, r);
        Assert.Equal(10, g);
        Assert.Equal(10, b);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FlowCanvas_UpstreamSegmentCrop_RotateOffAndOn(bool enableRotation)
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder("流程串接工作區");
        var project = tmp.Session.CreateProject("上游分割裁切");
        var png = WriteRgbPng(tmp, "串接.png", 40, 30, 20, 20, 20);
        tmp.Session.ImportImages([png]);
        var image = project.Catalog.Images[0];
        image.Width = 40;
        image.Height = 30;
        tmp.Session.SaveActiveProjectCatalog();

        var flow = new FlowEditorState(project.Flow);
        var input = flow.Document.Nodes[0].Id;
        Assert.True(flow.AddNode("segment", input).Success);
        var segId = flow.Document.Nodes.First(n => n.TypeId == "segment").Id;
        Assert.True(flow.AddNode("classify", segId).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        tmp.Session.SaveActiveProjectCatalog();

        var opened = tmp.Session.OpenProject(project.RootPath);
        Assert.Contains(opened.Flow.Nodes, n => n.TypeId == "segment");
        Assert.Contains(opened.Flow.Nodes, n => n.TypeId == "classify");
        Assert.True(opened.Flow.Edges.Count >= 2);

        var rgbBuf = RgbImageBuffer.CreateSolid(40, 30, 8, 8, 8);
        rgbBuf.FillRect(10, 8, 16, 6, 220, 30, 30);
        var mask = new byte[40 * 30];
        for (int y = 8; y < 14; y++)
            for (int x = 10; x < 26; x++)
                mask[y * 40 + x] = 1;

        var crop = new SegmentationCropViewService();
        var views = crop.BuildCropViews(rgbBuf, mask, new SegmentationCropOptions
        {
            ClassId = 1,
            EnableRotationDeskew = enableRotation,
            Padding = 1
        });
        var view = Assert.Single(views);
        Assert.True(view.Width > 0 && view.Height > 0);
        if (!enableRotation)
        {
            Assert.False(view.RotationDeskewApplied);
            Assert.True(view.Transform.AxisAligned);
        }

        var cropped = view.Image;
        Assert.Equal(view.Width * view.Height * cropped.ModelChannels, cropped.ModelBytes.Length);

        var probe = new NativeSegmentationBridge().Probe();
        if (!probe.HasLibTorch)
            return;

        var node = opened.Flow.Nodes.First(n => n.TypeId == "segment");
        Annotate(tmp.Session, opened, node, image.Id);
        var train = tmp.Session.Training.Train(opened, node.Id, new SegmentationTrainConfig
        {
            Epochs = 1,
            BatchSize = 1,
            DeviceMode = ComputeDeviceMode.Cpu,
            CpuThreads = 1,
            CustomInputWidth = 32,
            CustomInputHeight = 32
        },
        [
            new SegmentationTrainSample
            {
                ImageId = image.Id,
                Width = 40,
                Height = 30,
                Channels = 3,
                Image = SolidRgb(40, 30, 20, 20, 20),
                Label = SegmentLabel40x30(),
                Focus = new byte[40 * 30],
                Ignore = new byte[40 * 30]
            }
        ]);
        Assert.True(train.Success, train.Message);
        var infer = tmp.Session.Training.InferImage(opened, node.Id, image.Id, SolidRgb(40, 30, 20, 20, 20), 40, 30, 3,
            new SegmentationInferConfig { DeviceMode = ComputeDeviceMode.Cpu });
        Assert.True(infer.Success, infer.Message);
    }

    [Fact]
    public void CropView_DefaultDoesNotRotate_AndRotationModeCanDeskew()
    {
        var image = RgbImageBuffer.CreateSolid(40, 30, 8, 8, 8);
        image.FillRect(10, 8, 16, 6, 220, 30, 30);
        var mask = new byte[40 * 30];
        for (int y = 8; y < 14; y++)
            for (int x = 10; x < 26; x++)
                mask[y * 40 + x] = 1;

        var crop = new SegmentationCropViewService();
        var axis = crop.BuildCropViews(image, mask, new SegmentationCropOptions
        {
            ClassId = 1,
            EnableRotationDeskew = false,
            Padding = 1
        });
        var axisView = Assert.Single(axis);
        Assert.False(axisView.RotationDeskewApplied);
        Assert.True(axisView.Transform.AxisAligned);

        var rotated = crop.BuildCropViews(image, mask, new SegmentationCropOptions
        {
            ClassId = 1,
            EnableRotationDeskew = true,
            Padding = 1
        });
        Assert.NotEmpty(rotated);
        Assert.True(rotated[0].Width > 0 && rotated[0].Height > 0);
    }

    [Fact]
    public void AnnotationInterchange_MaskPngYoloCoco_RoundTrip()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("標註往返");
        var png = WriteRgbPng(tmp, "標註.png", ImgW, ImgH, 30, 30, 30);
        tmp.Session.ImportImages([png]);
        var image = project.Catalog.Images[0];
        image.Width = ImgW;
        image.Height = ImgH;
        tmp.Session.SaveActiveProjectCatalog();

        var flow = new FlowEditorState(project.Flow);
        var input = flow.Document.Nodes[0].Id;
        Assert.True(flow.AddNode("segment", input).Success);
        Assert.True(flow.AddNode("detection", input).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var segId = project.Flow.Nodes.First(n => n.TypeId == "segment").Id;
        var detId = project.Flow.Nodes.First(n => n.TypeId == "detection").Id;

        var segDoc = tmp.Session.Segmentations.LoadOrCreate(project, segId);
        var canvas = new MaskCanvas(ImgW, ImgH);
        for (int y = 8; y < 16; y++)
            for (int x = 8; x < 16; x++)
                canvas.Defect[y * ImgW + x] = 1;
        tmp.Session.Segmentations.SaveCanvas(project.RootPath, segDoc, image.Id, ViewClipBuilder.FullViewId, canvas);

        var maskDir = Path.Combine(tmp.Root, "masks");
        var exportedMask = AnnotationInterchangeService.ExportMaskPng(tmp.Session, project, segId, maskDir);
        Assert.Equal(1, exportedMask.FileCount);
        canvas.Defect.AsSpan().Clear();
        tmp.Session.Segmentations.SaveCanvas(project.RootPath, segDoc, image.Id, ViewClipBuilder.FullViewId, canvas);
        var importedMask = AnnotationInterchangeService.ImportMaskPng(tmp.Session, project, segId, maskDir);
        Assert.Equal(1, importedMask.FileCount);
        var reloaded = tmp.Session.Segmentations.LoadCanvas(project.RootPath, segId, image.Id, ViewClipBuilder.FullViewId, ImgW, ImgH);
        Assert.Equal(1, reloaded.Defect[8 * ImgW + 8]);

        var detDoc = tmp.Session.Detections.LoadOrCreate(project, detId);
        tmp.Session.Detections.SaveView(project.RootPath, detDoc, image.Id, ViewClipBuilder.FullViewId, ImgW, ImgH,
            [new DetectionBox { ClassId = 1, X = 4, Y = 5, Width = 10, Height = 8 }], new byte[ImgW * ImgH]);

        var yoloDir = Path.Combine(tmp.Root, "yolo");
        var yoloExport = AnnotationInterchangeService.ExportYolo(tmp.Session, project, detId, yoloDir);
        Assert.True(yoloExport.AnnotationCount >= 1);
        tmp.Session.Detections.SaveView(project.RootPath, detDoc, image.Id, ViewClipBuilder.FullViewId, ImgW, ImgH, [], new byte[ImgW * ImgH]);
        var yoloImport = AnnotationInterchangeService.ImportYolo(tmp.Session, project, detId, yoloDir);
        Assert.True(yoloImport.AnnotationCount >= 1);

        var cocoPath = Path.Combine(tmp.Root, "coco", "instances.json");
        Directory.CreateDirectory(Path.GetDirectoryName(cocoPath)!);
        var cocoExport = AnnotationInterchangeService.ExportCoco(tmp.Session, project, detId, Path.GetDirectoryName(cocoPath)!);
        Assert.True(cocoExport.AnnotationCount >= 1);
        tmp.Session.Detections.SaveView(project.RootPath, detDoc, image.Id, ViewClipBuilder.FullViewId, ImgW, ImgH, [], new byte[ImgW * ImgH]);
        var cocoImport = AnnotationInterchangeService.ImportCoco(tmp.Session, project, detId, cocoPath);
        Assert.True(cocoImport.AnnotationCount >= 1);
        var boxes = tmp.Session.Detections.LoadBoxes(project.RootPath, detId, image.Id, ViewClipBuilder.FullViewId);
        Assert.NotEmpty(boxes);
    }

    [Fact]
    public void SampleJudgment_ConfusionMatrix_AndFalsePositiveNegativeFilter()
    {
        var rows = new List<SampleJudgmentRow>
        {
            new() { ImageId = "ok1", GroundTruthNg = false, PredictedNg = false, InTrainSet = true },
            new() { ImageId = "fp1", GroundTruthNg = false, PredictedNg = true, InTestSet = true },
            new() { ImageId = "fn1", GroundTruthNg = true, PredictedNg = false, InTestSet = true },
            new() { ImageId = "tp1", GroundTruthNg = true, PredictedNg = true, InTrainSet = true }
        };
        var report = SampleJudgmentEvaluator.Evaluate(rows);
        Assert.Equal(1, report.TruePositive);
        Assert.Equal(1, report.FalsePositive);
        Assert.Equal(1, report.TrueNegative);
        Assert.Equal(1, report.FalseNegative);
        var mis = SampleJudgmentEvaluator.FilterMisclassified(report);
        Assert.Contains("fp1", mis);
        Assert.Contains("fn1", mis);
        Assert.DoesNotContain("ok1", mis);
    }

    [Fact]
    public void Unsupervised_OkOnlyGuard_RejectsNgInTrainSet()
    {
        var samples = new List<UnsupervisedTrainSample>
        {
            new() { ImageId = "ok", Status = UnsupervisedImageStatus.Ok, Width = 8, Height = 8, Image = new byte[8 * 8 * 3] },
            new() { ImageId = "ng", Status = UnsupervisedImageStatus.Ng, Width = 8, Height = 8, Image = new byte[8 * 8 * 3] }
        };
        var guard = UnsupervisedOkGuard.Evaluate(samples, ["ok", "ng"]);
        Assert.False(guard.Allowed);
        Assert.Contains("OK", guard.Message);
        var okOnly = UnsupervisedOkGuard.Evaluate(samples, ["ok"]);
        Assert.True(okOnly.Allowed);
    }

    [Fact]
    public void RuntimeConfig_AllowsThresholdEdit_AndRejectsManifestMutation()
    {
        using var tmp = new TempWorkspace();
        var weights = Path.Combine(tmp.Root, "dummy.pt");
        File.WriteAllBytes(weights, [1, 2, 3, 4]);
        var modelPath = Path.Combine(tmp.Root, "pack.vzmodel");
        VzModelPackager.Export(new VzModelExportRequest
        {
            Manifest = new VzAiStudio.Core.Deployment.VzModelManifest
            {
                InputChannels = 1,
                TrainInputWidth = 32,
                TrainInputHeight = 32,
                ClassCount = 2,
                Classes = [new VzAiStudio.Core.Deployment.VzModelClassSpec { Id = 1, Name = "NG" }],
                Stages =
                [
                    new VzAiStudio.Core.Deployment.VzPipelineStageSpec
                    {
                        Id = "cls1",
                        Kind = VzAiStudio.Core.Deployment.VzPipelineStageKind.Classification,
                        Name = "分類",
                        WeightsFile = "dummy.pt",
                        InputChannels = 1
                    }
                ]
            },
            RuntimeConfig = new VzModelRuntimeConfig { DeviceMode = VzAiStudio.Core.Deployment.VzDeviceMode.Cpu, InputWidth = 32, InputHeight = 32 },
            Weights = new Dictionary<string, byte[]> { ["dummy.pt"] = File.ReadAllBytes(weights) }
        }, modelPath);

        using var runtime = VzModelRuntime.Load(modelPath, VzAiStudio.Core.Deployment.VzDeviceMode.Cpu, backend: new DeterministicStageBackend());
        runtime.UpdateRuntimeConfig(cfg => cfg.CropPadding = 3);
        Assert.Equal(3, runtime.RuntimeConfig.CropPadding);
        var ex = Assert.Throws<VzModelReadOnlyParameterException>(() => runtime.UpdateRuntimeConfig(cfg => cfg.Backbone = "Other"));
        Assert.Contains("唯讀", ex.Message);
        Assert.False(runtime.RuntimeConfig.EnableRotationDeskew);
    }

    [Theory]
    [InlineData("segment")]
    [InlineData("classify")]
    [InlineData("detection")]
    [InlineData("location")]
    [InlineData("unsuper-classify")]
    [InlineData("ocr")]
    [InlineData("assembly-check")]
    [InlineData("unsuper-segment")]
    public void NativeModule_TrainInferExportRuntime_ClosedLoopOrHonestFailure(string typeId)
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder("端對端工作區");
        var project = tmp.Session.CreateProject("模組閉環-" + typeId);
        var imagePath = WriteRgbPng(tmp, typeId + ".png", ImgW, ImgH, 50, 60, 70);
        tmp.Session.ImportImages([imagePath]);
        var image = project.Catalog.Images[0];
        image.Width = ImgW;
        image.Height = ImgH;
        tmp.Session.SaveActiveProjectCatalog();

        var flow = new FlowEditorState(project.Flow);
        Assert.True(flow.AddNode(typeId, flow.Document.Nodes[0].Id).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var node = project.Flow.Nodes.First(n => n.TypeId == typeId);
        Annotate(tmp.Session, project, node, image.Id);

        var split = new DatasetSplitDocument
        {
            NodeId = node.Id,
            TrainImageIds = [image.Id],
            TestImageIds = [image.Id]
        };
        SaveSplit(tmp.Session, project, node, split);

        var probe = new NativeSegmentationBridge().Probe();
        var train = TrainModule(tmp.Session, project, node, image);
        if (!probe.HasLibTorch)
        {
            Assert.False(train.Success);
            Assert.False(string.IsNullOrWhiteSpace(train.Message));
            var exportEx = Assert.Throws<VzModelException>(() =>
                VzModuleModelExporter.ExportNode(project, node.Id, Path.Combine(tmp.Root, typeId + ".vzmodel")));
            Assert.Contains("權重", exportEx.Message);
            return;
        }

        Assert.True(train.Success, train.Message);
        var infer = InferModule(tmp.Session, project, node, image);
        Assert.True(infer.Success, infer.Message);

        var report = SampleJudgmentEvaluator.Evaluate(
        [
            new SampleJudgmentRow
            {
                ImageId = image.Id,
                GroundTruthNg = typeId is "segment" or "detection" or "unsuper-segment" or "unsuper-classify",
                PredictedNg = typeId is "segment" or "detection",
                InTrainSet = true,
                InTestSet = true
            }
        ]);
        Assert.True(report.Total >= 1);

        string modelPath = Path.Combine(tmp.Root, typeId + ".vzmodel");
        VzModuleModelExporter.ExportNode(project, node.Id, modelPath);
        Assert.True(File.Exists(modelPath));

        var manifest = VzModelPackager.ReadManifest(modelPath);
        Assert.Contains(manifest.Stages, s => s.Kind != VzAiStudio.Core.Deployment.VzPipelineStageKind.CropView);

        var rgb = SolidRgb(ImgW, ImgH, 50, 60, 70);
        using var session = VzModelSession.Open(modelPath, RuntimeDeviceMode.Cpu, overrideFp16: false);
        Assert.Equal(RuntimeDeviceMode.Cpu, session.ResolvedDevice);
        Assert.False(session.UsedFp16);
        var inspected = session.Inspect(new VzCameraImage(ImgW, ImgH, 3, rgb));
        Assert.False(string.IsNullOrWhiteSpace(inspected.Decision));

        if (typeId == "classify")
        {
            string finetune = Path.Combine(tmp.Root, "finetune.vzmodel");
            File.Copy(modelPath, finetune, overwrite: true);
            var again = TrainModule(tmp.Session, project, node, image, finetune);
            Assert.True(again.Success, again.Message);
        }
    }

    private static void Annotate(StudioSession session, OpenProjectState project, FlowNodeRecord node, string imageId)
    {
        switch (node.TypeId)
        {
            case "segment":
            {
                var doc = session.Segmentations.LoadOrCreate(project, node.Id);
                var canvas = new MaskCanvas(ImgW, ImgH);
                canvas.Defect[10 * ImgW + 10] = 1;
                session.Segmentations.SaveCanvas(project.RootPath, doc, imageId, ViewClipBuilder.FullViewId, canvas);
                break;
            }
            case "classify":
            {
                var doc = session.Classifications.LoadOrCreate(project, node.Id);
                doc.Images[imageId] = new ClassificationImageRecord
                {
                    ImageId = imageId,
                    ClassId = 1,
                    Status = ClassificationImageStatus.Labeled
                };
                session.Classifications.SaveDocument(project.RootPath, doc);
                break;
            }
            case "detection":
            {
                var doc = session.Detections.LoadOrCreate(project, node.Id);
                session.Detections.SaveView(project.RootPath, doc, imageId, ViewClipBuilder.FullViewId, ImgW, ImgH,
                    [new DetectionBox { ClassId = 1, X = 6, Y = 6, Width = 10, Height = 10 }], new byte[ImgW * ImgH]);
                break;
            }
            case "location":
            case "assembly-check":
            {
                if (node.TypeId == "assembly-check")
                {
                    var asm = session.Assemblies.LoadOrCreate(project, node.Id);
                    asm.Layouts.Add(new LayoutTemplate
                    {
                        Name = "主布局",
                        Regions =
                        [
                            new LayoutRegion
                            {
                                Name = "中心",
                                Cx = 16,
                                Cy = 16,
                                Width = 20,
                                Height = 20,
                                Expectations = [new LayoutClassExpectation { ClassId = 1, ExpectedCount = 1 }]
                            }
                        ]
                    });
                    session.Assemblies.Save(project.RootPath, asm);
                }
                else
                {
                    var loc = session.Locations.LoadOrCreate(project, node.Id);
                    session.Locations.SaveView(project.RootPath, loc, imageId, ViewClipBuilder.FullViewId, ImgW, ImgH,
                        [new LocationPoint { ClassId = 1, X = 16, Y = 16, Width = 8, Height = 8 }], new byte[ImgW * ImgH]);
                }
                break;
            }
            case "ocr":
            {
                var doc = session.Ocrs.LoadOrCreate(project, node.Id);
                session.Ocrs.SaveView(project.RootPath, doc, imageId, ViewClipBuilder.FullViewId, ImgW, ImgH,
                    [new OcrCharBox { ClassId = 1, Text = "A", X = 8, Y = 8, Width = 10, Height = 12 }], new byte[ImgW * ImgH]);
                break;
            }
        }
    }

    private static void SaveSplit(StudioSession session, OpenProjectState project, FlowNodeRecord node, DatasetSplitDocument split)
    {
        switch (node.TypeId)
        {
            case "segment":
                session.Training.SaveSplit(project.RootPath, split);
                break;
            case "classify":
                session.ClassificationTraining.SaveSplit(project.RootPath, split);
                break;
            case "detection":
                session.DetectionTraining.SaveSplit(project.RootPath, split);
                break;
            case "location":
            case "assembly-check":
                session.LocationTraining.SaveSplit(project.RootPath, split);
                break;
            case "ocr":
                session.OcrTraining.SaveSplit(project.RootPath, split);
                break;
            case "unsuper-segment":
                session.UnsuperSegTraining.SaveSplit(project.RootPath, split);
                break;
            case "unsuper-classify":
                session.UnsuperClsTraining.SaveSplit(project.RootPath, split);
                break;
        }
    }

    private static NativeCallResult TrainModule(StudioSession session, OpenProjectState project, FlowNodeRecord node, ProjectImageRecord image, string? pretrained = null)
    {
        var rgb = SolidRgb(ImgW, ImgH, 50, 60, 70);
        return node.TypeId switch
        {
            "segment" => session.Training.Train(project, node.Id, new SegmentationTrainConfig
            {
                Epochs = 1,
                BatchSize = 1,
                DeviceMode = ComputeDeviceMode.Cpu,
                CpuThreads = 1,
                CustomInputWidth = 32,
                CustomInputHeight = 32,
                PretrainedModelPath = pretrained
            },
            [
                new SegmentationTrainSample
                {
                    ImageId = image.Id,
                    Width = ImgW,
                    Height = ImgH,
                    Channels = 3,
                    Image = rgb,
                    Label = LabelWithDefect(),
                    Focus = new byte[ImgW * ImgH],
                    Ignore = new byte[ImgW * ImgH]
                }
            ]),
            "classify" => session.ClassificationTraining.Train(project, node.Id, new ClassificationTrainConfig
            {
                Epochs = 1,
                BatchSize = 1,
                InputWidth = 32,
                InputHeight = 32,
                DeviceMode = ComputeDeviceMode.Cpu,
                CpuThreads = 1,
                PretrainedModelPath = pretrained
            }, session.Classifications.LoadOrCreate(project, node.Id),
            [
                new ClassificationTrainSample { ImageId = image.Id, Width = ImgW, Height = ImgH, Channels = 3, Image = rgb, ClassId = 1 },
                new ClassificationTrainSample { ImageId = image.Id + "b", Width = ImgW, Height = ImgH, Channels = 3, Image = SolidRgb(ImgW, ImgH, 200, 20, 20), ClassId = 2 }
            ]),
            "detection" => session.DetectionTraining.Train(project, node.Id, new DetectionTrainConfig
            {
                Epochs = 1,
                BatchSize = 1,
                MaxSide = 64,
                DeviceMode = ComputeDeviceMode.Cpu,
                CpuThreads = 1,
                PretrainedModelPath = pretrained
            },
            [
                new DetectionTrainSample
                {
                    ImageId = image.Id, Width = ImgW, Height = ImgH, Channels = 3, Image = rgb,
                    Ignore = new byte[ImgW * ImgH],
                    Boxes = [new DetectionBox { ClassId = 1, X = 6, Y = 6, Width = 10, Height = 10 }]
                }
            ]),
            "location" or "assembly-check" => session.LocationTraining.Train(project, node.Id, new LocationTrainConfig
            {
                Epochs = 1,
                BatchSize = 1,
                AutoMaxSide = false,
                MaxSide = 64,
                DeviceMode = ComputeDeviceMode.Cpu,
                CpuThreads = 1,
                PretrainedModelPath = pretrained
            },
            [
                new LocationTrainSample
                {
                    ImageId = image.Id, Width = ImgW, Height = ImgH, Channels = 3, Image = rgb,
                    Points = [new LocationPoint { ClassId = 1, X = 16, Y = 16, Width = 8, Height = 8 }]
                }
            ]),
            "ocr" => session.OcrTraining.Train(project, node.Id, new OcrTrainConfig
            {
                Epochs = 1,
                BatchSize = 1,
                MaxSide = 64,
                DeviceMode = ComputeDeviceMode.Cpu,
                CpuThreads = 1,
                PretrainedModelPath = pretrained
            },
            [
                new OcrTrainSample
                {
                    ImageId = image.Id, Width = ImgW, Height = ImgH, Channels = 3, Image = rgb,
                    Boxes = [new OcrCharBox { ClassId = 1, Text = "A", X = 8, Y = 8, Width = 10, Height = 12 }]
                }
            ]),
            "unsuper-segment" => session.UnsuperSegTraining.Train(project, node.Id, new UnsupervisedSegTrainConfig
            {
                Epochs = 1,
                BatchSize = 1,
                InputWidth = 32,
                InputHeight = 32,
                DeviceMode = ComputeDeviceMode.Cpu,
                CpuThreads = 1,
                PretrainedModelPath = pretrained
            },
            [
                new UnsupervisedTrainSample { ImageId = image.Id, Width = ImgW, Height = ImgH, Channels = 3, Image = rgb, Status = UnsupervisedImageStatus.Ok }
            ], [image.Id]),
            "unsuper-classify" => session.UnsuperClsTraining.Train(project, node.Id, new UnsupervisedClsTrainConfig
            {
                Epochs = 1,
                BatchSize = 1,
                InputWidth = 32,
                InputHeight = 32,
                DeviceMode = ComputeDeviceMode.Cpu,
                CpuThreads = 1,
                PretrainedModelPath = pretrained
            },
            [
                new UnsupervisedTrainSample { ImageId = image.Id, Width = ImgW, Height = ImgH, Channels = 3, Image = rgb, Status = UnsupervisedImageStatus.Ok }
            ], [image.Id]),
            _ => new NativeCallResult { Success = false, Message = "未知模組" }
        };
    }

    private static NativeCallResult InferModule(StudioSession session, OpenProjectState project, FlowNodeRecord node, ProjectImageRecord image)
    {
        var rgb = SolidRgb(ImgW, ImgH, 50, 60, 70);
        return node.TypeId switch
        {
            "segment" => session.Training.InferImage(project, node.Id, image.Id, rgb, ImgW, ImgH, 3, new SegmentationInferConfig { DeviceMode = ComputeDeviceMode.Cpu }),
            "classify" => session.ClassificationTraining.InferImage(project, node.Id, image.Id, rgb, ImgW, ImgH, 3, new ClassificationInferConfig { DeviceMode = ComputeDeviceMode.Cpu }),
            "detection" => session.DetectionTraining.InferImage(project, node.Id, image.Id, rgb, ImgW, ImgH, 3, new DetectionInferConfig { DeviceMode = ComputeDeviceMode.Cpu }),
            "location" or "assembly-check" => session.LocationTraining.InferImage(project.RootPath, node.Id, image.Id, new LocationTrainConfig(), new LocationInferConfig { DeviceMode = ComputeDeviceMode.Cpu }, rgb, ImgW, ImgH, 3),
            "ocr" => session.OcrTraining.Infer(project.RootPath, node.Id, new OcrTrainConfig(), new OcrInferConfig { DeviceMode = ComputeDeviceMode.Cpu }, rgb, ImgW, ImgH, 3),
            "unsuper-segment" => session.UnsuperSegTraining.InferImage(project, node.Id, image.Id, rgb, ImgW, ImgH, 3, new UnsupervisedSegInferConfig { DeviceMode = ComputeDeviceMode.Cpu }),
            "unsuper-classify" => session.UnsuperClsTraining.InferImage(project, node.Id, image.Id, rgb, ImgW, ImgH, 3, new UnsupervisedClsInferConfig { DeviceMode = ComputeDeviceMode.Cpu }),
            _ => new NativeCallResult { Success = false, Message = "未知模組" }
        };
    }

    private static ushort[] LabelWithDefect()
    {
        var label = new ushort[ImgW * ImgH];
        label[10 * ImgW + 10] = 1;
        return label;
    }

    private static ushort[] SegmentLabel40x30()
    {
        var label = new ushort[40 * 30];
        for (int y = 8; y < 14; y++)
            for (int x = 10; x < 26; x++)
                label[y * 40 + x] = 1;
        return label;
    }

    private static string WriteRgbPng(TempWorkspace tmp, string fileName, int w, int h, byte r, byte g, byte b)
    {
        var path = Path.Combine(tmp.Root, "_sources", fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, EncodeRgbPng(w, h, SolidRgb(w, h, r, g, b)));
        return path;
    }

    private static byte[] SolidRgb(int w, int h, byte r, byte g, byte b)
    {
        var rgb = new byte[w * h * 3];
        for (int i = 0; i < w * h; i++)
        {
            rgb[i * 3] = r;
            rgb[i * 3 + 1] = g;
            rgb[i * 3 + 2] = b;
        }
        return rgb;
    }

    private static byte[] SolidGray(int w, int h, byte v)
    {
        var gray = new byte[w * h];
        Array.Fill(gray, v);
        return gray;
    }

    private static byte[] EncodeRgbPng(int width, int height, byte[] rgb)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var ihdr = new byte[13];
        WriteBe(ihdr, 0, width);
        WriteBe(ihdr, 4, height);
        ihdr[8] = 8;
        ihdr[9] = 2;
        WriteChunk(ms, "IHDR", ihdr);
        var raw = new byte[(width * 3 + 1) * height];
        for (int y = 0; y < height; y++)
        {
            raw[y * (width * 3 + 1)] = 0;
            Buffer.BlockCopy(rgb, y * width * 3, raw, y * (width * 3 + 1) + 1, width * 3);
        }
        using var compressed = new MemoryStream();
        using (var zs = new System.IO.Compression.ZLibStream(compressed, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true))
            zs.Write(raw);
        WriteChunk(ms, "IDAT", compressed.ToArray());
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static byte[] Build24BitBmp(int width, int height, byte[] rgb)
    {
        int stride = ((width * 3 + 3) / 4) * 4;
        int pixelOffset = 54;
        var data = new byte[pixelOffset + stride * height];
        data[0] = (byte)'B';
        data[1] = (byte)'M';
        BitConverter.GetBytes(data.Length).CopyTo(data, 2);
        BitConverter.GetBytes(pixelOffset).CopyTo(data, 10);
        BitConverter.GetBytes(40).CopyTo(data, 14);
        BitConverter.GetBytes(width).CopyTo(data, 18);
        BitConverter.GetBytes(height).CopyTo(data, 22);
        data[26] = 1;
        data[28] = 24;
        BitConverter.GetBytes(stride * height).CopyTo(data, 34);
        for (int y = 0; y < height; y++)
        {
            int dst = pixelOffset + (height - 1 - y) * stride;
            for (int x = 0; x < width; x++)
            {
                int si = (y * width + x) * 3;
                data[dst + x * 3] = rgb[si + 2];
                data[dst + x * 3 + 1] = rgb[si + 1];
                data[dst + x * 3 + 2] = rgb[si];
            }
        }
        return data;
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        WriteBe(len, 0, data.Length);
        stream.Write(len);
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        stream.Write(typeBytes);
        stream.Write(data);
        uint crc = Crc32(typeBytes, data);
        Span<byte> crcBytes = stackalloc byte[4];
        WriteBe(crcBytes, 0, (int)crc);
        stream.Write(crcBytes);
    }

    private static void WriteBe(Span<byte> dest, int offset, int value)
    {
        dest[offset] = (byte)(value >> 24);
        dest[offset + 1] = (byte)(value >> 16);
        dest[offset + 2] = (byte)(value >> 8);
        dest[offset + 3] = (byte)value;
    }

    private static uint Crc32(byte[] type, byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var b in type.Concat(data))
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
        }
        return crc ^ 0xFFFFFFFF;
    }
}
