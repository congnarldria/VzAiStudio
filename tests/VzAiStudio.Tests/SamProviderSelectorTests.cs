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
