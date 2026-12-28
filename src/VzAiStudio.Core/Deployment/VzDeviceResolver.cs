using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Deployment;

/// <summary>裝置解析結果。</summary>
public sealed class VzDeviceResolution
{
    /// <summary>是否允許繼續推論。</summary>
    public bool Success { get; init; }

    /// <summary>要求的模式。</summary>
    public VzDeviceMode Requested { get; init; }

    /// <summary>實際裝置。</summary>
    public VzDeviceMode Resolved { get; init; }

    /// <summary>是否使用 CUDA。</summary>
    public bool UseCuda { get; init; }

    /// <summary>是否使用 FP16。</summary>
    public bool UseFp16 { get; init; }

    /// <summary>是否偵測到 nvcuda.dll／libcuda。</summary>
    public bool NvCudaPresent { get; init; }

    /// <summary>繁體中文狀態訊息。</summary>
    public string Message { get; init; } = "";
}

/// <summary>
/// 產線裝置解析。無 GPU 或無 nvcuda.dll 時，Auto 必須安全回退 CPU FP32，絕不崩潰。
/// </summary>
public static class VzDeviceResolver
{
    /// <summary>Auto 回退 CPU 的標準繁中訊息。</summary>
    public const string AutoFallbackCpuFp32Message =
        "未偵測到可用 CUDA 顯卡或找不到 nvcuda.dll，已自動回退 CPU FP32 推論。";

    /// <summary>強制 CPU 訊息。</summary>
    public const string CpuForcedMessage = "強制使用 CPU FP32 推論，並停用 FP16。";

    /// <summary>CUDA 可用訊息。</summary>
    public const string CudaSelectedMessage = "已偵測到可用 CUDA，使用 GPU 執行。";

    /// <summary>強制 CUDA 但不可用。</summary>
    public const string CudaUnavailableMessage = "無法啟用 CUDA：未偵測到可用 CUDA 顯卡或找不到 nvcuda.dll。";

    /// <summary>解析裝置。探測失敗時視為無 CUDA，不向外拋例外。</summary>
    public static VzDeviceResolution Resolve(VzDeviceMode requested, bool requestedFp16, int gpuIndex = 0)
    {
        bool nvCuda = false;
        bool cudaAvailable = false;
        try
        {
            nvCuda = NativeSegmentationBridge.IsNvCudaPresent();
            var probe = new NativeSegmentationBridge().Probe();
            cudaAvailable = nvCuda && probe.CudaAvailable && probe.DeviceCount > 0;
            if (gpuIndex > 0 && probe.DeviceCount > 0 && gpuIndex >= probe.DeviceCount)
                cudaAvailable = false;
        }
        catch
        {
            nvCuda = false;
            cudaAvailable = false;
        }

        if (requested == VzDeviceMode.Cpu)
        {
            return new VzDeviceResolution
            {
                Success = true,
                Requested = requested,
                Resolved = VzDeviceMode.Cpu,
                UseCuda = false,
                UseFp16 = false,
                NvCudaPresent = nvCuda,
                Message = CpuForcedMessage
            };
        }

        if (requested == VzDeviceMode.Cuda)
        {
            if (!cudaAvailable)
            {
                return new VzDeviceResolution
                {
                    Success = false,
                    Requested = requested,
                    Resolved = VzDeviceMode.Cuda,
                    UseCuda = false,
                    UseFp16 = false,
                    NvCudaPresent = nvCuda,
                    Message = CudaUnavailableMessage
                };
            }

            return new VzDeviceResolution
            {
                Success = true,
                Requested = requested,
                Resolved = VzDeviceMode.Cuda,
                UseCuda = true,
                UseFp16 = requestedFp16,
                NvCudaPresent = nvCuda,
                Message = CudaSelectedMessage
            };
        }

        if (cudaAvailable)
        {
            return new VzDeviceResolution
            {
                Success = true,
                Requested = VzDeviceMode.Auto,
                Resolved = VzDeviceMode.Cuda,
                UseCuda = true,
                UseFp16 = requestedFp16,
                NvCudaPresent = nvCuda,
                Message = CudaSelectedMessage
            };
        }

        return new VzDeviceResolution
        {
            Success = true,
            Requested = VzDeviceMode.Auto,
            Resolved = VzDeviceMode.Cpu,
            UseCuda = false,
            UseFp16 = false,
            NvCudaPresent = nvCuda,
            Message = AutoFallbackCpuFp32Message
        };
    }
}
