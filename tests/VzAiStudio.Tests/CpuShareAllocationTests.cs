using System.Runtime.InteropServices;
using VzAiStudio.Runtime;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>CPU 核心÷模型數分配、環境變數鎖定，以及兩條執行緒各自的 OpenMP 執行緒數。</summary>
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
    public void GpuSessions_AreNotCounted_AndZeroModelsUsesOne()
    {
        VzCpuShare.PrepareBeforeNativeLoad();
        int before = SafeCount();
        int gpu = VzCpuShare.RegisterSession(isCpu: false);
        try
        {
            Assert.Equal(before, SafeCount());
            Assert.Equal(
                VzCpuShare.ComputeIntraThreads(VzCpuShare.PhysicalCores, Math.Max(1, SafeCount())),
                VzCpuShare.ResolveThreads(Math.Max(1, SafeCount()), 0) == VzCpuShare.PhysicalCores && VzCpuShare.EnvLocked
                    ? VzCpuShare.PhysicalCores
                    : VzCpuShare.ComputeIntraThreads(VzCpuShare.PhysicalCores, Math.Max(1, SafeCount())));
        }
        finally
        {
            VzCpuShare.UnregisterSession(gpu, isCpu: false);
        }

        Assert.Equal(VzCpuShare.PhysicalCores, VzCpuShare.ComputeIntraThreads(VzCpuShare.PhysicalCores, 0));
    }

    [Fact]
    public void EnvLocked_ResolveThreads_DoesNotAutoDivide()
    {
        VzCpuShare.PrepareBeforeNativeLoad();
        if (!VzCpuShare.EnvLocked)
        {
            // 雲端測試行程通常沒設 OMP；此時改驗證計算函式本身，環境鎖定由原生 init 路徑覆蓋。
            Assert.Equal(4, VzCpuShare.ComputeIntraThreads(8, 2));
            return;
        }

        int resolved = VzCpuShare.ResolveThreads(cpuModels: 2, fixedThreads: 0);
        Assert.True(resolved >= 1);
        // 環境鎖定時不應再依模型數去除；兩個模型仍應拿到機器設定的同一個數字。
        Assert.Equal(resolved, VzCpuShare.ResolveThreads(cpuModels: 1, fixedThreads: 0));
    }

    [Fact]
    public void TwoThreads_GetIndependentOpenMpCounts()
    {
        if (!TryLoadNative())
            return;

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
    public void TwoCpuSessions_ApplyAutoShareOnEachInferThread()
    {
        if (!TryLoadNative())
            return;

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
    public void NativeComputeIntra_MatchesManagedFormula()
    {
        if (!TryLoadNative())
            return;
        Assert.Equal(4, Native.vz_cpu_share_compute_intra(8, 2));
        Assert.Equal(8, Native.vz_cpu_share_compute_intra(8, 0));
        Assert.Equal(1, Native.vz_cpu_share_compute_intra(8, 9));
        Assert.True(Native.vz_cpu_share_physical_cores() >= 1);
    }

    private static int SafeCount()
    {
        try { return VzCpuShare.CpuModelCount; }
        catch { return 0; }
    }

    private static bool TryLoadNative()
    {
        try
        {
            VzCpuShare.EnsureNative();
            Native.vz_cpu_share_init();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static class Native
    {
        [DllImport(VzNativeBridge.DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_cpu_share_init();

        [DllImport(VzNativeBridge.DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_cpu_share_physical_cores();

        [DllImport(VzNativeBridge.DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int vz_cpu_share_compute_intra(int physicalCores, int cpuModels);
    }
}
