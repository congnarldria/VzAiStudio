using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Training;

/// <summary>
/// 目前行程套用中的硬體選擇。訓練／推理呼叫必須經過這裡，確保 GPU=0 與無顯卡 fallback 生效。
/// </summary>
public static class HardwareRuntime
{
    private static readonly object Gate = new();
    private static HardwareSettingsDocument _current = HardwareSettingsDocument.CreateDefault();

    public static HardwareSettingsDocument Current
    {
        get
        {
            lock (Gate)
                return Clone(_current);
        }
    }

    public static void Apply(HardwareSettingsDocument settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Clamp();
        lock (Gate)
            _current = Clone(settings);
    }

    public static ComputeDeviceDecision ResolveTrain(
        ComputeDeviceMode requested,
        bool cudaAvailable,
        bool requestedFp16,
        int cpuThreads = 0)
        => Resolve(Current.Train, requested, cudaAvailable, requestedFp16, cpuThreads);

    public static ComputeDeviceDecision ResolveInfer(
        ComputeDeviceMode requested,
        bool cudaAvailable,
        bool requestedFp16,
        int cpuThreads = 0)
    {
        var channel = Current.Infer;
        channel.Clamp();
        int threads = cpuThreads > 0 ? cpuThreads : channel.CpuThreads;
        var mode = channel.DeviceMode == ComputeDeviceMode.Cpu ? ComputeDeviceMode.Cpu : requested;
        if (channel.MaxGpuCount == 0)
            mode = ComputeDeviceMode.Cpu;
        var decision = ComputeDeviceSelector.Resolve(mode, cudaAvailable, requestedFp16, threads > 0 ? threads : 1, channel.MaxGpuCount);
        // 推論 0 表示自動分配，不要改寫成邏輯核心數。
        return new ComputeDeviceDecision
        {
            Success = decision.Success,
            Requested = decision.Requested,
            Resolved = decision.Resolved,
            UseCuda = decision.UseCuda,
            UseFp16 = decision.UseFp16,
            CpuThreads = threads > 0 ? threads : 0,
            Message = decision.Message
        };
    }

    public static ComputeDeviceDecision Resolve(
        HardwareChannelSettings channel,
        ComputeDeviceMode requested,
        bool cudaAvailable,
        bool requestedFp16,
        int cpuThreads = 0)
    {
        channel ??= new HardwareChannelSettings();
        channel.Clamp();

        // 模組若未指定執行緒，改用硬體設定；硬體為 0 則自動偵測。
        int threads = cpuThreads > 0 ? cpuThreads : channel.CpuThreads;

        // 硬體通道若強制 CPU，覆蓋模組請求。
        var mode = channel.DeviceMode == ComputeDeviceMode.Cpu ? ComputeDeviceMode.Cpu : requested;
        if (channel.MaxGpuCount == 0)
            mode = ComputeDeviceMode.Cpu;

        return ComputeDeviceSelector.Resolve(mode, cudaAvailable, requestedFp16, threads, channel.MaxGpuCount);
    }

    public static int PreferredGpuIndex(HardwareChannelSettings channel, int deviceCount)
    {
        channel ??= new HardwareChannelSettings();
        channel.Clamp();
        if (channel.MaxGpuCount <= 0 || deviceCount <= 0)
            return -1;
        foreach (var index in channel.GpuPriority)
        {
            if (index >= 0 && index < deviceCount)
                return index;
        }

        return 0;
    }

    private static HardwareSettingsDocument Clone(HardwareSettingsDocument src) => new()
    {
        Format = src.Format,
        FormatVersion = src.FormatVersion,
        Train = src.Train.Clone(),
        Infer = src.Infer.Clone()
    };
}
