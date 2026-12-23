namespace VzAiStudio.Sdk;

/// <summary>
/// 二次開發推理選項。可指定裝置、GPU 數量、CPU 執行緒、原生 DLL 目錄與權重檢查。
/// </summary>
public sealed class VzInferenceOptions
{
    /// <summary>裝置模式。預設 <see cref="VzDeviceMode.Auto"/>。</summary>
    public VzDeviceMode DeviceMode { get; set; } = VzDeviceMode.Auto;

    /// <summary>最大 GPU 數量。預設 1。設為 0 時強制走 CPU（float32）。</summary>
    public int MaxGpuCount { get; set; } = 1;

    /// <summary>CPU 執行緒數。0 表示自動使用邏輯核心數。</summary>
    public int CpuThreads { get; set; }

    /// <summary>多卡優先順序，數字為 GPU 索引，越前面越優先。可為空。</summary>
    public IList<int>? GpuPriority { get; set; }

    /// <summary>原生 DLL 搜尋目錄。未指定時使用執行目錄。</summary>
    public string? NativeDllDirectory { get; set; }

    /// <summary>載入時檢查權重與清單一致性。預設開啟。</summary>
    public bool StrictVerifyWeights { get; set; } = true;

    /// <summary>建立預設選項。</summary>
    public static VzInferenceOptions CreateDefault() => new();

    /// <summary>複製一份獨立選項。</summary>
    public VzInferenceOptions Clone() => new()
    {
        DeviceMode = DeviceMode,
        MaxGpuCount = MaxGpuCount,
        CpuThreads = CpuThreads,
        GpuPriority = GpuPriority?.ToList(),
        NativeDllDirectory = NativeDllDirectory,
        StrictVerifyWeights = StrictVerifyWeights
    };

    internal void Clamp()
    {
        MaxGpuCount = Math.Clamp(MaxGpuCount, 0, 16);
        CpuThreads = CpuThreads < 0 ? 0 : Math.Min(CpuThreads, 256);
        if (GpuPriority is not null)
            GpuPriority = GpuPriority.Where(i => i >= 0 && i < 16).Distinct().ToList();
    }
}
