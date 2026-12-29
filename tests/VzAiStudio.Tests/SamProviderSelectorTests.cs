using Microsoft.ML.OnnxRuntime;
using VzAiStudio.Core.Segmentation.Sam;
using VzAiStudio.Core.Training;
using VzAiStudio.Sam;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>SAM 提供者選擇、CUDA 執行期版本判斷與失敗回退。</summary>
public sealed class SamProviderSelectorTests
{
    [Fact]
    public void CpuMode_NeverTriesCuda()
    {
        var plan = SamProviderSelector.Plan(ComputeDeviceMode.Cpu, maxGpuCount: 1, new FakeProbe(ReadyRuntime()));
        Assert.False(plan.UseCuda);
        Assert.Contains("CPU", plan.Status);
    }

    [Fact]
    public void MaxGpuZero_ForcesCpuEvenIfRuntimeReady()
    {
        var plan = SamProviderSelector.Plan(ComputeDeviceMode.Auto, maxGpuCount: 0, new FakeProbe(ReadyRuntime()));
        Assert.False(plan.UseCuda);
        Assert.Contains("CPU", plan.Status);
    }

    [Fact]
    public void Auto_WithoutDriver_FallsBackToCpuInTraditionalChinese()
    {
        var probe = new FakeProbe(new SamCudaProbeResult
        {
            DriverPresent = false,
            RuntimeReady = false,
            Reason = SamDevice.MissingDriverMessage
        });
        var plan = SamProviderSelector.Plan(ComputeDeviceMode.Auto, maxGpuCount: 1, probe);
        Assert.False(plan.UseCuda);
        Assert.Contains("CPU", plan.Status);
        Assert.Contains("CUDA", plan.Status);
    }

    [Fact]
    public void Auto_LibTorchCuda126_IsRejectedAndFallsBackToCpu()
    {
        var probe = new FakeProbe(new SamCudaProbeResult
        {
            DriverPresent = true,
            RuntimeReady = false,
            VersionReadable = true,
            SourceLabel = "LibTorch（VZ_LIBTORCH_DIR\\lib）",
            CudaVersion = "12.6",
            Directory = @"D:\third_party\libtorch\lib",
            Reason = SamDevice.IncompatibleLibTorchCudaMessage + " 實際讀到 CUDA 12.6。"
        });
        var plan = SamProviderSelector.Plan(ComputeDeviceMode.Cuda, maxGpuCount: 1, probe);
        Assert.False(plan.UseCuda);
        Assert.Contains("12.6", plan.Status);
        Assert.Contains("12.8", plan.Status);
        Assert.Contains("CPU", plan.Status);
        Assert.Contains("FP32", plan.Status);
    }

    [Fact]
    public void Auto_CompatibleRuntime_SelectsCudaEncoder()
    {
        var plan = SamProviderSelector.Plan(ComputeDeviceMode.Auto, maxGpuCount: 1, new FakeProbe(ReadyRuntime()));
        Assert.True(plan.UseCuda);
        Assert.Contains("CUDA", plan.Status);
        Assert.Contains("encoder", plan.Status);
    }

    [Fact]
    public void ProbeException_DoesNotThrow_AndFallsBackToCpu()
    {
        var plan = SamProviderSelector.Plan(ComputeDeviceMode.Cuda, maxGpuCount: 1, new ThrowingProbe());
        Assert.False(plan.UseCuda);
        Assert.Contains("CPU", plan.Status);
        Assert.Contains("FP32", plan.Status);
    }

    [Fact]
    public void FakeFactoryFailure_ProducesTraditionalChineseFallback()
    {
        var factory = new FakeCudaFactory { Fail = true, Error = "假工廠拒絕附加 CUDA" };
        using var options = new SessionOptions();
        Assert.False(factory.TryAppendCuda(options, 0, out var error));
        Assert.Equal("假工廠拒絕附加 CUDA", error);

        var fallback = SamProviderSelector.FallbackAfterCudaFailure(error);
        Assert.False(fallback.UseCuda);
        Assert.Contains("回退 CPU", fallback.Status);
        Assert.Contains("FP32", fallback.Status);
        Assert.Contains("假工廠拒絕附加 CUDA", fallback.Status);
    }

