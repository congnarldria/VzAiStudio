using System.Runtime.InteropServices;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.AutoLabeling;

/// <summary>
/// 實機硬體探測快照（GPU／VRAM／系統可用 RAM）。
/// </summary>
public sealed class HardwareSnapshot
{
    public bool CudaAvailable { get; set; }
    public int GpuCount { get; set; }
    public double GpuVramTotalMb { get; set; }
    public double GpuVramFreeMb { get; set; }
    public double SystemAvailableRamMb { get; set; }
    public double SystemTotalRamMb { get; set; }
    public string ProbeMessage { get; set; } = "";

    public string FormatSummary()
    {
        string gpuPart = CudaAvailable && GpuCount > 0
            ? $"CUDA GPU x{GpuCount}（可用 VRAM {GpuVramFreeMb:F0}/{GpuVramTotalMb:F0} MB）"
            : "無可用 CUDA GPU（純 CPU 環境）";
        return $"{gpuPart}，系統可用 RAM {SystemAvailableRamMb:F0}/{SystemTotalRamMb:F0} MB";
    }
}

/// <summary>
/// 硬體防呆檢查結果。配置不足時一律回傳 CanStart=false，不拋出未處理例外。
/// </summary>
public sealed class HardwareCheckResult
{
    public bool CanStart { get; init; }
    public string Reason { get; init; } = "";
    public HardwareSnapshot Snapshot { get; init; } = new();
    public DateTimeOffset CheckedAt { get; init; } = DateTimeOffset.Now;
}

/// <summary>
/// 內網 AI 標註 Server 與本機大模型啟動前的硬體防呆守衛。
/// 只要偵測到真機配置不足，絕對不啟動 Server／不硬載模型，並寫入繁體中文 Log 供使用者查看。
/// </summary>
public sealed class AiGatewayHardwareGuard
{
    private readonly object _gate = new();
    private readonly List<string> _recentLogs = new();
    private HardwareCheckResult? _lastResult;

    public HardwareCheckResult? LastResult
    {
        get { lock (_gate) return _lastResult; }
    }

    public IReadOnlyList<string> RecentLogs
    {
        get { lock (_gate) return _recentLogs.ToList(); }
    }

    /// <summary>
    /// 安全探測目前機台 GPU 與系統記憶體（缺 nvcuda.dll 或無原生 DLL 時絕不崩潰）。
    /// </summary>
    public static HardwareSnapshot CollectSystemSnapshot(NativeSegmentationBridge? bridge = null)
    {
        var snapshot = new HardwareSnapshot();
        try
        {
            var probe = (bridge ?? new NativeSegmentationBridge()).Probe();
            snapshot.CudaAvailable = probe.CudaAvailable;
            snapshot.GpuCount = probe.DeviceCount;
            snapshot.GpuVramTotalMb = probe.VramTotalMb;
            snapshot.GpuVramFreeMb = probe.VramFreeMb;
            snapshot.ProbeMessage = probe.Message ?? "";
        }
        catch (Exception ex)
        {
            snapshot.CudaAvailable = false;
            snapshot.GpuCount = 0;
            snapshot.ProbeMessage = $"探測 GPU 時改採安全回退（CPU 模式）：{ex.Message}";
        }

        TryReadSystemMemory(out double availMb, out double totalMb);
        snapshot.SystemAvailableRamMb = availMb;
        snapshot.SystemTotalRamMb = totalMb;
        return snapshot;
    }

