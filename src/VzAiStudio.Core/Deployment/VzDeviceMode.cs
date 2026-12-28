namespace VzAiStudio.Core.Deployment;

/// <summary>
/// 產線推論裝置模式。CPU 是一等公民：沒有 NVIDIA 顯卡或沒有 nvcuda.dll 時仍必須能完成推論。
/// </summary>
public enum VzDeviceMode
{
    /// <summary>有可用 CUDA 就用 GPU；否則自動回退 CPU FP32。</summary>
    Auto = 0,

    /// <summary>強制使用 CUDA。沒有可用顯卡時誠實失敗，絕不假裝成功。</summary>
    Cuda = 1,

    /// <summary>強制使用 CPU（float32），並停用 FP16。</summary>
    Cpu = 2
}
