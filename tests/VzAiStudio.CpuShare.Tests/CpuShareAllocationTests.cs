using System.Diagnostics;
using VzAiStudio.Runtime;
using Xunit;

namespace VzAiStudio.CpuShare.Tests;

/// <summary>CPU 核心÷模型數、GPU 不計入、模型數為 0、機器已設 OMP，以及兩條執行緒各自的 OpenMP 數字。</summary>
[Collection("cpu-share")]
public sealed class CpuShareAllocationTests
{
    [Fact]
    public void ComputeIntra_DividesPhysicalCoresByCpuModels()
    {
        Assert.Equal(8, VzCpuShare.ComputeIntraThreads(8, 1));
        Assert.Equal(4, VzCpuShare.ComputeIntraThreads(8, 2));
        Assert.Equal(2, VzCpuShare.ComputeIntraThreads(8, 3));
        Assert.Equal(1, VzCpuShare.ComputeIntraThreads(8, 8));
        Assert.Equal(1, VzCpuShare.ComputeIntraThreads(8, 16));
        // 模型數為 0 時以 1 計，避免除以零。
        Assert.Equal(8, VzCpuShare.ComputeIntraThreads(8, 0));
        Assert.Equal(1, VzCpuShare.ComputeIntraThreads(0, 2));
    }

    [Fact]
    public void GpuSessions_AreNotCounted()
    {
        Assert.True(TryLoadNative(), "找不到原生 VzAiStudio.Native，無法驗證 GPU 模型不計入。");
        int before = VzCpuShare.CpuModelCount;
        int gpu = VzCpuShare.RegisterSession(isCpu: false);
        try
        {
            Assert.Equal(before, VzCpuShare.CpuModelCount);
        }
        finally
        {
            VzCpuShare.UnregisterSession(gpu, isCpu: false);
        }
    }

    [Fact]
    public void ZeroModels_ComputeUsesPhysicalCores()
    {
        Assert.Equal(
            VzCpuShare.PhysicalCores,
            VzCpuShare.ComputeIntraThreads(VzCpuShare.PhysicalCores, 0));
    }

    [Fact]
    public void OneCpuSession_AutoUsesAllPhysicalCores_WhenEnvNotLocked()
    {
        Assert.True(TryLoadNative(), "找不到原生 VzAiStudio.Native，無法驗證單一 CPU 模型的自動分配。");
        if (VzCpuShare.EnvLocked)
            return;

        VzCpuShare.SetFixedThreads(0);
        int token = VzCpuShare.RegisterSession(true);
        try
        {
            Assert.Equal(1, VzCpuShare.CpuModelCount);
            int applied = VzCpuShare.ApplyInferThreads();
            Assert.Equal(VzCpuShare.PhysicalCores, applied);
        }
        finally
        {
            VzCpuShare.UnregisterSession(token, true);
        }
    }

    [Fact]
    public void TwoThreads_GetIndependentOpenMpCounts()
    {
        Assert.True(TryLoadNative(), "找不到原生 VzAiStudio.Native，無法驗證每條執行緒各自的 OpenMP 數字。");

        int a = 0, b = 0;
        var t1 = new Thread(() =>
        {
            VzCpuShare.SetThisThreadThreads(2);
            Thread.Sleep(40);
            a = VzCpuShare.ThisThreadThreads();
        });
        var t2 = new Thread(() =>
        {
            VzCpuShare.SetThisThreadThreads(3);
            Thread.Sleep(40);
            b = VzCpuShare.ThisThreadThreads();
        });
        t1.Start();
        t2.Start();
        t1.Join();
        t2.Join();
        Assert.Equal(2, a);
        Assert.Equal(3, b);
    }

    [Fact]
    public void PeerModels_CrossProcessShareUsesMachineModelCount()
    {
        Assert.True(TryLoadNative(), "找不到原生 VzAiStudio.Native，無法驗證跨行程模型數。");
        if (VzCpuShare.EnvLocked)
            return;
        VzCpuShare.SetFixedThreads(0);
        VzCpuShare.SetPeerModels(2);
        int token = VzCpuShare.RegisterSession(true);
        try
        {
            int applied = VzCpuShare.ApplyInferThreads();
            int expected = VzCpuShare.ComputeIntraThreads(VzCpuShare.PhysicalCores, 2);
            Assert.Equal(expected, applied);
        }
        finally
        {
            VzCpuShare.UnregisterSession(token, true);
            VzCpuShare.SetPeerModels(0);
        }
    }

