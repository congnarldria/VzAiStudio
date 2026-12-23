namespace VzAiStudio.Core.Training;

/// <summary>
/// 裝置選擇結果。CPU 路徑一律 float32，並停用僅限 CUDA 的 FP16。
/// 後續檢測／分類等階段沿用同一套決策，避免無顯卡機器無法訓練或推理。
/// </summary>
public sealed class ComputeDeviceDecision
{
    public bool Success { get; init; }
    public ComputeDeviceMode Requested { get; init; }
    public ComputeDeviceMode Resolved { get; init; }
    public bool UseCuda { get; init; }
    public bool UseFp16 { get; init; }
    public int CpuThreads { get; init; }
    public string Message { get; init; } = "";
}

/// <summary>
/// 無顯卡／CPU 是一等公民。訓練與推理都必須能在純 CPU 完成。
/// </summary>
public static class ComputeDeviceSelector
{
    public const string AutoFallbackMessage = "未偵測到可用 CUDA 顯卡，自動改用 CPU 執行";
    public const string CudaUnavailableMessage = "無法啟用 CUDA：未偵測到可用 CUDA 顯卡。";
    public const string CpuForcedMessage = "強制使用 CPU（float32）。即使本機有顯卡，也可用此模式驗證 CPU 路徑。";
    public const string CudaSelectedMessage = "已偵測到可用 CUDA，使用 GPU 執行。";

    public static int DefaultCpuThreads()
    {
        return Math.Max(1, Environment.ProcessorCount);
    }

    public static int ClampCpuThreads(int cpuThreads)
    {
        if (cpuThreads <= 0)
            return DefaultCpuThreads();
        return Math.Clamp(cpuThreads, 1, 256);
    }

    /// <summary>CPU 或未解析到 CUDA 時，禁止 FP16。</summary>
    public static bool ShouldUseFp16(ComputeDeviceMode resolved, bool requestedFp16)
    {
        return requestedFp16 && resolved == ComputeDeviceMode.Cuda;
    }

    public const string GpuCountZeroMessage = "硬體設定的最大 GPU 數量為 0，已強制使用 CPU（float32），並停用 FP16。";

    public static ComputeDeviceDecision Resolve(
        ComputeDeviceMode requested,
        bool cudaAvailable,
        bool requestedFp16,
        int cpuThreads = 0,
        int maxGpuCount = -1)
    {
        int threads = ClampCpuThreads(cpuThreads);

        // 最大 GPU 數量為 0 時，無論 Auto／CUDA／CPU，一律強制走 CPU。
        if (maxGpuCount == 0)
        {
            return new ComputeDeviceDecision
            {
                Success = true,
                Requested = requested,
                Resolved = ComputeDeviceMode.Cpu,
                UseCuda = false,
                UseFp16 = false,
                CpuThreads = threads,
                Message = GpuCountZeroMessage
            };
        }

        if (requested == ComputeDeviceMode.Cpu)
        {
            return new ComputeDeviceDecision
            {
                Success = true,
                Requested = requested,
                Resolved = ComputeDeviceMode.Cpu,
                UseCuda = false,
                UseFp16 = false,
                CpuThreads = threads,
                Message = CpuForcedMessage
            };
        }

        if (requested == ComputeDeviceMode.Cuda)
        {
            if (!cudaAvailable)
            {
                return new ComputeDeviceDecision
                {
                    Success = false,
                    Requested = requested,
                    Resolved = ComputeDeviceMode.Cuda,
                    UseCuda = false,
                    UseFp16 = false,
                    CpuThreads = threads,
                    Message = CudaUnavailableMessage
                };
            }

            return new ComputeDeviceDecision
            {
                Success = true,
                Requested = requested,
                Resolved = ComputeDeviceMode.Cuda,
                UseCuda = true,
                UseFp16 = ShouldUseFp16(ComputeDeviceMode.Cuda, requestedFp16),
                CpuThreads = threads,
                Message = CudaSelectedMessage
            };
        }

        if (cudaAvailable)
        {
            return new ComputeDeviceDecision
            {
                Success = true,
                Requested = ComputeDeviceMode.Auto,
                Resolved = ComputeDeviceMode.Cuda,
                UseCuda = true,
                UseFp16 = ShouldUseFp16(ComputeDeviceMode.Cuda, requestedFp16),
                CpuThreads = threads,
                Message = CudaSelectedMessage
            };
        }

        return new ComputeDeviceDecision
        {
            Success = true,
            Requested = ComputeDeviceMode.Auto,
            Resolved = ComputeDeviceMode.Cpu,
            UseCuda = false,
            UseFp16 = false,
            CpuThreads = threads,
            Message = AutoFallbackMessage
        };
    }
}