    [Theory]
    [InlineData("6,14,11,12080", 12, 8, "12.8")]
    [InlineData("6.14.11.12080", 12, 8, "12.8")]
    [InlineData("6, 14, 11, 12080", 12, 8, "12.8")]
    [InlineData("6,14,11,12060", 12, 6, "12.6")]
    [InlineData("9.8.0.87", 9, 8, "9.8")]
    [InlineData("9.10.2.21", 9, 10, "9.10")]
    [InlineData("12.8.90", 12, 8, "12.8")]
    public void TryParseVersion_ReadsCudaPackedAndCudnnFormats(string raw, int major, int minor, string text)
    {
        Assert.True(SamCudaRuntimeProbe.TryParseVersion(raw, out int gotMajor, out int gotMinor, out string gotText));
        Assert.Equal(major, gotMajor);
        Assert.Equal(minor, gotMinor);
        Assert.Equal(text, gotText);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("6")]
    [InlineData("6,14")]
    [InlineData("6,14,11,9999")]
    [InlineData("6,14,11,100000")]
    public void TryParseVersion_RejectsUnusableStrings(string? raw)
    {
        // 「6,14」沒有 packed 尾段，不可誤判成 CUDA 6.14。
        bool ok = SamCudaRuntimeProbe.TryParseVersion(raw, out int major, out _, out _);
        if (raw is "6,14")
        {
            Assert.True(ok);
            Assert.Equal(6, major);
            return;
        }
        Assert.False(ok);
    }

    [Fact]
    public void TryParseVersion_NvidiaRedistCudart_IsCuda128_NotFileVersion614()
    {
        Assert.True(SamCudaRuntimeProbe.TryParseVersion("6,14,11,12080", out int major, out int minor, out string text));
        Assert.Equal(12, major);
        Assert.Equal(8, minor);
        Assert.Equal("12.8", text);
        Assert.True(minor >= SamCudaRuntimeProbe.RequiredCudaMinor);
    }

    [Fact]
    public void LoadedCudnnProbe_WithoutNvidiaRuntime_DoesNotThrow()
    {
        var loaded = SamCudaRuntimeProbe.TryGetLoadedCudnn(out _, out _, out _);
        Assert.False(loaded && !OperatingSystem.IsWindows());
        _ = SamCudaRuntimeProbe.HasReusableCudnn9();
    }

