using System.IO.Compression;
using VzAiStudio.Core.Decision;
using VzAiStudio.Core.Deployment;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>.vzmodel 匯出／載入、參數回存、唯讀保護、兩段管線與 CPU 回退。</summary>
public sealed class VzModelRuntimeTests
{
    [Fact]
    public void ExportLoad_MemoryInfer_UpdateAndSaveRuntimeConfig_DoesNotDamageWeights()
    {
        using var tmp = new TempWorkspace();
        var path = Path.Combine(tmp.Root, "產線模型.vzmodel");
        var weights = CreateWeights();
        VzModelPackager.Export(CreateTwoStageRequest(weights), path);

        Assert.True(File.Exists(path));
        using (var zip = ZipFile.OpenRead(path))
        {
            Assert.NotNull(zip.GetEntry("manifest.json"));
            Assert.NotNull(zip.GetEntry("runtime_config.json"));
            Assert.NotNull(zip.GetEntry("weights/upstream.pt"));
            Assert.NotNull(zip.GetEntry("weights/downstream.pt"));
        }

        var backend = new DeterministicStageBackend();
        using var runtime = VzModelRuntime.Load(path, VzDeviceMode.Auto, backend);
        Assert.False(string.IsNullOrWhiteSpace(runtime.DeviceStatusMessage));
        if (runtime.ResolvedDevice == VzDeviceMode.Cuda)
        {
            Assert.Contains("CUDA", runtime.DeviceStatusMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(runtime.RuntimeConfig.EnableFp16, runtime.UsedFp16);
        }
        else
        {
            Assert.Equal(VzDeviceMode.Cpu, runtime.ResolvedDevice);
            Assert.Contains("CPU", runtime.DeviceStatusMessage);
            Assert.False(runtime.UsedFp16);
        }

        var image = CreateCameraBuffer();
        var first = runtime.Infer(image);
        Assert.True(first.Success, first.ErrorMessage);
        Assert.NotEmpty(first.Defects);
        Assert.All(first.Defects, d =>
        {
            Assert.True(d.Area > 0);
            Assert.True(d.Score > 0);
            Assert.InRange(d.CenterX, 0, image.Width);
            Assert.InRange(d.CenterY, 0, image.Height);
        });
        Assert.Contains(first.StageTimings, t => t.StageId == "upstream");
        Assert.Contains(first.StageTimings, t => t.StageId == "crop");
        Assert.Contains(first.StageTimings, t => t.StageId == "downstream");
        Assert.True(first.TotalElapsedMs >= 0);

        runtime.UpdateRuntimeConfig(cfg =>
        {
            cfg.EnableRotationDeskew = true;
            cfg.CropPadding = 1;
            cfg.RegionFilter = FilterRule.Area.GreaterThan(1);
            cfg.ComprehensiveDecision = FilterRule.And(
                FilterRule.RegionCount.GreaterOrEqual(1),
                FilterRule.ClassName.Eq("刮痕"));
        });
        Assert.True(runtime.RuntimeConfig.EnableRotationDeskew);

        byte[] beforeWeights = ReadZipEntry(path, "weights/upstream.pt");
        string beforeManifest = ReadZipText(path, "manifest.json");
        runtime.SaveRuntimeConfig();
        byte[] afterWeights = ReadZipEntry(path, "weights/upstream.pt");
        string afterManifest = ReadZipText(path, "manifest.json");
        Assert.Equal(beforeWeights, afterWeights);
        Assert.Equal(beforeManifest, afterManifest);

        var reloaded = VzModelPackager.ReadRuntimeConfig(path);
        Assert.True(reloaded.EnableRotationDeskew);
        Assert.Equal(1, reloaded.CropPadding);
        Assert.NotNull(reloaded.RegionFilter);
        Assert.NotNull(reloaded.ComprehensiveDecision);

        var second = runtime.Infer(image);
        Assert.True(second.Success, second.ErrorMessage);
        Assert.Equal("NG", second.Verdict);
        Assert.NotEmpty(second.HitRuleIds);
    }

    [Fact]
    public void UpdateReadOnlyStructureParameters_ThrowsTraditionalChineseException()
    {
        using var tmp = new TempWorkspace();
        var path = Path.Combine(tmp.Root, "readonly.vzmodel");
        VzModelPackager.Export(CreateTwoStageRequest(CreateWeights()), path);
        using var runtime = VzModelRuntime.Load(path, VzDeviceMode.Cpu, new DeterministicStageBackend());

        var backbone = Assert.Throws<VzModelReadOnlyParameterException>(() =>
            runtime.UpdateRuntimeConfig(cfg => cfg.Backbone = "OtherBackbone"));
        Assert.Contains("骨幹", backbone.Message);
        Assert.Contains("唯讀", backbone.Message);

        var channels = Assert.Throws<VzModelReadOnlyParameterException>(() =>
            runtime.UpdateRuntimeConfig(cfg => cfg.InputChannels = 1));
        Assert.Contains("通道", channels.Message);

        var classCount = Assert.Throws<VzModelReadOnlyParameterException>(() =>
            runtime.UpdateRuntimeConfig(cfg => cfg.ClassCount = 99));
        Assert.Contains("類別", classCount.Message);

        var norm = Assert.Throws<VzModelReadOnlyParameterException>(() =>
            runtime.UpdateRuntimeConfig(cfg => cfg.Normalization = new VzNormalizationConstants { Mean = [0, 0, 0] }));
        Assert.Contains("正規化", norm.Message);

        var manifest = Assert.Throws<VzModelReadOnlyParameterException>(() =>
            runtime.UpdateManifest(m => m.Backbone = "Hack"));
        Assert.Contains("唯讀", manifest.Message);
    }

    [Fact]
    public void AutoDevice_WithoutGpuOrNvCuda_FallsBackToCpuFp32_WithTraditionalChineseStatus()
    {
        using var tmp = new TempWorkspace();
        var path = Path.Combine(tmp.Root, "cpu-fallback.vzmodel");
        VzModelPackager.Export(CreateTwoStageRequest(CreateWeights()), path);

        var resolution = VzDeviceResolver.Resolve(VzDeviceMode.Auto, requestedFp16: true);
        if (!resolution.UseCuda)
        {
            Assert.Equal(VzDeviceMode.Cpu, resolution.Resolved);
            Assert.False(resolution.UseFp16);
            Assert.Contains("CPU FP32", resolution.Message);
            Assert.Contains("自動回退", resolution.Message);
        }

        using var runtime = VzModelRuntime.Load(path, VzDeviceMode.Auto, new DeterministicStageBackend());
        if (runtime.ResolvedDevice == VzDeviceMode.Cpu)
        {
            Assert.False(runtime.UsedFp16);
            Assert.Contains("CPU", runtime.DeviceStatusMessage);
            Assert.False(string.IsNullOrWhiteSpace(runtime.DeviceStatusMessage));
        }

        var result = runtime.Infer(CreateCameraBuffer());
        Assert.True(result.Success, result.ErrorMessage);
        if (result.ResolvedDevice == "CPU")
        {
            Assert.False(result.UsedFp16);
            Assert.Contains("CPU", result.DeviceStatusMessage);
        }
    }

    [Fact]
    public void TwoStagePipeline_AxisAlignedCrop_MapsDefectBackToOriginalCoordinates()
    {
        using var tmp = new TempWorkspace();
        var path = Path.Combine(tmp.Root, "twostage.vzmodel");
        var request = CreateTwoStageRequest(CreateWeights());
        request.RuntimeConfig.EnableRotationDeskew = false;
        request.RuntimeConfig.CropPadding = 0;
        request.RuntimeConfig.RegionFilter = FilterRule.ClassName.Eq("刮痕");
        request.RuntimeConfig.ComprehensiveDecision = FilterRule.RegionCount.GreaterOrEqual(1);
        VzModelPackager.Export(request, path);

        using var runtime = VzModelRuntime.Load(path, VzDeviceMode.Cpu, new DeterministicStageBackend());
        var result = runtime.Infer(CreateCameraBuffer());
        Assert.True(result.Success, result.ErrorMessage);
        var defect = Assert.Single(result.Defects);
        Assert.Equal("刮痕", defect.ClassName);
        Assert.Equal(2, defect.ClassId);

        // 上游工件位於 (20,16)-(43,31)，預設不旋轉裁切後，下游在小圖中央畫 4×4。
        // 小圖寬 24、高 16，中央約 (12,8)，反算回原圖約 (32,24)。
        Assert.InRange(defect.CenterX, 28, 36);
        Assert.InRange(defect.CenterY, 20, 28);
        Assert.Equal("NG", result.Verdict);
        Assert.True(result.StageTimings.Count >= 3);
    }

    [Fact]
    public void InputResolutionMismatch_AddsTraditionalChineseWarning()
    {
        using var tmp = new TempWorkspace();
        var path = Path.Combine(tmp.Root, "warn.vzmodel");
        var request = CreateTwoStageRequest(CreateWeights());
        request.Manifest.TrainInputWidth = 256;
        request.Manifest.TrainInputHeight = 256;
        request.RuntimeConfig.InputWidth = 128;
        request.RuntimeConfig.InputHeight = 128;
        VzModelPackager.Export(request, path);

        using var runtime = VzModelRuntime.Load(path, VzDeviceMode.Cpu, new DeterministicStageBackend());
        var result = runtime.Infer(CreateCameraBuffer());
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.Warnings, w => w.Contains("與訓練尺寸", StringComparison.Ordinal));
    }

