using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Tests;

/// <summary>RT-DETR／D-FINE 權重目錄、架構辨識與缺檔停用。</summary>
public sealed class DetrDetectionTests
{
    [Fact]
    public void 架構列舉包含官方最小_DETR_模型()
    {
        Assert.True(DetectionArchitectureHelper.IsDetrFamily(DetectionArchitecture.RtDetrR18));
        Assert.True(DetectionArchitectureHelper.IsDetrFamily(DetectionArchitecture.DFineN));
        Assert.False(DetectionArchitectureHelper.IsDetrFamily(DetectionArchitecture.Simple));
        Assert.True(DetectionArchitectureHelper.IsDetrFamily("RtDetrR18"));
        Assert.True(DetectionArchitectureHelper.IsDetrFamily("DFineN"));
        Assert.Equal("RtDetrR18", DetectionArchitecture.RtDetrR18.ToString());
        Assert.Equal("DFineN", DetectionArchitecture.DFineN.ToString());
    }

    [Fact]
    public void 官方權重目錄記錄_Apache_來源與雜湊()
    {
        Assert.Equal("Apache-2.0", DetrWeightCatalog.RtDetrR18.License);
        Assert.Equal("Apache-2.0", DetrWeightCatalog.DFineN.License);
        Assert.Contains("lyuwenyu/storage", DetrWeightCatalog.RtDetrR18.Url);
        Assert.Contains("Peterande/storage", DetrWeightCatalog.DFineN.Url);
        Assert.Equal(64, DetrWeightCatalog.RtDetrR18.Sha256.Length);
        Assert.Equal(64, DetrWeightCatalog.DFineN.Sha256.Length);
        Assert.DoesNotContain("ultralytics", DetrWeightCatalog.RtDetrR18.Url, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ultralytics", DetrWeightCatalog.DFineN.Repo, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void 缺權重時探測失敗並說明放置位置()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vz-detr-missing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var status = DetrWeightCatalog.Probe(DetectionArchitecture.DFineN, 1, 3, dir);
            Assert.False(status.Ready);
            Assert.Contains("已停用", status.Message);
            Assert.Contains("convert_detr_torchscript.py", status.Message);
            Assert.Contains("--family dfine --variant n", status.Message);
            Assert.DoesNotContain("--num-classes", status.Message);
            Assert.Contains(DetrWeightCatalog.DFineN.Url, status.Message);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void 雜湊不符時拒絕官方權重()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vz-detr-hash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, DetrWeightCatalog.DFineN.FileName), [1, 2, 3, 4]);
            var status = DetrWeightCatalog.Probe(DetectionArchitecture.DFineN, 1, 3, dir);
            Assert.False(status.Ready);
            Assert.Contains("SHA256 不符", status.Message);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void 非_DETR_架構不要求官方權重()
    {
        var status = DetrWeightCatalog.Probe(DetectionArchitecture.Simple, 1, 3);
        Assert.True(status.Ready);
    }

