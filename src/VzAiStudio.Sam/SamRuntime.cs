using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Segmentation.Sam;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Sam.Worker;

namespace VzAiStudio.Sam;

/// <summary>工作站用的 SAM 執行期：探測權重、依硬體設定建立引擎或獨立 worker。</summary>
public static class SamRuntime
{
    public static SamWeightStatus ProbeWeights() => SamWeightLocator.Probe();

    /// <summary>建立行程內引擎。權重未就緒時擲出 SamException，訊息可直接顯示在 UI。</summary>
    public static SamEngine CreateEngine(ComputeDeviceMode? requestedMode = null)
    {
        var status = ProbeWeights();
        if (!status.Ready)
        {
            StudioLogService.Default.Warn("SAM 權重未就緒：" + status.Reason);
            throw new SamException(status.Reason);
        }

        var hw = HardwareRuntime.Current.Infer;
        var mode = requestedMode ?? hw.DeviceMode;
        int gpu = hw.GpuPriority.Count > 0 ? hw.GpuPriority[0] : 0;
        StudioLogService.Default.Info($"開始載入 SAM：目錄 {status.Directory}｜要求裝置 {mode}｜最大 GPU {hw.MaxGpuCount}｜優先 GPU {gpu}");
        var backend = OnnxSamBackend.Create(status, mode, hw.CpuThreads, hw.MaxGpuCount, gpu);
        return new SamEngine(backend);
    }

    /// <summary>
    /// 標注預設路徑：Auto／CUDA 先走獨立 worker 的 GPU；
    /// worker 啟動失敗、沒有 GPU 或沒有 nvcuda.dll 時，退回原本的行程內 CPU，不崩潰。
    /// </summary>
    public static ISamSession CreateAnnotationSession(ComputeDeviceMode? requestedMode = null)
    {
        var status = ProbeWeights();
        if (!status.Ready)
        {
            StudioLogService.Default.Warn("SAM 權重未就緒：" + status.Reason);
            throw new SamException(status.Reason);
        }

        var hw = HardwareRuntime.Current.Infer;
        var mode = requestedMode ?? hw.DeviceMode;
        int gpu = hw.GpuPriority.Count > 0 ? hw.GpuPriority[0] : 0;
        StudioLogService.Default.Info($"開始載入 SAM 標注：目錄 {status.Directory}｜要求裝置 {mode}｜最大 GPU {hw.MaxGpuCount}｜優先 GPU {gpu}");

        if (mode == ComputeDeviceMode.Cpu || hw.MaxGpuCount == 0)
        {
            return CreateCpuSession(status, mode, hw, "SAM 使用 CPU（FP32）執行。");
        }

        if (!SamDevice.IsCudaDriverPresent())
        {
            string reason = mode == ComputeDeviceMode.Auto
                ? SamDevice.AutoFallbackMessage
                : SamDevice.MissingDriverMessage;
            StudioLogService.Default.Warn("SAM worker 未啟動：" + reason);
            return CreateCpuSession(status, ComputeDeviceMode.Cpu, hw, reason);
        }

        if (SamWorkerClient.TryStart(status, mode, gpu, hw.CpuThreads, requireCuda: true, out var worker, out var workerError)
            && worker is not null)
        {
            StudioLogService.Default.Info("SAM 標注改走獨立 worker：" + worker.DeviceStatus);
            return worker;
        }

        string fallback = "SAM worker 無法使用 GPU，已改用行程內 CPU（FP32）執行。原因：" +
                          (string.IsNullOrWhiteSpace(workerError) ? "未知錯誤。" : workerError);
        StudioLogService.Default.Warn(fallback);
        return CreateCpuSession(status, ComputeDeviceMode.Cpu, hw, fallback);
    }

    /// <summary>結束所有 SAM worker。主程式關閉或切換專案時呼叫。</summary>
    public static void ShutdownWorkers() => SamWorkerHost.ShutdownAll();

    private static ISamSession CreateCpuSession(
        SamWeightStatus status,
        ComputeDeviceMode mode,
        VzAiStudio.Core.Models.HardwareChannelSettings hw,
        string statusText)
    {
        int gpu = hw.GpuPriority.Count > 0 ? hw.GpuPriority[0] : 0;
        StudioLogService.Default.Info($"SAM 標注改走行程內 CPU：要求裝置 {mode}｜{statusText}");
        var backend = OnnxSamBackend.Create(status, ComputeDeviceMode.Cpu, hw.CpuThreads, hw.MaxGpuCount, gpu);
        var engine = new SamEngine(backend);
        return new StatusOverrideSession(new SamEngineSession(engine), statusText);
    }

    /// <summary>把退回原因覆寫到狀態列，實際推論仍走內層工作階段。</summary>
    private sealed class StatusOverrideSession : ISamSession
    {
        private readonly ISamSession _inner;
        private readonly string _status;

        public StatusOverrideSession(ISamSession inner, string status)
        {
            _inner = inner;
            _status = string.IsNullOrWhiteSpace(status) ? inner.DeviceStatus : status;
        }

        public SamModelSpec Spec => _inner.Spec;
        public string DeviceStatus => _status;
        public bool UsedWorkerCuda => _inner.UsedWorkerCuda;

        public SamSessionPrediction Predict(RgbImageBuffer image, SamPromptSnapshot prompts, CancellationToken ct = default)
            => _inner.Predict(image, prompts, ct);

        public void Dispose() => _inner.Dispose();
    }
}
