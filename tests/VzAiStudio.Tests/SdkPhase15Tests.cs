using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Tooling;
using VzAiStudio.Sdk;
using VzAiStudio.SdkSample;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>第 15 階段：C# 二次開發推理介面、CPU fallback、模型封裝與範例參數。</summary>
public sealed class SdkPhase15Tests
{
    [Fact]
    public void ImageInput_FromFile_SupportsChinesePath_AndBmp()
    {
        using var tmp = new TempWorkspace();
        var dir = Path.Combine(tmp.Root, "中文路徑資料");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "測試圖.bmp");
        VzSyntheticDemo.WriteNgBitmap(path);

        var image = VzImageInput.FromFile(path);
        Assert.Equal(64, image.Width);
        Assert.Equal(64, image.Height);
        Assert.Equal(3, image.Channels);
        Assert.True(image.Rgb.Length >= 64 * 64 * 3);
    }

    [Fact]
    public void ImageInput_FromRawPixels_GrayAndColor_WithStride()
    {
        var gray = new byte[8 * 6];
        Array.Fill(gray, (byte)90);
        var g = VzImageInput.FromRawPixels(gray, 8, 6, 1);
        Assert.Equal(1, g.Channels);
        Assert.True(g.IsGrayscale);
        Assert.Equal(90, g.Rgb[0]);

        int stride = 8 * 3 + 4;
        var color = new byte[stride * 6];
        for (int y = 0; y < 6; y++)
        for (int x = 0; x < 8; x++)
        {
            int i = y * stride + x * 3;
            color[i] = 10; color[i + 1] = 20; color[i + 2] = 30;
        }

        var c = VzImageInput.FromRawPixels(color, 8, 6, 3, stride);
        Assert.Equal(3, c.Channels);
        Assert.Equal(10, c.Rgb[0]);
        Assert.Equal(20, c.Rgb[1]);
        Assert.Equal(30, c.Rgb[2]);
    }

    [Fact]
    public void ImageInput_InvalidSizeOrLength_HasClearChineseError()
    {
        var size = Assert.Throws<InvalidOperationException>(() => VzImageInput.FromRawPixels(new byte[10], 0, 4, 1));
        Assert.Contains("寬高", size.Message);

        var channels = Assert.Throws<InvalidOperationException>(() => VzImageInput.FromRawPixels(new byte[100], 4, 4, 2));
        Assert.Contains("通道數", channels.Message);

        var length = Assert.Throws<InvalidOperationException>(() => VzImageInput.FromRawPixels(new byte[3], 4, 4, 1));
        Assert.Contains("長度不足", length.Message);

        var stride = Assert.Throws<InvalidOperationException>(() => VzImageInput.FromRawPixels(new byte[100], 4, 4, 3, 2));
        Assert.Contains("stride", stride.Message);
    }

    [Fact]
    public void ImageInput_FromEncodedBytes_RejectsUnknownFormat()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => VzImageInput.FromEncodedBytes([1, 2, 3, 4], "未知.bin"));
        Assert.Contains("無法辨識影像格式", ex.Message);
    }

    [Fact]
    public void ProbeHardware_AndDeviceOptions_CpuFallbackAndHonestCudaFailure()
    {
        using var runner = new VzInferenceRunner(new VzInferenceOptions
        {
            DeviceMode = VzDeviceMode.Auto,
            MaxGpuCount = 1
        });
        var hw = runner.ProbeHardware();
        Assert.True(hw.CpuThreads >= 1);
        Assert.False(string.IsNullOrWhiteSpace(hw.Message));

        using var forced = new VzInferenceRunner(new VzInferenceOptions
        {
            DeviceMode = VzDeviceMode.Cuda,
            MaxGpuCount = 0
        });
        var forcedHw = forced.ProbeHardware();
        Assert.Equal("CPU", forcedHw.DefaultDevice);
        Assert.Contains("CPU", forcedHw.Message);

        using var tmp = new TempWorkspace();
        var project = VzSyntheticDemo.CreateProject(tmp.Root, "裝置專案");
        using var cpu = new VzInferenceRunner(new VzInferenceOptions { DeviceMode = VzDeviceMode.Cpu, MaxGpuCount = 0 });
        cpu.LoadProject(project);
        var cpuResult = cpu.Infer(VzSyntheticDemo.CreateOkImage());
        Assert.True(cpuResult.Ok, cpuResult.ErrorMessage);
        Assert.Equal("CPU", cpuResult.ResolvedDevice);
        Assert.False(cpuResult.UsedFp16);

        using var auto = new VzInferenceRunner(new VzInferenceOptions { DeviceMode = VzDeviceMode.Auto, MaxGpuCount = 1 });
        auto.LoadProject(project);
        var autoResult = auto.Infer(VzSyntheticDemo.CreateOkImage());
        Assert.True(autoResult.Ok, autoResult.ErrorMessage);
        if (!auto.ProbeHardware().CudaAvailable)
        {
            Assert.Equal("CPU", autoResult.ResolvedDevice);
            Assert.Contains("未偵測到可用 CUDA 顯卡，自動改用 CPU 執行", autoResult.DeviceMessage);
            Assert.False(autoResult.UsedFp16);
        }

        using var cuda = new VzInferenceRunner(new VzInferenceOptions { DeviceMode = VzDeviceMode.Cuda, MaxGpuCount = 1 });
        cuda.LoadProject(project);
        var cudaResult = cuda.Infer(VzSyntheticDemo.CreateOkImage());
        if (!cuda.ProbeHardware().CudaAvailable)
        {
            Assert.False(cudaResult.Ok);
            Assert.Contains("CUDA", cudaResult.ErrorMessage);
            Assert.False(cudaResult.UsedFp16);
        }
    }

    [Fact]
    public void LoadProject_ChinesePath_AndMissingFolderErrors()
    {
        using var tmp = new TempWorkspace();
        var parent = Path.Combine(tmp.Root, "中文專案父層");
        Directory.CreateDirectory(parent);
        var project = VzSyntheticDemo.CreateProject(parent, "中文專案");
        using var runner = new VzInferenceRunner(new VzInferenceOptions { DeviceMode = VzDeviceMode.Cpu, MaxGpuCount = 0 });
        runner.LoadProject(project);
        Assert.True(runner.IsLoaded);

        var missing = Assert.Throws<InvalidOperationException>(() => runner.LoadProject(Path.Combine(tmp.Root, "不存在")));
        Assert.Contains("找不到專案資料夾", missing.Message);

        var vf = Path.Combine(tmp.Root, "假模型.vfmodel");
        File.WriteAllText(vf, "not-vzmodel");
        var vfEx = Assert.Throws<InvalidOperationException>(() => runner.LoadProject(vf));
        Assert.Contains("其他軟體的模型封裝", vfEx.Message);
        Assert.Contains("不能載入", vfEx.Message);
        Assert.DoesNotContain(".vfmodel", vfEx.Message);
        Assert.DoesNotContain("\u963f\u4e18", vfEx.Message);
    }

    [Fact]
    public void LoadModelPackage_ValidCorruptAndVfmodelHonesty()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("封裝來源");
        var nodeId = "export-node";
        var modelDir = Path.Combine(project.RootPath, "models", nodeId);
        Directory.CreateDirectory(modelDir);
        File.WriteAllText(Path.Combine(modelDir, "el-classify-model.json"), "{\"classes\":[],\"recommendedThreshold\":0.55}");
        var exportDir = Path.Combine(tmp.Root, "中文封裝");
        var exported = tmp.Session.ModelExport.Export(project, nodeId, "el-classify", "EL 分類", exportDir);
        Assert.True(File.Exists(Path.Combine(exported, "manifest.json")));

        using var runner = new VzInferenceRunner(new VzInferenceOptions { DeviceMode = VzDeviceMode.Cpu, MaxGpuCount = 0 });
        runner.LoadModelPackage(exported);
        Assert.Contains("模型封裝", runner.LoadedDescription);

        var broken = Path.Combine(tmp.Root, "損壞封裝");
        Directory.CreateDirectory(broken);
        File.WriteAllText(Path.Combine(broken, "manifest.json"), "{ 這不是合法 JSON");
        var brokenEx = Assert.Throws<InvalidOperationException>(() => runner.LoadModelPackage(broken));
        Assert.True(brokenEx.Message.Contains("損壞") || brokenEx.Message.Contains("無法") || brokenEx.Message.Contains("清單"));

        var missing = Path.Combine(tmp.Root, "缺清單");
        Directory.CreateDirectory(missing);
        var missEx = Assert.Throws<InvalidOperationException>(() => runner.LoadModelPackage(missing));
        Assert.Contains("manifest.json", missEx.Message);

        var dishonest = Path.Combine(tmp.Root, "不誠實封裝");
        Directory.CreateDirectory(dishonest);
        File.WriteAllText(Path.Combine(dishonest, "manifest.json"),
            """{"format":"vzmodel-export","formatVersion":1,"product":"VzAiStudio","compatibilityNote":"看起來像官方格式","nodeId":"n","typeId":"el-classify","moduleName":"x","files":[]}""");
        var honesty = Assert.Throws<InvalidOperationException>(() => runner.LoadModelPackage(dishonest));
        Assert.Contains("不能被其他軟體載入", honesty.Message);
    }

    [Fact]
    public void EndToEnd_BlobAndJudgment_OkNg_ToJsonRoundtrip()
    {
        using var tmp = new TempWorkspace();
        var project = VzSyntheticDemo.CreateProject(tmp.Root, "端到端");
        using var runner = new VzInferenceRunner(new VzInferenceOptions { DeviceMode = VzDeviceMode.Cpu, MaxGpuCount = 0 });
        runner.LoadProject(project);

        var ok = runner.Infer(VzSyntheticDemo.CreateOkImage());
        Assert.True(ok.Ok, ok.ErrorMessage);
        Assert.Contains(ok.Nodes, n => n.ToolType == "blob-analysis" && n.Status == VzNodeStatus.Completed);
        Assert.Equal("OK", ok.Judgment.Verdict);
        Assert.True(ok.Judgment.IsOk);
        Assert.False(ok.UsedFp16);

        var ng = runner.Infer(VzSyntheticDemo.CreateNgImage());
        Assert.True(ng.Ok, ng.ErrorMessage);
        var blob = ng.Nodes.First(n => n.ToolType == "blob-analysis");
        Assert.Equal(VzNodeStatus.Completed, blob.Status);
        Assert.True(blob.Regions.Count > 0);
        Assert.True(blob.Regions[0].Area > 0);
        Assert.True(blob.Regions[0].LongSide > 0);
        Assert.Equal("NG", ng.Judgment.Verdict);
        Assert.False(ng.Judgment.IsOk);

        var json = ng.ToJson(true);
        var restored = VzInferenceResult.FromJson(json);
        Assert.Equal(ng.Judgment.Verdict, restored.Judgment.Verdict);
        Assert.Equal(ng.Nodes.Count, restored.Nodes.Count);
        Assert.Equal(ng.ResolvedDevice, restored.ResolvedDevice);
        Assert.Contains("blob-analysis", restored.Nodes.Select(n => n.ToolType));
    }

    [Fact]
    public async Task InferBatch_AndInferAsync_Cancellation()
    {
        using var tmp = new TempWorkspace();
        var project = VzSyntheticDemo.CreateProject(tmp.Root, "批次");
        using var runner = new VzInferenceRunner(new VzInferenceOptions { DeviceMode = VzDeviceMode.Cpu, MaxGpuCount = 0 });
        runner.LoadProject(project);

        var batch = runner.InferBatch([VzSyntheticDemo.CreateOkImage(), VzSyntheticDemo.CreateNgImage()]);
        Assert.Equal(2, batch.Count);
        Assert.Equal("OK", batch[0].Judgment.Verdict);
        Assert.Equal("NG", batch[1].Judgment.Verdict);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = await runner.InferAsync(VzSyntheticDemo.CreateOkImage(), cts.Token);
        Assert.False(cancelled.Ok);
        Assert.Contains("取消", cancelled.ErrorMessage);
    }

    [Fact]
    public void Dispose_IsIdempotent_AndInferAfterDisposeFailsClearly()
    {
        var runner = new VzInferenceRunner();
        runner.Dispose();
        runner.Dispose();
        var result = runner.Infer(VzSyntheticDemo.CreateOkImage());
        Assert.False(result.Ok);
        Assert.Contains("已釋放", result.ErrorMessage);
    }

    [Fact]
    public void SampleArgs_ParseProbeSyntheticAndJson()
    {
        var probe = SdkSampleArgs.Parse(["--probe"]);
        Assert.True(probe.Probe);
        Assert.Null(probe.Error);

        var run = SdkSampleArgs.Parse(["--synthetic", "--device", "cpu", "--max-gpu", "0", "--json"]);
        Assert.True(run.Synthetic);
        Assert.Equal("cpu", run.Device);
        Assert.Equal(0, run.MaxGpu);
        Assert.True(run.Json);
        Assert.Null(run.Error);

        var bad = SdkSampleArgs.Parse(["--device", "tpu"]);
        Assert.Contains("auto", bad.Error);
    }

    [Fact]
    public void UntrainedDeepLearningNode_IsSkippedWithoutFakeBoxes()
    {
        using var tmp = new TempWorkspace();
        var parent = Path.Combine(tmp.Root, "未訓練");
        Directory.CreateDirectory(parent);
        var created = new ProjectService().Create(parent, "未訓練專案");
        var editor = new FlowEditorState(created.Flow);
        var input = FlowGraph.FindInputNode(editor.Document)!;
        var added = editor.AddNode("segment", input.Id);
        Assert.True(added.Success, added.Message);
        new FlowService().Save(created.RootPath, editor.Document);

        using var runner = new VzInferenceRunner(new VzInferenceOptions { DeviceMode = VzDeviceMode.Cpu, MaxGpuCount = 0 });
        runner.LoadProject(created.RootPath);
        var result = runner.Infer(VzSyntheticDemo.CreateOkImage());
        Assert.True(result.Ok, result.ErrorMessage);
        var seg = result.Nodes.First(n => n.ToolType == "segment");
        Assert.Equal(VzNodeStatus.Skipped, seg.Status);
        Assert.Empty(seg.Regions);
        Assert.Contains("尚未訓練", seg.ErrorOrNote);
    }
}
