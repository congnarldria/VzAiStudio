using System.Text.Json;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Training;
using Xunit.Abstractions;

namespace VzAiStudio.Tests;

/// <summary>RF-DETR-Seg 原生自我測試：遮罩解碼、座標還原、灰階、快取與 CPU／CUDA 前向。</summary>
public sealed class RfDetrSegNativeTests
{
    private readonly ITestOutputHelper _output;

    public RfDetrSegNativeTests(ITestOutputHelper output)
    {
        _output = output;
    }

    internal static string ResolveModelsDir()
    {
        var resolved = RfDetrSegArchitectureHelper.ResolveModelsDirectory();
        if (RfDetrSegArchitectureHelper.HasOfficialInferWeights(resolved))
            return resolved;
        var real = Path.Combine(StudioTestIsolation.RealModelsRoot, "detr");
        if (File.Exists(Path.Combine(real, "RfDetrSegNano.infer.torchscript.pt")))
            return real;
        var fallback = @"C:\cursor\stores\bot\vzaistudio-weights\detr";
        if (File.Exists(Path.Combine(fallback, "RfDetrSegNano.infer.torchscript.pt")))
            return fallback;
        return resolved;
    }

    [Fact]
    public void NativeSelfTest_Cpu_MaskDecodeGrayAndForward()
    {
        var bridge = new NativeSegmentationBridge();
        var ready = bridge.EnsureReadyForCompute();
        if (!ready.Success)
        {
            _output.WriteLine("略過 RF-DETR-Seg 原生自我測試：" + ready.Message);
            return;
        }

        var models = ResolveModelsDir();
        var work = Path.Combine(Path.GetTempPath(), "vz-rfseg-self-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var result = bridge.RunRfDetrSegSelfTest(work, models, "cpu");
            _output.WriteLine(result.Json);
            Assert.True(result.Success, result.Message);
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(result.Json) ? "{}" : result.Json);
            var root = doc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.True(root.GetProperty("boxRestore").GetBoolean());
            Assert.True(root.GetProperty("maskDecode").GetBoolean());
            Assert.True(root.GetProperty("grayToRgb").GetBoolean());
            Assert.True(root.GetProperty("logitChannelScan").GetBoolean());
            Assert.True(root.GetProperty("infer3").GetProperty("ok").GetBoolean());
            Assert.True(root.GetProperty("infer1").GetProperty("ok").GetBoolean());
            Assert.True(root.GetProperty("infer3Cached").GetProperty("cacheHit").GetBoolean());
            Assert.True(root.GetProperty("infer3Cached").GetProperty("loadMs").GetDouble() < 5.0);
            Assert.True(root.GetProperty("infer3").GetProperty("warmupMs").GetDouble() >= 0);
            Assert.Contains("maskRle", result.Json);
            if (!RfDetrSegArchitectureHelper.HasOfficialInferWeights(models) &&
                !File.Exists(Path.Combine(models, "RfDetrSegNano.infer.torchscript.pt")))
            {
                Assert.True(root.GetProperty("official").GetProperty("skipped").GetBoolean());
                Assert.Contains("略過", root.GetProperty("official").GetProperty("reason").GetString());
                _output.WriteLine("略過官方權重前向：找不到 RfDetrSegNano.infer.torchscript.pt。目錄：" + models);
            }
            else
            {
                Assert.True(root.GetProperty("official").GetProperty("ok").GetBoolean());
            }
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { /* 暫存清理失敗不影響測試結論 */ }
        }
    }

    [Fact]
    public void NativeSelfTest_Cuda_WhenGpuAvailable()
    {
        var bridge = new NativeSegmentationBridge();
        var probe = bridge.Probe();
        if (!probe.HasLibTorch || !probe.CudaAvailable)
        {
            _output.WriteLine("略過 CUDA 前向：本機沒有可用 CUDA。");
            return;
        }

        var models = ResolveModelsDir();
        var work = Path.Combine(Path.GetTempPath(), "vz-rfseg-cuda-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var result = bridge.RunRfDetrSegSelfTest(work, models, "cuda");
            _output.WriteLine(result.Json);
            Assert.True(result.Success, result.Message);
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(result.Json) ? "{}" : result.Json);
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("cuda").GetProperty("ok").GetBoolean());
            Assert.StartsWith("cuda", doc.RootElement.GetProperty("cuda").GetProperty("outputDevice").GetString());
            if (File.Exists(Path.Combine(models, "RfDetrSegNano.infer.torchscript.pt")))
            {
                Assert.True(doc.RootElement.GetProperty("officialCuda").GetProperty("ok").GetBoolean());
                Assert.StartsWith("cuda", doc.RootElement.GetProperty("officialCuda").GetProperty("outputDevice").GetString());
            }
            else
            {
                Assert.True(doc.RootElement.GetProperty("official").GetProperty("skipped").GetBoolean());
                _output.WriteLine("略過官方權重 CUDA 前向：找不到 RfDetrSegNano.infer.torchscript.pt。目錄：" + models);
            }
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { /* 暫存清理失敗不影響測試結論 */ }
        }
    }
}
