using System.Text.Json;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Training;
using Xunit.Abstractions;

namespace VzAiStudio.Tests;

/// <summary>RF-DETR-Seg 原生自我測試：遮罩解碼、座標還原、灰階與 CPU／CUDA 前向。</summary>
public sealed class RfDetrSegNativeTests
{
    private readonly ITestOutputHelper _output;

    public RfDetrSegNativeTests(ITestOutputHelper output)
    {
        _output = output;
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

        var work = Path.Combine(Path.GetTempPath(), "vz-rfseg-self-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var result = bridge.RunRfDetrSegSelfTest(work, DetrWeightCatalog.DefaultDirectory(), "cpu");
            _output.WriteLine(result.Json);
            Assert.True(result.Success, result.Message);
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(result.Json) ? "{}" : result.Json);
            var root = doc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.True(root.GetProperty("boxRestore").GetBoolean());
            Assert.True(root.GetProperty("maskDecode").GetBoolean());
            Assert.True(root.GetProperty("grayToRgb").GetBoolean());
            Assert.True(root.GetProperty("infer3").GetProperty("ok").GetBoolean());
            Assert.True(root.GetProperty("infer1").GetProperty("ok").GetBoolean());
            Assert.Contains("maskRle", result.Json);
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

        var work = Path.Combine(Path.GetTempPath(), "vz-rfseg-cuda-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var result = bridge.RunRfDetrSegSelfTest(work, DetrWeightCatalog.DefaultDirectory(), "cuda");
            _output.WriteLine(result.Json);
            Assert.True(result.Success, result.Message);
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(result.Json) ? "{}" : result.Json);
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("cuda").GetProperty("ok").GetBoolean());
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { /* 暫存清理失敗不影響測試結論 */ }
        }
    }
}
