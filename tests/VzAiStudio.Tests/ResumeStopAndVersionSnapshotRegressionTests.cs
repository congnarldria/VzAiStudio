using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Core.VlmDetection;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>
/// 續訓檢查點、提早停止誠實訊息／不覆寫舊權重、VLM 本機預設後端，以及版本快照／SyncWithFlow 回歸測試。
/// </summary>
public sealed class ResumeStopAndVersionSnapshotRegressionTests : IDisposable
{
    private readonly string _tempRoot;

    public ResumeStopAndVersionSnapshotRegressionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "VzAiStudio_ResumeStopVer_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // 忽略暫存清理失敗
        }
    }

    [Fact]
    public void BuildTrainSuccessMessage_DistinguishesNormal_EarlyStopSaved_And_ImmediateStopUnsaved()
    {
        string normal = NativeSegmentationBridge.BuildTrainSuccessMessage("檢測訓練", """{"ok":true,"stopped":false,"savedCheckpoint":true,"epochsFinished":6}""");
        string stoppedSaved = NativeSegmentationBridge.BuildTrainSuccessMessage("檢測訓練", """{"ok":true,"stopped":true,"savedCheckpoint":true,"epochsFinished":2}""");
        string stoppedUnsaved = NativeSegmentationBridge.BuildTrainSuccessMessage("檢測訓練", """{"ok":true,"stopped":true,"savedCheckpoint":false,"epochsFinished":0}""");

        Assert.Equal("檢測訓練完成。", normal);
        Assert.Contains("已中途停止", stoppedSaved);
        Assert.Contains("2 輪", stoppedSaved);
        Assert.Contains("已中途停止", stoppedUnsaved);
        Assert.Contains("未覆寫既有權重", stoppedUnsaved);
        Assert.True(NativeSegmentationBridge.DidSaveCheckpoint("""{"savedCheckpoint":true}"""));
        Assert.False(NativeSegmentationBridge.DidSaveCheckpoint("""{"savedCheckpoint":false}"""));
    }

    [Fact]
    public void Segmentation_CanResume_RequiresWeightsOptimizerAndResumeMeta()
    {
        var session = new StudioSession(Path.Combine(_tempRoot, "settings"));
        var proj = session.Projects.Create(Path.Combine(_tempRoot, "segproj"), "SegResume", "");
        var editor = new FlowEditorState(proj.Flow);
        var input = FlowGraph.FindInputNode(editor.Document)!;
        editor.AddNode("segment", input.Id);
        session.Flows.Save(proj.RootPath, editor.Document);
        proj.Flow = editor.Document;
        var node = proj.Flow.Nodes.First(n => n.TypeId == "segment");

        Assert.False(session.Training.CanResume(proj.RootPath, node.Id));

        string dir = SegmentationTrainingService.NodeDir(proj.RootPath, node.Id);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, StudioFormat.ModelWeightsFileName), [1, 2, 3]);
        Assert.False(session.Training.CanResume(proj.RootPath, node.Id));

        File.WriteAllBytes(Path.Combine(dir, StudioFormat.ModelOptimizerFileName), [4, 5, 6]);
        Assert.False(session.Training.CanResume(proj.RootPath, node.Id));

        ResumeCheckpointStore.Save(dir, new ResumeMetaDocument
        {
            NodeId = node.Id,
            Module = "segment",
            CompletedEpochs = 3,
            TargetEpochs = 3,
            WeightsFile = StudioFormat.ModelWeightsFileName,
            OptimizerFile = StudioFormat.ModelOptimizerFileName
        });
        Assert.True(session.Training.CanResume(proj.RootPath, node.Id));
        var loaded = session.Training.TryLoadResumeMeta(proj.RootPath, node.Id);
        Assert.NotNull(loaded);
        Assert.Equal(3, loaded!.CompletedEpochs);
    }

    [Fact]
    public void Vlm_LoadThresholdsOrDefault_UsesLocalAdapterWhenTrainedWeightsExist()
    {
        var session = new StudioSession(Path.Combine(_tempRoot, "settings"));
        var proj = session.Projects.Create(Path.Combine(_tempRoot, "vlmproj"), "VlmDefault", "");
        var editor = new FlowEditorState(proj.Flow);
        var input = FlowGraph.FindInputNode(editor.Document)!;
        editor.AddNode("vlm-detection", input.Id);
        session.Flows.Save(proj.RootPath, editor.Document);
        proj.Flow = editor.Document;
        var node = proj.Flow.Nodes.First(n => n.TypeId == "vlm-detection");

        // 尚未訓練本機權重時維持預設遠端端點
        var before = session.VlmTraining.LoadThresholdsOrDefault(proj.RootPath, node.Id);
        Assert.Equal(VlmBackendKind.OpenAiCompatible, before.Backend);

        // 已有本機微調權重且尚未手動存 thresholds.json 時，自動預設本機微調後端
        string dir = VlmTrainingService.NodeDir(proj.RootPath, node.Id);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, StudioFormat.VlmWeightsFileName), [1, 2, 3, 4]);

        var after = session.VlmTraining.LoadThresholdsOrDefault(proj.RootPath, node.Id);
        Assert.Equal(VlmBackendKind.LocalLibTorchAdapter, after.Backend);
    }

    [Fact]
    public void VersionService_SaveCurrent_SyncsDeletedLabelsBeforeSnapshot_AndRollbackRestoresViewsMetaAndThresholds()
    {
        var session = new StudioSession(Path.Combine(_tempRoot, "settings"));
        var proj = session.Projects.Create(Path.Combine(_tempRoot, "verproj"), "VerSync", "");

        // 建立一張合法 16x16 PNG 並匯入專案
        string bmpPath = Path.Combine(_tempRoot, "tiny.bmp");
        WriteTinyBmp(bmpPath, 32, 32);
        session.Imports.ImportFiles(proj, [bmpPath]);
        var img = proj.Catalog.Images[0];

        var editor = new FlowEditorState(proj.Flow);
        var input = FlowGraph.FindInputNode(editor.Document)!;
        editor.AddNode(ToolRegistry.ViewConverterTypeId, input.Id);
        var vcNode = editor.Document.Nodes.First(n => n.TypeId == ToolRegistry.ViewConverterTypeId);
        editor.AddNode("detection", vcNode.Id);
        editor.AddNode("unsuper-segment", vcNode.Id);
        session.Flows.Save(proj.RootPath, editor.Document);
        proj.Flow = editor.Document;

        var detNode = proj.Flow.Nodes.First(n => n.TypeId == "detection");
        var usegNode = proj.Flow.Nodes.First(n => n.TypeId == "unsuper-segment");

        // 套用 2 視圖
        var vcDoc = session.ViewConverters.LoadOrCreate(proj, vcNode.Id);
        var vcEd = new ViewConverterEditorState(vcDoc);
        vcEd.Document.Images[img.Id].Views =
        [
            new ViewItem { ViewId = "v1", Cx = 8, Cy = 8, Width = 16, Height = 16, Source = ViewSourceKind.Manual },
            new ViewItem { ViewId = "v2", Cx = 24, Cy = 8, Width = 16, Height = 16, Source = ViewSourceKind.Manual }
        ];
        Assert.True(vcEd.Apply(true, false).Success);
        session.ViewConverters.Save(proj.RootPath, vcEd.Document);

        // 寫入檢測標注與模型中繼資料、非監督分割 thresholds.json
        var detDoc = session.Detections.LoadOrCreate(proj, detNode.Id);
        session.Detections.SaveView(proj.RootPath, detDoc, img.Id, "v1", 16, 16,
            [new DetectionBox { ClassId = 1, X = 2, Y = 2, Width = 8, Height = 8 }], new byte[16 * 16]);
        string detModelDir = DetectionTrainingService.NodeDir(proj.RootPath, detNode.Id);
        Directory.CreateDirectory(detModelDir);
        File.WriteAllBytes(Path.Combine(detModelDir, StudioFormat.DetectionWeightsFileName), [9, 8, 7]);
        JsonFileStore.Write(Path.Combine(detModelDir, StudioFormat.ModelMetaFileName), new { format = "vzmodel", numClasses = 1, inputWidth = 128 });
        session.UnsuperSegTraining.SaveInfer(proj.RootPath, usegNode.Id, new UnsupervisedSegInferConfig { PixelThreshold = 0.41, FeatureMinArea = 9 });

        // 存 v1
        var v1 = session.Versions.SaveCurrent(proj, "v1", "含 2 視圖與模型");

        // 刪除 detection 節點後存 v2（SaveCurrent 應先同步標注再快照，v2 不得夾帶已刪節點的標注）
        var ed2 = new FlowEditorState(proj.Flow);
        ed2.DeleteNode(detNode.Id, FlowDeleteMode.DisconnectDownstream);
        session.Flows.Save(proj.RootPath, ed2.Document);
        proj.Flow = ed2.Document;

        var v2 = session.Versions.SaveCurrent(proj, "v2", "已刪檢測節點");
        string v2DetLabelDir = Path.Combine(proj.RootPath, StudioFormat.VersionsFolderName, v2.Id, StudioFormat.VersionLabelsFolderName, detNode.Id);
        Assert.False(Directory.Exists(v2DetLabelDir));

        // 竄改視圖與 thresholds 後回退至 v1
        var vcEd2 = new ViewConverterEditorState(vcEd.Document);
        vcEd2.Document.Images[img.Id].Views = [new ViewItem { ViewId = "only1", Cx = 16, Cy = 16, Width = 32, Height = 32 }];
        vcEd2.Apply(true, false);
        session.ViewConverters.Save(proj.RootPath, vcEd2.Document);
        session.UnsuperSegTraining.SaveInfer(proj.RootPath, usegNode.Id, new UnsupervisedSegInferConfig { PixelThreshold = 0.92, FeatureMinArea = 500 });

        session.Versions.RequestRollback(proj, v1.Id);
        var reopened = session.Projects.Open(proj.RootPath);

        Assert.Contains(reopened.Flow.Nodes, n => n.Id == detNode.Id);
        var restoredVc = session.ViewConverters.PeekOrDefault(reopened.RootPath, vcNode.Id);
        Assert.True(restoredVc.Applied);
        Assert.Equal(2, restoredVc.Images[img.Id].Views.Count);
        Assert.Single(session.Detections.LoadBoxes(reopened.RootPath, detNode.Id, img.Id, "v1"));
        Assert.True(File.Exists(Path.Combine(DetectionTrainingService.NodeDir(reopened.RootPath, detNode.Id), StudioFormat.ModelMetaFileName)));
        var restoredThresh = session.UnsuperSegTraining.LoadInferOrDefault(reopened.RootPath, usegNode.Id);
        Assert.Equal(0.41, restoredThresh.PixelThreshold, 3);
        Assert.Equal(9, restoredThresh.FeatureMinArea, 3);
    }

    [Fact]
    public void ModelExportService_PreservesMetaAndThresholds_AndExcludesTrainAndPredictionCaches()
    {
        var session = new StudioSession(Path.Combine(_tempRoot, "settings"));
        var proj = session.Projects.Create(Path.Combine(_tempRoot, "expproj"), "ExpPkg", "");
        string nodeId = "node_useg_1";
        string nodeDir = Path.Combine(proj.RootPath, StudioFormat.ModelsFolderName, nodeId);
        Directory.CreateDirectory(Path.Combine(nodeDir, "train-cache"));
        Directory.CreateDirectory(Path.Combine(nodeDir, StudioFormat.PredictionsFolderName));
        File.WriteAllBytes(Path.Combine(nodeDir, StudioFormat.UnsuperSegWeightsFileName), [1, 2, 3, 4]);
        File.WriteAllText(Path.Combine(nodeDir, StudioFormat.ModelMetaFileName), """{"format":"vzmodel"}""");
        File.WriteAllText(Path.Combine(nodeDir, StudioFormat.ThresholdsFileName), """{"pixelThreshold":0.35}""");
        File.WriteAllBytes(Path.Combine(nodeDir, "train-cache", "tmp.rgb"), [0, 0]);
        File.WriteAllBytes(Path.Combine(nodeDir, StudioFormat.PredictionsFolderName, "img1.vzprd"), [0, 0]);

        string outDir = Path.Combine(_tempRoot, "exported");
        var exporter = new ModelExportService();
        exporter.Export(proj, nodeId, "unsuper-segment", "非監督分割", outDir);
        var manifest = exporter.ReadManifest(outDir);

        Assert.Contains(StudioFormat.UnsuperSegWeightsFileName, manifest.Files);
        Assert.Contains(StudioFormat.ModelMetaFileName, manifest.Files);
        Assert.Contains(StudioFormat.ThresholdsFileName, manifest.Files);
        Assert.DoesNotContain(manifest.Files, f => f.StartsWith("train-cache/", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(manifest.Files, f => f.StartsWith(StudioFormat.PredictionsFolderName + "/", StringComparison.OrdinalIgnoreCase));
    }

    private static void WriteTinyBmp(string path, int width, int height)
    {
        int stride = (width * 3 + 3) & ~3;
        int imgSize = stride * height;
        int fileSize = 54 + imgSize;
        var bytes = new byte[fileSize];
        bytes[0] = (byte)'B'; bytes[1] = (byte)'M';
        BitConverter.GetBytes(fileSize).CopyTo(bytes, 2);
        BitConverter.GetBytes(54).CopyTo(bytes, 10);
        BitConverter.GetBytes(40).CopyTo(bytes, 14);
        BitConverter.GetBytes(width).CopyTo(bytes, 18);
        BitConverter.GetBytes(height).CopyTo(bytes, 22);
        BitConverter.GetBytes((short)1).CopyTo(bytes, 26);
        BitConverter.GetBytes((short)24).CopyTo(bytes, 28);
        BitConverter.GetBytes(imgSize).CopyTo(bytes, 34);
        File.WriteAllBytes(path, bytes);
    }
}
