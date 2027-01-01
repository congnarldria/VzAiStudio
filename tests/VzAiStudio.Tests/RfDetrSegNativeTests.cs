using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
    public void OfficialWeights_CocoSample_Cpu_HasNonEmptyInstances()
    {
        var bridge = new NativeSegmentationBridge();
        var ready = bridge.EnsureReadyForCompute();
        if (!ready.Success)
        {
            _output.WriteLine("略過官方權重 COCO 推論：" + ready.Message);
            return;
        }

        var models = ResolveModelsDir();
        var weights = Path.Combine(models, "RfDetrSegNano.infer.torchscript.pt");
        if (!File.Exists(weights))
        {
            _output.WriteLine("略過官方權重 COCO 推論：找不到 " + weights);
            return;
        }

        var sample = Environment.GetEnvironmentVariable("VZ_RFDETR_SEG_SAMPLE_IMAGE");
        if (string.IsNullOrWhiteSpace(sample))
            sample = Path.Combine(models, "coco-sample.jpg");
        if (!File.Exists(sample))
        {
            _output.WriteLine("略過官方權重 COCO 推論：找不到範例圖 " + sample);
            return;
        }

        var (rgb, width, height) = LoadRgb(sample);
        var scores = new float[2 * width * height];
        var json = $$"""
            {"weights":"{{weights.Replace("\\", "\\\\")}}","architecture":"RfDetrSegNano","channelMode":"Color","numClasses":2,"inputWidth":312,"inputHeight":312,"deviceMode":"cpu","pixelThreshold":0.25}
            """;
        var preload = bridge.PreloadRfDetrSeg(json);
        _output.WriteLine(preload.Json);
        Assert.True(preload.Success, preload.Message);
        var first = bridge.Infer(json, rgb, width, height, 3, scores);
        _output.WriteLine(first.Json);
        Assert.True(first.Success, first.Message);
        using (var preloadDoc = JsonDocument.Parse(first.Json))
        {
            Assert.True(preloadDoc.RootElement.GetProperty("cacheHit").GetBoolean());
            Assert.True(preloadDoc.RootElement.GetProperty("totalMs").GetDouble() < 1000, "預載後第一張正式推論超過 1 秒。");
        }
        var second = bridge.Infer(json, rgb, width, height, 3, scores);
        _output.WriteLine(second.Json);
        Assert.True(second.Success, second.Message);

        using var firstDoc = JsonDocument.Parse(first.Json);
        var firstRoot = firstDoc.RootElement;
        using var doc = JsonDocument.Parse(second.Json);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("pretrainedAll", root.GetProperty("classDecodeMode").GetString());
        Assert.True(root.GetProperty("cacheHit").GetBoolean());
        var instances = root.GetProperty("instances")[0];
        int nonempty = 0;
        foreach (var inst in instances.EnumerateArray())
        {
            if (inst.GetProperty("maskArea").GetInt32() > 0)
                nonempty++;
        }
        Assert.True(nonempty > 0, "官方 RF-DETR-Seg 在 COCO 範例圖上沒有非空實例。");
        _output.WriteLine($"COCO 首次 loadMs={firstRoot.GetProperty("loadMs").GetDouble()} warmupMs={firstRoot.GetProperty("warmupMs").GetDouble()} modelForwardMs={firstRoot.GetProperty("modelForwardMs").GetDouble()} decodeMs={firstRoot.GetProperty("decodeMs").GetDouble()} totalMs={firstRoot.GetProperty("totalMs").GetDouble()}");
        _output.WriteLine($"COCO 快取命中 非空實例數={nonempty} loadMs={root.GetProperty("loadMs").GetDouble()} warmupMs={root.GetProperty("warmupMs").GetDouble()} modelForwardMs={root.GetProperty("modelForwardMs").GetDouble()} decodeMs={root.GetProperty("decodeMs").GetDouble()} totalMs={root.GetProperty("totalMs").GetDouble()}");
    }

    private static (byte[] Rgb, int Width, int Height) LoadRgb(string path)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.UriSource = new Uri(path);
        bmp.EndInit();
        bmp.Freeze();
        var converted = new FormatConvertedBitmap(bmp, PixelFormats.Rgb24, null, 0);
        int width = converted.PixelWidth;
        int height = converted.PixelHeight;
        var rgb = new byte[width * height * 3];
        converted.CopyPixels(rgb, width * 3, 0);
        return (rgb, width, height);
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