    private static VzModelExportRequest CreateTwoStageRequest(Dictionary<string, byte[]> weights) => new()
    {
        Manifest = new VzModelManifest
        {
            Backbone = "StandardUNet",
            InputChannels = 3,
            ClassCount = 3,
            TrainInputWidth = 64,
            TrainInputHeight = 64,
            Classes =
            [
                new VzModelClassSpec { Id = 0, Name = "背景" },
                new VzModelClassSpec { Id = 1, Name = "工件" },
                new VzModelClassSpec { Id = 2, Name = "刮痕" }
            ],
            Stages =
            [
                new VzPipelineStageSpec
                {
                    Id = "upstream",
                    Kind = VzPipelineStageKind.Segmentation,
                    Name = "上游分割",
                    WeightsFile = "upstream.pt"
                },
                new VzPipelineStageSpec
                {
                    Id = "crop",
                    Kind = VzPipelineStageKind.CropView,
                    Name = "裁切檢視",
                    CropClassName = "工件",
                    CropClassId = 1,
                    SourceStageId = "upstream"
                },
                new VzPipelineStageSpec
                {
                    Id = "downstream",
                    Kind = VzPipelineStageKind.Segmentation,
                    Name = "下游分割",
                    WeightsFile = "downstream.pt"
                }
            ]
        },
        RuntimeConfig = new VzModelRuntimeConfig
        {
            DeviceMode = VzDeviceMode.Auto,
            InputWidth = 64,
            InputHeight = 64,
            EnableRotationDeskew = false
        },
        Weights = weights
    };

