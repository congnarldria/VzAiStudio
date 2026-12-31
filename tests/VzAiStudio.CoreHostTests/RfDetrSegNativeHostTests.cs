using System.Text.Json;
using VzAiStudio.Core.Training;
using VzAiStudio.Runtime;

namespace VzAiStudio.CoreHostTests;

/// <summary>CoreHost 宿主上的 RF-DETR-Seg 原生自我測試。</summary>
public sealed class RfDetrSegNativeHostTests
{
    [Fact]
    public void NativeSelfTest_Cpu_WhenLibTorchReady()
    {
        var bridge = new NativeSegmentationBridge();
        var ready = bridge.EnsureReadyForCompute();
        if (!ready.Success)
            return;

        var models = RfDetrSegArchitectureHelper.ResolveModelsDirectory();
        var real = Path.Combine(StudioAppPaths.DefaultUserHome(), "models", "detr");
        if (!File.Exists(Path.Combine(models, "RfDetrSegNano.infer.torchscript.pt")) &&
            File.Exists(Path.Combine(real, "RfDetrSegNano.infer.torchscript.pt")))
            models = real;

        var work = Path.Combine(Path.GetTempPath(), "vz-rfseg-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var result = bridge.RunRfDetrSegSelfTest(work, models, "cpu");
            Assert.True(result.Success, result.Message);
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(result.Json) ? "{}" : result.Json);
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("maskDecode").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("grayToRgb").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("logitChannelScan").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("infer3Cached").GetProperty("cacheHit").GetBoolean());
            if (!File.Exists(Path.Combine(models, "RfDetrSegNano.infer.torchscript.pt")))
            {
                Assert.True(doc.RootElement.GetProperty("official").GetProperty("skipped").GetBoolean());
                Assert.Contains("略過", doc.RootElement.GetProperty("note").GetString());
            }
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { /* 暫存清理失敗不影響測試結論 */ }
        }
    }
}