    [Fact]
    public void TwoCpuSessions_ApplyAutoShareOnEachInferThread()
    {
        Assert.True(TryLoadNative(), "找不到原生 VzAiStudio.Native，無法驗證兩條推論執行緒的分配。");

        VzCpuShare.SetFixedThreads(0);
        int s1 = VzCpuShare.RegisterSession(true);
        int s2 = VzCpuShare.RegisterSession(true);
        try
        {
            int expected = VzCpuShare.EnvLocked
                ? VzCpuShare.ResolveThreads(2, 0)
                : VzCpuShare.ComputeIntraThreads(VzCpuShare.PhysicalCores, 2);
            int a = 0, b = 0;
            var t1 = new Thread(() => a = VzCpuShare.ApplyInferThreads());
            var t2 = new Thread(() => b = VzCpuShare.ApplyInferThreads());
            t1.Start();
            t2.Start();
            t1.Join();
            t2.Join();
            Assert.Equal(expected, a);
            Assert.Equal(expected, b);
        }
        finally
        {
            VzCpuShare.UnregisterSession(s1, true);
            VzCpuShare.UnregisterSession(s2, true);
        }
    }

    [Fact]
    public void MachineOmpNumThreads_LocksAutoShare()
    {
        string probe = FindProbeDll();
        Assert.True(File.Exists(probe), "找不到 CpuShare.Probe：" + probe);

        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = "\"" + probe + "\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.Environment["OMP_NUM_THREADS"] = "3";
        psi.Environment["MKL_NUM_THREADS"] = "";
        psi.Environment.Remove("VZ_CPU_SHARE_ENV_LOCKED");
        psi.Environment.Remove("VZ_CPU_SHARE_TOPOLOGY_LOGGED");
        string nativeDir = FindNativeDir();
        if (!string.IsNullOrEmpty(nativeDir))
            psi.Environment["VZ_NATIVE_DIR"] = nativeDir;

        using var proc = Process.Start(psi);
        Assert.NotNull(proc);
        string stdout = proc!.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(30000);
        Assert.True(proc.ExitCode == 0, "探測行程失敗：" + stderr + stdout);
        Assert.Contains("locked=1", stdout);
        Assert.Contains("applied=3", stdout);
        Assert.Contains("omp=3", stdout);
    }

    [Fact]
    public void PhysicalCores_AtLeastOne()
    {
        Assert.True(VzCpuShare.PhysicalCores >= 1);
        Assert.True(VzCpuTopology.GetPhysicalCoreCount() >= 1);
    }

    private static bool TryLoadNative()
    {
        try
        {
            string nativeDir = FindNativeDir();
            if (!string.IsNullOrEmpty(nativeDir))
                VzNativeBridge.PreferredNativeDirectory = nativeDir;
            VzCpuShare.EnsureNative();
            VzCpuShare.ThisThreadThreads();
            return VzCpuShare.PhysicalCores >= 1;
        }
        catch
        {
            return false;
        }
    }

    private static string FindNativeDir()
    {
        string? env = Environment.GetEnvironmentVariable("VZ_NATIVE_DIR");
        if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env))
            return env;

        string baseDir = AppContext.BaseDirectory;
        if (File.Exists(Path.Combine(baseDir, "VzAiStudio.Native.so")) ||
            File.Exists(Path.Combine(baseDir, "VzAiStudio.Native.dll")))
            return baseDir;

        foreach (string candidate in new[]
                 {
                     "/tmp/vz-native-debug",
                     "/tmp/vz-native-release",
                     "/tmp/vz-native-torch-debug",
                     "/tmp/vz-native-torch-release"
                 })
        {
            if (File.Exists(Path.Combine(candidate, "VzAiStudio.Native.so")))
                return candidate;
        }
        return "";
    }

    private static string FindProbeDll()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        {
            Path.Combine(baseDir, "VzAiStudio.CpuShare.Probe.dll"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "VzAiStudio.CpuShare.Probe", "bin", "Debug", "net10.0", "VzAiStudio.CpuShare.Probe.dll")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "VzAiStudio.CpuShare.Probe", "bin", "Release", "net10.0", "VzAiStudio.CpuShare.Probe.dll"))
        };
        foreach (string c in candidates)
        {
            if (File.Exists(c))
                return c;
        }
        return candidates[0];
    }
}

[CollectionDefinition("cpu-share", DisableParallelization = true)]
public sealed class CpuShareCollection
{
}
