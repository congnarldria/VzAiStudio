using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Segmentation.Sam;

/// <summary>SAM 運算裝置選擇。預設 CPU；CUDA 只在驅動存在且工作階段建立成功時使用，失敗一律回退 CPU。</summary>
public static class SamDevice
{
    public const string CpuDefaultMessage = "SAM 使用 CPU（FP32）執行。";
    public const string CudaFallbackMessage = "SAM 無法啟用 CUDA，已自動回退 CPU（FP32）執行。";
    public const string AutoFallbackMessage = "未偵測到可用 CUDA 顯卡，SAM 自動改用 CPU（FP32）執行。";
    public const string CudaSelectedMessage = "SAM 使用 CUDA GPU 執行。";

    /// <summary>Windows 檢查 nvcuda.dll；其他系統檢查 libcuda。找不到時不得讓呼叫端崩潰。</summary>
    public static bool IsCudaDriverPresent()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var system = Environment.SystemDirectory;
                if (!string.IsNullOrWhiteSpace(system) && File.Exists(Path.Combine(system, "nvcuda.dll")))
                    return true;
                var path = Environment.GetEnvironmentVariable("PATH") ?? "";
                foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        if (File.Exists(Path.Combine(dir.Trim(), "nvcuda.dll")))
                            return true;
                    }
                    catch
                    {
                        // 單一 PATH 項目無法讀取時略過，繼續找下一個。
                    }
                }

                return false;
            }

            return File.Exists("/usr/lib/x86_64-linux-gnu/libcuda.so") ||
                   File.Exists("/usr/lib/x86_64-linux-gnu/libcuda.so.1") ||
                   File.Exists("/usr/lib64/libcuda.so") ||
                   File.Exists("/usr/lib64/libcuda.so.1");
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 決定是否嘗試 CUDA。SAM 預設走 CPU；只有硬體設定為 Auto／CUDA 且驅動存在時才嘗試。
    /// CUDA 模式在訓練流程會誠實失敗，但 SAM 標注失敗時改回退 CPU，避免標注畫面無法使用。
    /// </summary>
    public static (bool TryCuda, string StatusIfCpu) ResolveAttempt(ComputeDeviceMode requested, int maxGpuCount)
    {
        if (maxGpuCount == 0 || requested == ComputeDeviceMode.Cpu)
            return (false, requested == ComputeDeviceMode.Cpu || maxGpuCount == 0
                ? ComputeDeviceSelector.CpuForcedMessage
                : CpuDefaultMessage);

        bool driver = IsCudaDriverPresent();
        if (!driver)
        {
            return (false, requested == ComputeDeviceMode.Auto
                ? AutoFallbackMessage
                : CudaFallbackMessage);
        }

        return (true, CpuDefaultMessage);
    }
}
