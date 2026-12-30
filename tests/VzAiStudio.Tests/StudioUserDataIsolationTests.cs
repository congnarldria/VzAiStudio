using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Segmentation.Sam;
using VzAiStudio.Core.Services;
using VzAiStudio.Runtime;
using VzAiStudio.Sam;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>證明測試套件不會刪除或改寫真實的 %LOCALAPPDATA%\VzAiStudio。</summary>
public sealed class StudioUserDataIsolationTests
{
    [Fact]
    public void TestProcess_UsesTempStudioHome_NotRealLocalAppData()
    {
        Assert.False(string.IsNullOrWhiteSpace(StudioTestIsolation.TestHome));
        Assert.True(StudioAppPaths.IsUnderTemp(StudioTestIsolation.TestHome));
        Assert.Equal(
            Path.GetFullPath(StudioTestIsolation.TestHome),
            Path.GetFullPath(StudioAppPaths.UserHome()));
        Assert.False(StudioAppPaths.IsDefaultUserHomePath(StudioAppPaths.UserHome()));
        Assert.StartsWith(StudioTestIsolation.TestHome, SamWeightLocator.DefaultDirectory(), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(StudioTestIsolation.TestHome, YoloWeightCatalog.DefaultDirectory(), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(StudioTestIsolation.TestHome, DetrWeightCatalog.DefaultDirectory(), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(StudioTestIsolation.TestHome, StudioLogService.Default.DirectoryPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RecursiveDeleteGuard_RefusesRealUserHomeAndModels()
    {
        string realHome = StudioAppPaths.DefaultUserHome();
        string realModels = Path.Combine(realHome, "models");
        Assert.False(StudioAppPaths.CanRecursivelyDelete(realHome));
        Assert.False(StudioAppPaths.CanRecursivelyDelete(realModels));
        Assert.False(StudioAppPaths.CanRecursivelyDelete(Path.Combine(realModels, "sam")));
        Assert.True(StudioAppPaths.CanRecursivelyDelete(StudioTestIsolation.TestHome));
        Assert.False(StudioAppPaths.TryDeleteDirectory(realHome, recursive: true));
        Assert.False(StudioAppPaths.TryDeleteDirectory(realModels, recursive: true));
    }

    [Fact]
    public void MainViewModel_WritesOnlyTempHome_AndRealUserModelsStayIntact()
    {
        var vm = new MainViewModel();
        Assert.StartsWith(
            Path.GetFullPath(StudioTestIsolation.TestHome),
            Path.GetFullPath(vm.Session.UserSettingsDirectory),
            StringComparison.OrdinalIgnoreCase);

        string realHome = StudioTestIsolation.RealUserHome;
        if (StudioTestIsolation.RealUserHomeExistedAtStart)
            Assert.True(Directory.Exists(realHome), "真實使用者資料根目錄在測試期間被刪除");
        if (StudioTestIsolation.RealModelsExistedAtStart)
            Assert.True(Directory.Exists(StudioTestIsolation.RealModelsRoot), "真實 models 目錄在測試期間被刪除");

        var bridge = new VzAiStudio.Core.Training.NativeSegmentationBridge();
        _ = bridge.Probe();
        string realLog = Path.Combine(StudioTestIsolation.RealUserHome, "logs", "studio.log");
        if (StudioTestIsolation.RealLogExistedAtStart)
        {
            Assert.True(File.Exists(realLog));
            Assert.Equal(StudioTestIsolation.RealLogWriteUtcAtStart, File.GetLastWriteTimeUtc(realLog));
        }
        else
        {
            Assert.False(File.Exists(realLog), "測試行程不可在真實使用者目錄新建 studio.log");
        }
    }

    [Fact]
    public void CudaPin_SetsCublasWorkspace_AndDoesNotRequireNvcuda()
    {
        LibTorchCudaPin.PrepareProcessCudaRuntime();
        Assert.Equal(LibTorchCudaPin.CublasWorkspaceConfig, Environment.GetEnvironmentVariable("CUBLAS_WORKSPACE_CONFIG"));
        Assert.Equal(LibTorchCudaPin.CublasWorkspaceConfig, LibTorchCudaPin.ReadCublasWorkspaceConfigWin32());
        Assert.Equal(LibTorchCudaPin.CublasWorkspaceConfig, LibTorchCudaPin.ReadCublasWorkspaceConfigCrt());
        Assert.Contains("nvrtc-builtins64_126.dll", LibTorchCudaPin.Cu126RuntimeDllNames);
        Assert.DoesNotContain(LibTorchCudaPin.Cu126RuntimeDllNames, n => n.Contains("128", StringComparison.Ordinal));
        if (!LibTorchCudaPin.IsNvCudaPresent())
        {
            var probe = new NativeSegmentationBridgeProbe();
            Assert.False(probe.Crashed);
        }
    }

    [Fact]
    public void SamCudaPrepare_DoesNotPreloadSamCudaWhenLibTorchCu126AlreadyPinned()
    {
        string before = Environment.GetEnvironmentVariable("PATH") ?? "";
        LibTorchCudaPin.PrepareProcessCudaRuntime();
        var fake = new SamCudaProbeResult
        {
            DriverPresent = true,
            RuntimeReady = true,
            Directory = Path.Combine(StudioTestIsolation.TestHome, "sam-cuda"),
            SourceLabel = "測試",
            Reason = "測試"
        };
        Directory.CreateDirectory(fake.Directory);
        SamCudaRuntimeProbe.TryPrepareNativeSearchPath(fake, out _);
        string after = Environment.GetEnvironmentVariable("PATH") ?? "";
        Assert.Equal(before, after);
        if (LibTorchCudaPin.ProcessUsesOrWillUseLibTorchCuda() || LibTorchCudaPin.LoadedCudaRuntimeIsLibTorchCu126())
        {
            Assert.False(SamCudaRuntimeProbe.TryPrepareNativeSearchPath(fake, out string error));
            Assert.Contains("CPU", error);
        }
    }

    private sealed class NativeSegmentationBridgeProbe
    {
        public bool Crashed { get; }
        public NativeSegmentationBridgeProbe()
        {
            try
            {
                var bridge = new VzAiStudio.Core.Training.NativeSegmentationBridge();
                _ = bridge.Probe();
                Crashed = false;
            }
            catch
            {
                Crashed = true;
            }
        }
    }
}
