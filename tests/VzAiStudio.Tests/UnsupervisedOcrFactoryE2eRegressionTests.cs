using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Inference;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Sdk;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// 非監督分割、非監督分類、OCR 與工廠模式端到端實測回歸測試：
/// 1. FactoryResultMapper 非監督分割依已保存閾值重算真實缺陷區域，不再硬寫 0.5 與產生全圖假框。
/// 2. FactoryResultMapper OCR 解析原生 JSON 時對照字元色盤並讀取 elapsedMs。
/// 3. 模型匯出對非監督分割、非監督分類、OCR 均排除 predictions 快取與 train-cache，並保留 model-meta.json。
/// 4. 工廠模式執行非監督分割（含上游視圖）時，快取寫入工廠影像識別碼，不覆寫常規來源影像快取；
///    並驗證 VzInferenceRunner（CPU-only）可端到端執行已訓練非監督分割與非監督分類專案。
/// </summary>
public sealed class UnsupervisedOcrFactoryE2eRegressionTests
{
    [Fact]
    public void FactoryResultMapper_UnsuperSeg_UsesSavedThresholdsAndRealDefectRegions()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("工廠非監督分割閾值與區域");
        var node = AddNode(tmp.Session, project, "unsuper-segment", "非監督分割",
            project.Flow.Nodes.First(n => n.TypeId == ToolRegistry.InputTypeId).Id);

        const int w = 16, h = 16;
        var scores = new float[w * h];
        Array.Fill(scores, 0.1f);
        // 在 (4,5)~(6,7) 建立 3x3 真實異常區域（面積 9，分數 0.85）
        for (int y = 5; y <= 7; y++)
            for (int x = 4; x <= 6; x++)
                scores[y * w + x] = 0.85f;

        UnsupervisedSegTrainingService.SaveScoreCache(project.RootPath, node.Id, new UnsupervisedScoreCache
        {
            ImageId = "fac01",
            Width = w,
            Height = h,
            ImageScore = 0.85,
            ElapsedMs = 12.3,
            Scores = scores
        });

        // 閾值 0.7：應檢出 1 個 3x3 缺陷區域（而非 16x16 全圖假框）
        tmp.Session.UnsuperSegTraining.SaveInfer(project.RootPath, node.Id, new UnsupervisedSegInferConfig
        {
            PixelThreshold = 0.7,
            RegionThreshold = 0.7
        });
        var ng = FactoryResultMapper.FromInference(tmp.Session, project, node, "fac01",
            new NativeCallResult { Success = true, Message = "ok" });
        Assert.True(ng.Success);
        Assert.False(ng.PredictedOk);
        Assert.Equal("NG", ng.PredictedClass);
        Assert.Equal(12.3, ng.ElapsedMs, 3);
        var item = Assert.Single(ng.Items);
        Assert.Equal(4, item.X, 3);
        Assert.Equal(5, item.Y, 3);
        Assert.Equal(3, item.Width, 3);
        Assert.Equal(3, item.Height, 3);
        Assert.Equal(9, item.Area, 3);

