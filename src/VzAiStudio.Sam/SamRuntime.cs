using VzAiStudio.Core.Segmentation.Sam;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Sam;

/// <summary>工作站用的 SAM 執行期：探測權重、依硬體設定建立引擎。</summary>
public static class SamRuntime
{
    public static SamWeightStatus ProbeWeights() => SamWeightLocator.Probe();

    /// <summary>建立引擎。權重未就緒時擲出 SamException，訊息可直接顯示在 UI。</summary>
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
}
