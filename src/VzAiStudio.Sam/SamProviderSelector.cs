using Microsoft.ML.OnnxRuntime;
using VzAiStudio.Core.Segmentation.Sam;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Sam;

/// <summary>提供者選擇結果。UseCuda 為真時，呼叫端才可附加 CUDA 執行提供者。</summary>
public sealed class SamProviderPlan
{
    public bool UseCuda { get; init; }
    public string Status { get; init; } = SamDevice.CpuDefaultMessage;
    public string LogReason { get; init; } = "";
}

/// <summary>可替換的 CUDA 提供者工廠。正式環境呼叫 ONNX Runtime；測試可模擬附加失敗。</summary>
public interface ISamCudaProviderFactory
{
    bool TryAppendCuda(SessionOptions options, int gpuIndex, out string error);
}

/// <summary>以反射呼叫 AppendExecutionProvider_CUDA，避免受控 API 缺失時讓行程崩潰。</summary>
public sealed class OnnxSamCudaProviderFactory : ISamCudaProviderFactory
{
    public bool TryAppendCuda(SessionOptions options, int gpuIndex, out string error)
    {
        error = "";
        try
        {
            var method = typeof(SessionOptions).GetMethod("AppendExecutionProvider_CUDA", [typeof(int)]);
            if (method is null)
            {
                error = "這個 ONNX Runtime 組建沒有 CUDA 執行提供者。";
                return false;
            }

            method.Invoke(options, [Math.Max(0, gpuIndex)]);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.InnerException?.Message ?? ex.Message;
            return false;
        }
    }
}

/// <summary>依硬體模式、驅動、CUDA／cuDNN 執行期與提供者工廠，決定 SAM 要走 CUDA 還是 CPU。</summary>
public static class SamProviderSelector
{
    public static SamProviderPlan Plan(
        ComputeDeviceMode requested,
        int maxGpuCount,
        ISamCudaProbe probe)
    {
        if (maxGpuCount == 0 || requested == ComputeDeviceMode.Cpu)
        {
            string forced = ComputeDeviceSelector.CpuForcedMessage;
            return new SamProviderPlan { UseCuda = false, Status = forced, LogReason = forced };
        }

        SamCudaProbeResult runtime;
        try
        {
            runtime = probe.Probe();
        }
        catch (Exception ex)
        {
            string reason = "探測 CUDA 執行期失敗，SAM 改用 CPU（FP32）執行：" + ex.Message;
            return new SamProviderPlan { UseCuda = false, Status = reason, LogReason = reason };
        }

        if (!runtime.DriverPresent)
        {
            string reason = requested == ComputeDeviceMode.Auto
                ? SamDevice.AutoFallbackMessage
                : (string.IsNullOrWhiteSpace(runtime.Reason) ? SamDevice.MissingDriverMessage : runtime.Reason);
            return new SamProviderPlan { UseCuda = false, Status = reason, LogReason = reason };
        }

        if (!runtime.RuntimeReady)
        {
            string reason = string.IsNullOrWhiteSpace(runtime.Reason)
                ? SamDevice.MissingRuntimeMessage
                : runtime.Reason;
            if (!reason.Contains("CPU", StringComparison.Ordinal))
                reason += " SAM 改用 CPU（FP32）執行。";
            return new SamProviderPlan { UseCuda = false, Status = reason, LogReason = reason };
        }

        return new SamProviderPlan
        {
            UseCuda = true,
            Status = SamDevice.CudaSelectedMessage,
            LogReason = runtime.Reason
        };
    }

    public static SamProviderPlan FallbackAfterCudaFailure(string detail)
    {
        string reason = string.IsNullOrWhiteSpace(detail)
            ? SamDevice.CudaFallbackMessage
            : SamDevice.CudaFallbackMessage + "原因：" + detail;
        return new SamProviderPlan
        {
            UseCuda = false,
            Status = reason,
            LogReason = reason
        };
    }
}