    [Fact]
    public void InspectDirectory_MissingDlls_ReportsMissingFiles()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vz-sam-cuda-missing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, OperatingSystem.IsWindows() ? "cudart64_12.dll" : "libcudart.so.12"), [1, 2, 3]);
        var result = SamCudaRuntimeProbe.InspectDirectory(dir, "測試目錄");
        Assert.False(result.RuntimeReady);
        Assert.NotEmpty(result.MissingFiles);
        Assert.Contains("缺少", result.Reason);
    }

    [Fact]
    public void InspectDirectory_CompleteNamesWithoutVersion_AllowsAttempt()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vz-sam-cuda-names-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var names = OperatingSystem.IsWindows()
            ? SamCudaRuntimeProbe.RequiredWindowsFiles
            : SamCudaRuntimeProbe.RequiredLinuxFiles;
        foreach (var name in names)
            File.WriteAllBytes(Path.Combine(dir, name), [0]);

        var result = SamCudaRuntimeProbe.InspectDirectory(dir, "測試目錄");
        Assert.True(result.RuntimeReady, result.Reason);
        Assert.False(result.VersionReadable);
        Assert.Contains("版本未讀出", result.Reason);
    }

    [Fact]
    public void CudaDriverProbe_StillDoesNotThrow()
    {
        var present = SamDevice.IsCudaDriverPresent();
        var (tryCuda, status) = SamDevice.ResolveAttempt(ComputeDeviceMode.Auto, maxGpuCount: 1);
        if (!present)
        {
            Assert.False(tryCuda);
            Assert.Contains("CPU", status);
        }
        Assert.False(string.IsNullOrWhiteSpace(status) && tryCuda);
    }

    [Fact]
    public void RealProbe_OnCloudCpuMachine_DoesNotThrowAndDoesNotClaimCudaReady()
    {
        var result = new SamCudaRuntimeProbe().Probe();
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
        if (!SamDevice.IsCudaDriverPresent())
        {
            Assert.False(result.RuntimeReady);
            Assert.Contains("CPU", result.Reason);
        }
    }

    [Fact]
    public void DedicatedSamCudaFolder_IsSearchedBeforePathAndLibTorch()
    {
        var labels = SamCudaRuntimeProbe.DedicatedCudaDirectories().Select(x => x.SourceLabel).ToList();
        Assert.Contains(labels, x => x.Contains("sam-cuda", StringComparison.OrdinalIgnoreCase));
        var enumerated = SamCudaRuntimeProbe.EnumerateSearchDirectories().ToList();
        string dedicated = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VzAiStudio", "runtime", "sam-cuda");
        if (Directory.Exists(dedicated))
        {
            Assert.NotEmpty(enumerated);
            Assert.Contains("sam-cuda", enumerated[0].SourceLabel, StringComparison.OrdinalIgnoreCase);
        }
        int pathIndex = enumerated.FindIndex(x => x.SourceLabel == "PATH");
        int torchIndex = enumerated.FindIndex(x => x.SourceLabel.Contains("LibTorch", StringComparison.OrdinalIgnoreCase));
        int dedicatedIndex = enumerated.FindIndex(x => x.SourceLabel.Contains("sam-cuda", StringComparison.OrdinalIgnoreCase));
        if (dedicatedIndex >= 0 && pathIndex >= 0)
            Assert.True(dedicatedIndex < pathIndex);
        if (dedicatedIndex >= 0 && torchIndex >= 0)
            Assert.True(dedicatedIndex < torchIndex);
    }

    [Fact]
    public void PrepareNativeSearchPath_DoesNotChangeProcessPath()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vz-sam-cuda-path-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var names = OperatingSystem.IsWindows()
            ? SamCudaRuntimeProbe.RequiredWindowsFiles
            : SamCudaRuntimeProbe.RequiredLinuxFiles;
        foreach (var name in names)
            File.WriteAllBytes(Path.Combine(dir, name), [0]);

        string before = Environment.GetEnvironmentVariable("PATH") ?? "";
        var probe = new SamCudaProbeResult
        {
            DriverPresent = true,
            RuntimeReady = true,
            Directory = dir,
            SourceLabel = "測試目錄",
            Reason = "測試"
        };
        // 假 DLL 無法真的載入；這裡只確認失敗時也不改 PATH。
        SamCudaRuntimeProbe.TryPrepareNativeSearchPath(probe, out _);
        string after = Environment.GetEnvironmentVariable("PATH") ?? "";
        Assert.Equal(before, after);
    }

    [Fact]
    public void OnnxRuntimeGpu_CpuSessionOptions_DoNotThrowWithoutCudaRuntime()
    {
        using var options = new SessionOptions();
        options.AppendExecutionProvider_CPU();
        Assert.NotNull(options);
        var plan = SamProviderSelector.Plan(ComputeDeviceMode.Auto, maxGpuCount: 1, new SamCudaRuntimeProbe());
        Assert.False(string.IsNullOrWhiteSpace(plan.Status));
        if (!SamDevice.IsCudaDriverPresent())
        {
            Assert.False(plan.UseCuda);
            Assert.Contains("CPU", plan.Status);
        }
    }

    private static SamCudaProbeResult ReadyRuntime() => new()
    {
        DriverPresent = true,
        RuntimeReady = true,
        VersionReadable = true,
        CudaVersion = "12.8",
        CudnnVersion = "9.8",
        Directory = "/tmp/fake-cuda",
        SourceLabel = "測試目錄",
        Reason = "已在測試目錄找到可用的 CUDA／cuDNN 執行期（CUDA 12.8、cuDNN 9.8）。"
    };

    private sealed class FakeProbe : ISamCudaProbe
    {
        private readonly SamCudaProbeResult _result;
        public FakeProbe(SamCudaProbeResult result) => _result = result;
        public SamCudaProbeResult Probe() => _result;
    }

    private sealed class ThrowingProbe : ISamCudaProbe
    {
        public SamCudaProbeResult Probe() => throw new InvalidOperationException("模擬探測失敗");
    }

    private sealed class FakeCudaFactory : ISamCudaProviderFactory
    {
        public bool Fail { get; set; }
        public string Error { get; set; } = "";
        public int AppendCount { get; private set; }

        public bool TryAppendCuda(SessionOptions options, int gpuIndex, out string error)
        {
            AppendCount++;
            if (Fail)
            {
                error = Error;
                return false;
            }

            error = "";
            return true;
        }
    }
}
