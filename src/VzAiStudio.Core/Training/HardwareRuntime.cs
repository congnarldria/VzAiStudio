using System.Threading;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Training;

/// <summary>
/// 目前行程套用中的硬體選擇。訓練／推理呼叫必須經過這裡，確保 GPU=0 與無顯卡 fallback 生效。
/// </summary>
public static class HardwareRuntime
{
    private static readonly object Gate = new();
    private static HardwareSettingsDocument _current = HardwareSettingsDocument.CreateDefault();
    private static readonly AsyncLocal<ComputeDeviceMode?> ForcedInferMode = new();
    private static readonly AsyncLocal<int?> ForcedInferThreads = new();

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
        if (ForcedInferMode.Value is { } forced)
            requested = forced;
        if (ForcedInferThreads.Value is { } threads && threads > 0)
            cpuThreads = threads;
        return Resolve(Current.Infer, requested, cudaAvailable, requestedFp16, cpuThreads);
    }

    /// <summary>無頭命令列在單次推論期間強制裝置與 CPU 執行緒；結束時還原。</summary>
    public static IDisposable ForceInfer(ComputeDeviceMode mode, int cpuThreads = 1)
    {
        var prevMode = ForcedInferMode.Value;
        var prevThreads = ForcedInferThreads.Value;
        ForcedInferMode.Value = mode;
        ForcedInferThreads.Value = Math.Max(1, cpuThreads);
        return new RestoreForce(prevMode, prevThreads);
    }

    private sealed class RestoreForce(ComputeDeviceMode? mode, int? threads) : IDisposable
    {
        public void Dispose()
        {
            ForcedInferMode.Value = mode;
            ForcedInferThreads.Value = threads;
        }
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
