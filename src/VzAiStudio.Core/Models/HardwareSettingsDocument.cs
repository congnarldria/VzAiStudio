using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Models;

/// <summary>
/// 訓練或推理其中一側的硬體通道設定。
/// </summary>
public sealed class HardwareChannelSettings
{
    public ComputeDeviceMode DeviceMode { get; set; } = ComputeDeviceMode.Auto;

    /// <summary>最大 GPU 數量。0 表示強制 CPU。</summary>
    public int MaxGpuCount { get; set; } = 1;

    /// <summary>多卡優先權順序，數字為 GPU 索引，越前面越優先。</summary>
    public List<int> GpuPriority { get; set; } = new() { 0 };

    /// <summary>CPU 執行緒數。0 表示自動（推論為實體核心÷CPU 模型數；訓練為實體核心數）。</summary>
    public int CpuThreads { get; set; }

    public HardwareChannelSettings Clone() => new()
    {
        DeviceMode = DeviceMode,
        MaxGpuCount = MaxGpuCount,
        GpuPriority = GpuPriority.ToList(),
        CpuThreads = CpuThreads
    };

    public void Clamp()
    {
        MaxGpuCount = Math.Clamp(MaxGpuCount, 0, 16);
        CpuThreads = CpuThreads < 0 ? 0 : Math.Min(CpuThreads, 256);
        GpuPriority ??= new List<int>();
        if (GpuPriority.Count == 0)
            GpuPriority.Add(0);
        GpuPriority = GpuPriority.Where(i => i >= 0 && i < 16).Distinct().ToList();
        if (GpuPriority.Count == 0)
            GpuPriority.Add(0);
    }
}

/// <summary>
/// 工作區／使用者硬體選擇。訓練與推理分開設定。
/// </summary>
public sealed class HardwareSettingsDocument
{
    public string Format { get; set; } = "vzhw";
    public int FormatVersion { get; set; } = 1;
    public HardwareChannelSettings Train { get; set; } = new();
    public HardwareChannelSettings Infer { get; set; } = new();

    public static HardwareSettingsDocument CreateDefault()
    {
        var doc = new HardwareSettingsDocument();
        doc.Train.CpuThreads = 0;
        doc.Infer.CpuThreads = 0;
        return doc;
    }

    public void Clamp()
    {
        Train ??= new HardwareChannelSettings();
        Infer ??= new HardwareChannelSettings();
        Train.Clamp();
        Infer.Clamp();
    }
}