        // 提高閾值到 0.95：同一份快取應改判 OK 且無缺陷項目（證實不再硬寫 0.5）
        tmp.Session.UnsuperSegTraining.SaveInfer(project.RootPath, node.Id, new UnsupervisedSegInferConfig
        {
            PixelThreshold = 0.95,
            RegionThreshold = 0.95
        });
        var ok = FactoryResultMapper.FromInference(tmp.Session, project, node, "fac01",
            new NativeCallResult { Success = true, Message = "ok" });
        Assert.True(ok.Success);
        Assert.True(ok.PredictedOk);
        Assert.Equal("OK", ok.PredictedClass);
        Assert.Empty(ok.Items);
    }

    [Fact]
    public void FactoryResultMapper_Ocr_ResolvesClassIdThroughPaletteAndReadsElapsedMs()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("工廠OCR色盤對照");
        var node = AddNode(tmp.Session, project, "ocr", "字元識別",
            project.Flow.Nodes.First(n => n.TypeId == ToolRegistry.InputTypeId).Id);

        var ocrDoc = tmp.Session.Ocrs.LoadOrCreate(project, node.Id);
        ocrDoc.Palette.Classes.Clear();
        ocrDoc.Palette.Classes.Add(new OcrLabelClass { Id = 1, Name = "M", Character = "M" });
        ocrDoc.Palette.Classes.Add(new OcrLabelClass { Id = 2, Name = "6", Character = "6" });
        tmp.Session.Ocrs.Save(project.RootPath, ocrDoc);

        const string json = """{"ok":true,"elapsedMs":18.5,"chars":[{"classId":1,"score":0.91,"x":10,"y":20,"w":8,"h":12},{"classId":2,"score":0.88,"x":22,"y":20,"w":8,"h":12}]}""";
        var mapped = FactoryResultMapper.FromInference(tmp.Session, project, node, "fac_ocr01",
            new NativeCallResult { Success = true, Message = "ok", Json = json });

        Assert.True(mapped.Success);
        Assert.True(mapped.PredictedOk);
        Assert.Equal(18.5, mapped.ElapsedMs, 3);
        Assert.Equal("M6", mapped.PredictedClass);
        Assert.Equal(2, mapped.Items.Count);
        Assert.Equal("M", mapped.Items[0].ClassName);
        Assert.Equal("6", mapped.Items[1].ClassName);
    }

    [Theory]
    [InlineData("unsuper-segment", StudioFormat.UnsuperSegWeightsFileName, "img01.vzuseg.json")]
    [InlineData("unsuper-classify", StudioFormat.UnsuperClsWeightsFileName, "img01.vzucls.json")]
    [InlineData("ocr", StudioFormat.OcrWeightsFileName, "img01.vzocr.json")]
    public void ModelExport_ExcludesPredictionCachesAndTrainCache_ForUnsuperAndOcr(
        string typeId, string weightsFile, string cacheFile)
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("匯出快取排除_" + typeId);
        const string nodeId = "node01";
        var modelDir = Path.Combine(project.RootPath, StudioFormat.ModelsFolderName, nodeId);
        Directory.CreateDirectory(Path.Combine(modelDir, StudioFormat.PredictionsFolderName));
        Directory.CreateDirectory(Path.Combine(modelDir, "train-cache"));
        File.WriteAllText(Path.Combine(modelDir, weightsFile), "dummy-weights");
        File.WriteAllText(Path.Combine(modelDir, StudioFormat.ModelMetaFileName), """{"format":"vzmodel"}""");
        File.WriteAllText(Path.Combine(modelDir, StudioFormat.PredictionsFolderName, cacheFile), "{}");
        File.WriteAllText(Path.Combine(modelDir, "train-cache", "0.rgb"), "raw");

        var exportDir = Path.Combine(Path.GetDirectoryName(project.RootPath)!, "export_" + typeId);
        tmp.Session.ModelExport.Export(project, nodeId, typeId, "測試模組", exportDir);
        var manifest = tmp.Session.ModelExport.ReadManifest(exportDir);

        Assert.Contains(weightsFile, manifest.Files);
        Assert.Contains(StudioFormat.ModelMetaFileName, manifest.Files);
        Assert.DoesNotContain(manifest.Files, f => f.Contains(StudioFormat.PredictionsFolderName, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(manifest.Files, f => f.Contains("train-cache", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void FactoryInference_AndSdkRunner_UnsuperSegWithUpstreamRoi_WritesFactoryCacheWithoutClobberingSource()
    {
        using var tmp = new TempWorkspace();
        if (!tmp.Session.Training.Native.EnsureReadyForCompute().Success)
            return; // 無原生 DLL 的純靜態環境安全略過

        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("工廠非監督分割快取與SDK驗證");
        var scratchDir = Path.GetDirectoryName(project.RootPath)!;

        // 建立 2 張 64x48 真實 24-bit BMP 並匯入
        var bmpPaths = new List<string>();
        for (int i = 0; i < 2; i++)
        {
            var p = Path.Combine(scratchDir, $"sample_{i}.bmp");
            File.WriteAllBytes(p, CreateSolidBmp24(64, 48, (byte)(120 + i * 5), 125, 130));
            bmpPaths.Add(p);
        }

        var imported = tmp.Session.Imports.ImportFiles(project, bmpPaths).ImportedImages;
        var input = project.Flow.Nodes.First(n => n.TypeId == ToolRegistry.InputTypeId);
        var vc = AddNode(tmp.Session, project, ToolRegistry.ViewConverterTypeId, "視圖轉換", input.Id);
        var segNode = AddNode(tmp.Session, project, "unsuper-segment", "非監督分割", vc.Id);
        var clsNode = AddNode(tmp.Session, project, "unsuper-classify", "非監督分類", vc.Id);

        // 在每張圖上套用單一偏心 ROI (x=16, y=12, w=32, h=24)
        var vcDoc = tmp.Session.ViewConverters.LoadOrCreate(project, vc.Id);
        var editor = new ViewConverterEditorState(vcDoc);
        editor.EnsureImages(imported.Select(im => (im.Id, 64.0, 48.0)));
        foreach (var im in imported)
        {
            editor.CurrentImageId = im.Id;
            editor.AddManualView(16, 12, 48, 36);
            editor.Document.Images[im.Id].Views.RemoveAll(v => v.Source == ViewSourceKind.Default);
        }
        Assert.True(editor.Apply(confirmLargeChange: true, downstreamIsClassifyLike: false).Success);
        tmp.Session.ViewConverters.Save(project.RootPath, editor.Document);

        // 用 CPU 快速訓練 1 epoch 的真實模型
        var samples = imported.Select(im =>
        {
            var full = StudioImageCodec.DecodeFile(ProjectService.ResolveImagePath(project.RootPath, im)).Buffer;
            var target = UpstreamViewResolver.ResolveExecutionTargets(project.Flow, segNode.Id, im.Id, id => tmp.Session.ViewConverters.PeekOrDefault(project.RootPath, id))[0];
            var (crop, cw, ch) = ViewImageCropper.CropRgb(full.Rgb, full.Width, full.Height, 3, target.View);
            return new UnsupervisedTrainSample { ImageId = im.Id, Width = cw, Height = ch, Channels = 3, Image = crop, Status = UnsupervisedImageStatus.Ok };
        }).ToList();

        Assert.True(tmp.Session.UnsuperSegTraining.Train(project, segNode.Id,
            new UnsupervisedSegTrainConfig { Epochs = 1, BatchSize = 2, InputWidth = 32, InputHeight = 32, DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 2 },
            samples).Success);
        Assert.True(tmp.Session.UnsuperClsTraining.Train(project, clsNode.Id,
            new UnsupervisedClsTrainConfig { Epochs = 1, BatchSize = 2, InputWidth = 32, InputHeight = 32, DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 2 },
            samples).Success);

        // 1) 驗證工廠模式：匯入常規圖後推論，快取必須寫在 factoryImage.Id 而非 SourceProjectImageId
        tmp.Session.UnsuperSegTraining.SaveInfer(project.RootPath, segNode.Id,
            new UnsupervisedSegInferConfig { DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 2, PixelThreshold = 0.01, RegionThreshold = 0.01 });
        tmp.Session.UnsuperClsTraining.SaveInfer(project.RootPath, clsNode.Id,
            new UnsupervisedClsInferConfig { DeviceMode = ComputeDeviceMode.Cpu, CpuThreads = 2, NgThreshold = 0.5 });

        var facImg = Assert.Single(tmp.Session.Factory.ImportFromRegularInput(project, [imported[0].Id]));
        var factoryInfer = new FactoryInferenceService(tmp.Session);
        var facSegRes = factoryInfer.InferOne(project, facImg, segNode);
        Assert.True(facSegRes.Success, facSegRes.Message);
        Assert.NotNull(tmp.Session.UnsuperSegTraining.TryLoadScoreCache(project.RootPath, segNode.Id, facImg.Id));
        Assert.Null(tmp.Session.UnsuperSegTraining.TryLoadScoreCache(project.RootPath, segNode.Id, facImg.SourceProjectImageId!));

        // 2) 驗證 VzInferenceRunner（CPU-only）端到端執行非監督分割與非監督分類並讀取已保存閾值
        using var runner = new VzInferenceRunner(new VzInferenceOptions { DeviceMode = VzDeviceMode.Cpu, CpuThreads = 2 });
        runner.LoadProject(project.RootPath);
        var sdkRes = runner.Infer(VzImageInput.FromFile(ProjectService.ResolveImagePath(project.RootPath, imported[0])));
        Assert.True(sdkRes.Ok, sdkRes.ErrorMessage);
        Assert.Equal(VzNodeStatus.Completed, Assert.Single(sdkRes.Nodes, n => n.NodeId == segNode.Id).Status);
        Assert.Equal(VzNodeStatus.Completed, Assert.Single(sdkRes.Nodes, n => n.NodeId == clsNode.Id).Status);
    }

    private static FlowNodeRecord AddNode(StudioSession session, OpenProjectState proj, string typeId, string name, string parentId)
    {
        var node = new FlowNodeRecord { Id = Guid.NewGuid().ToString("N")[..12], TypeId = typeId, DisplayName = name, Enabled = true };
        proj.Flow.Nodes.Add(node);
        proj.Flow.Edges.Add(new FlowEdgeRecord { FromNodeId = parentId, ToNodeId = node.Id });
        session.Flows.Save(proj.RootPath, proj.Flow);
        return node;
    }

    private static byte[] CreateSolidBmp24(int width, int height, byte r, byte g, byte b)
    {
        int rowStride = (width * 3 + 3) & ~3;
        int pixelBytes = rowStride * height;
        int fileSize = 54 + pixelBytes;
        var buf = new byte[fileSize];
        buf[0] = (byte)'B';
        buf[1] = (byte)'M';
        BitConverter.GetBytes(fileSize).CopyTo(buf, 2);
        BitConverter.GetBytes(54).CopyTo(buf, 10);
        BitConverter.GetBytes(40).CopyTo(buf, 14);
        BitConverter.GetBytes(width).CopyTo(buf, 18);
        BitConverter.GetBytes(height).CopyTo(buf, 22);
        BitConverter.GetBytes((short)1).CopyTo(buf, 26);
        BitConverter.GetBytes((short)24).CopyTo(buf, 28);
        BitConverter.GetBytes(pixelBytes).CopyTo(buf, 34);
        for (int y = 0; y < height; y++)
        {
            int row = 54 + y * rowStride;
            for (int x = 0; x < width; x++)
            {
                buf[row + x * 3] = b;
                buf[row + x * 3 + 1] = g;
                buf[row + x * 3 + 2] = r;
            }
        }
        return buf;
    }
}
