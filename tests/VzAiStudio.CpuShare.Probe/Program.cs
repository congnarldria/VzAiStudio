using VzAiStudio.Runtime;

namespace VzAiStudio.CpuShare.Probe;

/// <summary>
/// 在獨立行程裡初始化 CPU 分配，印出是否鎖定環境、實體核心，以及一個 CPU 模型時實際套用的執行緒數。
/// </summary>
internal static class Program
{
    private static int Main()
    {
        string? nativeDir = Environment.GetEnvironmentVariable("VZ_NATIVE_DIR");
        if (!string.IsNullOrWhiteSpace(nativeDir))
            VzNativeBridge.PreferredNativeDirectory = nativeDir;

        VzCpuShare.PrepareBeforeNativeLoad();
        VzCpuShare.EnsureNative();
        VzCpuShare.SetFixedThreads(0);

        int token = VzCpuShare.RegisterSession(isCpu: true);
        try
        {
            int applied = VzCpuShare.ApplyInferThreads();
            Console.WriteLine("physical=" + VzCpuShare.PhysicalCores);
            Console.WriteLine("locked=" + (VzCpuShare.EnvLocked ? "1" : "0"));
            Console.WriteLine("models=" + VzCpuShare.CpuModelCount);
            Console.WriteLine("applied=" + applied);
            Console.WriteLine("omp=" + (Environment.GetEnvironmentVariable("OMP_NUM_THREADS") ?? ""));
            return 0;
        }
        finally
        {
            VzCpuShare.UnregisterSession(token, isCpu: true);
        }
    }
}