    [Fact]
    public void 轉換腳本存在且拒絕_Ultralytics()
    {
        var script = FindRepoFile("tools", "convert_detr_torchscript.py");
        Assert.True(File.Exists(script), "找不到 tools/convert_detr_torchscript.py");
        var text = File.ReadAllText(script);
        Assert.Contains("Ultralytics", text);
        Assert.Contains(DetrWeightCatalog.RtDetrR18.Sha256, text);
        Assert.Contains(DetrWeightCatalog.DFineN.Sha256, text);
        Assert.Contains("train.torchscript.pt", text);
        Assert.Contains("enc_aux_outputs", text);
        Assert.Contains("disable_inplace_activations", text);
        Assert.Contains("freeze_dfine_project", text);
        Assert.Contains("freeze_batch_norm", text);
        Assert.Contains("enable_dfine_dynamic_batch", text);
        Assert.DoesNotContain("--num-classes", text);
        Assert.DoesNotContain("--channels", text);
        Assert.DoesNotContain("ultralytics.com", text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("DFineN.train.torchscript.pt", DetrWeightCatalog.TrainTorchScriptFileName("DFineN"));
        Assert.Equal("RtDetrR18.infer.torchscript.pt", DetrWeightCatalog.InferTorchScriptFileName("RtDetrR18"));
    }

    [Fact]
    public void 文件記載轉檔指令與_BatchNorm_凍結()
    {
        var docs = File.ReadAllText(FindRepoFile("docs", "DETR_DETECTION.md"));
        Assert.Contains("python tools/convert_detr_torchscript.py --family dfine --variant n", docs);
        Assert.Contains("python tools/convert_detr_torchscript.py --family rtdetr --variant r18vd", docs);
        Assert.Contains("vz_run_detr_self_test", docs);
        Assert.Contains("R=G=B", docs);
        Assert.DoesNotContain("--num-classes", docs);
        Assert.DoesNotContain("--channels", docs);
    }

    [Fact]
    public void 驗收腳本可指定_DETR_工作目錄且預設不變()
    {
        var cuda = File.ReadAllText(FindRepoFile("scripts", "verify_cuda_2080ti.ps1"));
        var nightly = File.ReadAllText(FindRepoFile("scripts", "verify_nightly2_2080ti.ps1"));
        Assert.Contains("[string]$DetrWorkDir = \"\"", cuda);
        Assert.Contains("D:\\VzAiStudio_runs\\detr-cuda", cuda);
        Assert.Contains("vz-2080ti-detr", cuda);
        Assert.Contains("[string]$DetrWorkDir = \"\"", nightly);
        Assert.Contains("-DetrWorkDir", nightly);
        Assert.Contains("ErrorActionPreference = \"Continue\"", nightly);
        Assert.Contains("Convert-NativeOutput", nightly);
        Assert.Contains("summary.txt", nightly);
        var diag = File.ReadAllText(FindRepoFile("scripts", "diag_gpufix_2080ti.ps1"));
        Assert.Contains("VZ_GPUFIX_DIAG", diag);
        Assert.Contains("onlyArchitecture", diag);
        Assert.Contains("DFineN", diag);
    }

    [Fact]
    public void 載入後掃描_TorchScript_圖不得留下寫死的_device_常數()
    {
        var bridge = new NativeSegmentationBridge();
        var probe = bridge.Probe();
        if (!probe.HasLibTorch)
            return;

        var models = Environment.GetEnvironmentVariable("VZ_DETR_MODELS_DIR");
        if (string.IsNullOrWhiteSpace(models) ||
            !File.Exists(Path.Combine(models, "RtDetrR18.train.torchscript.pt")))
        {
            var fallback = @"C:\cursor\stores\bot\vzaistudio-weights\detr";
            if (File.Exists(Path.Combine(fallback, "RtDetrR18.train.torchscript.pt")))
                models = fallback;
            // 測試隔離會把 VZ_DETR_MODELS_DIR 指到暫存空目錄；真實權重只讀取，不寫入。
            var real = Path.Combine(StudioTestIsolation.RealModelsRoot, "detr");
            if (File.Exists(Path.Combine(real, "RtDetrR18.train.torchscript.pt")))
                models = real;
        }

        var result = bridge.RunJitDeviceGraphSelfTest(models);
        Assert.True(result.Success, result.Message);
        Assert.Contains("\"ok\":true", result.Json);
        Assert.Contains("\"tinyAfter\":0", result.Json);
        if (!string.IsNullOrWhiteSpace(models) &&
            File.Exists(Path.Combine(models, "RtDetrR18.train.torchscript.pt")))
        {
            Assert.Contains("\"loadedModels\":", result.Json);
            Assert.DoesNotContain("\"loadedModels\":0", result.Json);
            Assert.DoesNotContain("\"modelsBeforeRewrite\":0", result.Json);
            // 改寫後必須真的能前向，不能只確認常數個數。
            var compactJson = result.Json.Replace(" ", "");
            var loadedMatch = System.Text.RegularExpressions.Regex.Match(compactJson, "\"loadedModels\":(\\d+)");
            Assert.True(loadedMatch.Success, result.Json);
            Assert.Contains("\"cpuForward\":" + loadedMatch.Groups[1].Value, compactJson);
            // 有 CUDA 時每個已載入的檔都要在 CUDA 前向成功；沒有 CUDA 時原生端回傳 0。
                if (probe.CudaAvailable)
                    Assert.Contains("\"cudaForward\":" + loadedMatch.Groups[1].Value, compactJson);
                else
                    Assert.Contains("\"cudaForward\":0", compactJson);
        }
    }

    [Fact]
    public void 原生_DETR_自我測試會實際跑梯度與合成資料收斂()
    {
        var models = Environment.GetEnvironmentVariable("VZ_DETR_MODELS_DIR");
        if (string.IsNullOrWhiteSpace(models) ||
            !File.Exists(Path.Combine(models, "RtDetrR18.train.torchscript.pt")) ||
            !File.Exists(Path.Combine(models, "DFineN.train.torchscript.pt")))
        {
            var fallback = @"C:\cursor\stores\bot\vzaistudio-weights\detr";
            if (File.Exists(Path.Combine(fallback, "RtDetrR18.train.torchscript.pt")) &&
                File.Exists(Path.Combine(fallback, "DFineN.train.torchscript.pt")))
                models = fallback;
        }
        if (string.IsNullOrWhiteSpace(models) ||
            !File.Exists(Path.Combine(models, "RtDetrR18.train.torchscript.pt")) ||
            !File.Exists(Path.Combine(models, "DFineN.train.torchscript.pt")))
        {
            return;
        }

        var work = Path.Combine(Path.GetTempPath(), "vz-detr-self-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var bridge = new NativeSegmentationBridge();
            var probe = bridge.Probe();
            if (!probe.HasLibTorch)
                return;
            var result = bridge.RunDetrSelfTest(work, models, "cpu", 1800);
            Assert.True(result.Success, result.Message);
            Assert.Contains("\"gradOk\":true", result.Json);
            Assert.Contains("\"runningMeanUnchanged\":true", result.Json);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static string FindRepoFile(params string[] relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(relative).ToArray());
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        return Path.GetFullPath(Path.Combine(relative));
    }
}