    /// <summary>
    /// 純規則評估目前硬體是否符合門檻。
    /// </summary>
    public static HardwareCheckResult Evaluate(
        HardwareSnapshot snapshot,
        AiGatewaySettingsDocument settings,
        bool forLocalLlm = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(settings);
        settings.Clamp();

        if (snapshot.SystemAvailableRamMb < settings.MinSystemAvailableRamMb)
        {
            return new HardwareCheckResult
            {
                CanStart = false,
                Reason = $"硬體防呆已略過啟動：系統可用記憶體不足（目前可用 {snapshot.SystemAvailableRamMb:F0} MB，低於門檻 {settings.MinSystemAvailableRamMb:F0} MB）。{snapshot.FormatSummary()}",
                Snapshot = snapshot,
                CheckedAt = DateTimeOffset.Now
            };
        }

        bool needGpu = settings.RequireGpuForServer || forLocalLlm;
        if (needGpu)
        {
            if (!snapshot.CudaAvailable || snapshot.GpuCount <= 0)
            {
                string target = forLocalLlm ? "本機大型視覺模型" : "內網 AI 標註主機（已勾選需要 GPU）";
                return new HardwareCheckResult
                {
                    CanStart = false,
                    Reason = $"硬體防呆已略過啟動：{target}需要可用 CUDA GPU，但目前機台無可用 GPU。{snapshot.FormatSummary()}",
                    Snapshot = snapshot,
                    CheckedAt = DateTimeOffset.Now
                };
            }

            if (snapshot.GpuVramFreeMb < settings.MinGpuFreeVramMb)
            {
                return new HardwareCheckResult
                {
                    CanStart = false,
                    Reason = $"硬體防呆已略過啟動：GPU 剩餘顯存不足（目前剩餘 {snapshot.GpuVramFreeMb:F0} MB，低於門檻 {settings.MinGpuFreeVramMb:F0} MB）。{snapshot.FormatSummary()}",
                    Snapshot = snapshot,
                    CheckedAt = DateTimeOffset.Now
                };
            }
        }

        return new HardwareCheckResult
        {
            CanStart = true,
            Reason = $"硬體檢查通過：{snapshot.FormatSummary()}",
            Snapshot = snapshot,
            CheckedAt = DateTimeOffset.Now
        };
    }

    /// <summary>
    /// 評估硬體並寫入繁體中文 Log（同時保存記憶體內紀錄供 UI Tooltip 與設定視窗顯示）。
    /// </summary>
    public HardwareCheckResult EvaluateAndLog(
        HardwareSnapshot snapshot,
        AiGatewaySettingsDocument settings,
        string? logFilePath = null,
        bool forLocalLlm = false)
    {
        var result = Evaluate(snapshot, settings, forLocalLlm);
        string level = result.CanStart ? "INFO" : "WARN";
        string line = $"[{result.CheckedAt:yyyy-MM-dd HH:mm:ss}] [{level}] {result.Reason}";

        lock (_gate)
        {
            _lastResult = result;
            _recentLogs.Add(line);
            if (_recentLogs.Count > 100)
                _recentLogs.RemoveAt(0);
        }

        TryAppendLogFile(logFilePath ?? AiGatewaySettingsStore.DefaultHardwareLogPath(), line);
        return result;
    }

    public void AppendLog(string message, string? logFilePath = null)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;
        string line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] [INFO] {message}";
        lock (_gate)
        {
            _recentLogs.Add(line);
            if (_recentLogs.Count > 100)
                _recentLogs.RemoveAt(0);
        }
        TryAppendLogFile(logFilePath ?? AiGatewaySettingsStore.DefaultHardwareLogPath(), line);
    }

    private static void TryAppendLogFile(string filePath, string line)
    {
        try
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            File.AppendAllText(filePath, line + Environment.NewLine);
        }
        catch
        {
            // Log 檔寫入失敗不可中斷主流程。
        }
    }

    private static void TryReadSystemMemory(out double availableMb, out double totalMb)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
                if (GlobalMemoryStatusEx(ref status))
                {
                    availableMb = status.ullAvailPhys / (1024.0 * 1024.0);
                    totalMb = status.ullTotalPhys / (1024.0 * 1024.0);
                    return;
                }
            }
            catch
            {
                // 改用 .NET GC 資訊回退。
            }
        }

        var gcInfo = GC.GetGCMemoryInfo();
        totalMb = gcInfo.TotalAvailableMemoryBytes > 0
            ? gcInfo.TotalAvailableMemoryBytes / (1024.0 * 1024.0)
            : 4096.0;
        long usedBytes = Math.Max(0, gcInfo.MemoryLoadBytes);
        long availBytes = Math.Max(0, gcInfo.TotalAvailableMemoryBytes - usedBytes);
        availableMb = availBytes > 0 ? availBytes / (1024.0 * 1024.0) : totalMb * 0.5;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);
}