    private static Dictionary<string, byte[]> CreateWeights() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["upstream.pt"] = "UPSTREAM-WEIGHTS-v1"u8.ToArray(),
        ["downstream.pt"] = "DOWNSTREAM-WEIGHTS-v1"u8.ToArray()
    };

    private static VzImageBuffer CreateCameraBuffer()
    {
        var rgb = new byte[64 * 64 * 3];
        for (int i = 0; i < rgb.Length; i += 3)
        {
            rgb[i] = 40;
            rgb[i + 1] = 42;
            rgb[i + 2] = 44;
        }

        return VzImageBuffer.FromRgb(64, 64, rgb);
    }

    private static byte[] ReadZipEntry(string path, string name)
    {
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry(name) ?? throw new InvalidOperationException("缺少 " + name);
        using var stream = entry.Open();
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    [Fact]
    public void Infer_NonMultipleOf4Width_With4BytePaddingStride_AutoStripsPaddingAndSucceeds()
    {
        using var tmp = new TempWorkspace();
        var path = Path.Combine(tmp.Root, "stride_check.vzmodel");
        VzModelPackager.Export(CreateTwoStageRequest(CreateWeights()), path);

        using var runtime = VzModelRuntime.Load(path, VzDeviceMode.Cpu, new DeterministicStageBackend());

        // 1. 13×9 灰階 1ch，每列 4-byte 對齊 stride = 16（尾端 3 bytes 塞入 0xDD）
        const int w = 13, h = 9, grayStride = 16;
        var grayTight = new byte[w * h];
        var grayPadded = new byte[grayStride * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                byte v = (byte)((y * 19 + x * 7 + 13) & 0xFF);
                grayTight[y * w + x] = v;
                grayPadded[y * grayStride + x] = v;
            }
            for (int x = w; x < grayStride; x++)
                grayPadded[y * grayStride + x] = 0xDD;
        }

        // 未傳 stride（stride=0），自動偵測 4-byte stride 並去 padding
        var autoGray = VzImageBuffer.FromGray(w, h, grayPadded);
        Assert.True(autoGray.HadRowPaddingStripped);
        Assert.Equal(w, autoGray.Stride);
        Assert.Equal(grayStride, autoGray.SourceStride);
        Assert.Equal(grayTight, autoGray.Pixels);
        Assert.True(runtime.Infer(autoGray).Success);

        // 顯式傳入 stride=16
        var explicitGray = VzImageBuffer.FromGray(w, h, grayPadded, stride: grayStride);
        Assert.Equal(grayTight, explicitGray.Pixels);
        Assert.True(runtime.Infer(explicitGray).Success);

        // 2. 13×9 彩色 3ch，每列 4-byte 對齊 stride = 40（尾端 1 byte 塞入 0xCC）
        const int rgbStride = 40;
        var rgbTight = new byte[w * h * 3];
        var rgbPadded = new byte[rgbStride * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                byte r = (byte)((x * 15 + 1) & 0xFF);
                byte g = (byte)((y * 23 + 2) & 0xFF);
                byte b = (byte)(((x + y) * 9 + 3) & 0xFF);
                int ti = (y * w + x) * 3;
                int pi = y * rgbStride + x * 3;
                rgbTight[ti] = r; rgbTight[ti + 1] = g; rgbTight[ti + 2] = b;
                rgbPadded[pi] = r; rgbPadded[pi + 1] = g; rgbPadded[pi + 2] = b;
            }
            rgbPadded[y * rgbStride + w * 3] = 0xCC;
        }

        var autoRgb = VzImageBuffer.FromRgb(w, h, rgbPadded);
        Assert.True(autoRgb.HadRowPaddingStripped);
        Assert.Equal(w * 3, autoRgb.Stride);
        Assert.Equal(rgbStride, autoRgb.SourceStride);
        Assert.Equal(rgbTight, autoRgb.Pixels);
        Assert.True(runtime.Infer(autoRgb).Success);

        // 3. 既不符合緊密長度也不符合 4-byte 對齊長度時，回傳清楚繁中錯誤訊息
        var ex = Assert.Throws<VzModelException>(() => VzImageBuffer.FromRgb(w, h, new byte[w * h * 3 + 5]));
        Assert.Contains("不符", ex.Message);
    }

    [Fact]
    public void TraditionalChinesePathAndClassNames_Utf8RoundTrip_Succeeds()
    {
        using var tmp = new TempWorkspace();
        var zhDir = Path.Combine(tmp.Root, "螺絲產線測試");
        Directory.CreateDirectory(zhDir);
        var zhPath = Path.Combine(zhDir, "產線模型_螺絲牙傷.vzmodel");

        var request = CreateTwoStageRequest(CreateWeights());
        request.Manifest.Classes =
        [
            new VzModelClassSpec { Id = 0, Name = "背景" },
            new VzModelClassSpec { Id = 1, Name = "工件" },
            new VzModelClassSpec { Id = 2, Name = "螺絲牙傷" }
        ];
        request.RuntimeConfig.RegionFilter = FilterRule.ClassName.Eq("螺絲牙傷");
        request.RuntimeConfig.ComprehensiveDecision = FilterRule.RegionCount.GreaterOrEqual(1);

        VzModelPackager.Export(request, zhPath);
        Assert.True(File.Exists(zhPath));

        using var runtime = VzModelRuntime.Load(zhPath, VzDeviceMode.Cpu, new DeterministicStageBackend());
        var result = runtime.Infer(CreateCameraBuffer());
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.Defects, d => d.ClassName == "螺絲牙傷");
    }

    private static string ReadZipText(string path, string name)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Read, System.Text.Encoding.UTF8);
        var entry = zip.GetEntry(name) ?? throw new InvalidOperationException("缺少 " + name);
        using var reader = new StreamReader(entry.Open(), System.Text.Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
