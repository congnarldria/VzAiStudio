using System.Text;

namespace VzAiStudio.Core.Services;

public sealed class StudioLogEntry
{
    public DateTimeOffset TimeUtc { get; set; } = DateTimeOffset.UtcNow;
    public string Level { get; set; } = "資訊";
    public string Message { get; set; } = "";
}

/// <summary>
/// 內建日誌。可篩選層級並匯出。
/// 支援 Info／Warn／Error 分級、例外完整堆疊、BINDING_ERROR，以及 studio.log 超過 5 MB 時自動輪替為 studio.log.1～studio.log.5。
/// 寫入失敗一律吞掉，不影響主程式。
/// </summary>
public sealed class StudioLogService
{
    public const long DefaultMaxBytes = 5L * 1024 * 1024;
    public const int DefaultKeepFiles = 5;

    // 同一個 studio.log 可能同時被工作階段實例與全域診斷入口寫入，因此使用行程內共用鎖。
    private static readonly object GlobalGate = new();

    private readonly string _directory;
    private readonly string _file;
    private readonly long _maxBytes;
    private readonly int _keepFiles;

    public StudioLogService(string userSettingsDirectory)
        : this(userSettingsDirectory, DefaultMaxBytes, DefaultKeepFiles)
    {
    }

    /// <summary>測試可指定較小的輪替門檻與保留份數。</summary>
    public StudioLogService(string userSettingsDirectory, long maxBytes, int keepFiles)
    {
        _directory = Path.Combine(userSettingsDirectory, "logs");
        try { Directory.CreateDirectory(_directory); } catch { /* 日誌目錄建立失敗不影響主程式 */ }
        _file = Path.Combine(_directory, "studio.log");
        _maxBytes = maxBytes > 0 ? maxBytes : DefaultMaxBytes;
        _keepFiles = Math.Clamp(keepFiles, 1, 20);
    }

    public string DirectoryPath => _directory;
    public string FilePath => _file;
    public long MaxBytes => _maxBytes;
    public int KeepFiles => _keepFiles;

    /// <summary>全域診斷入口，寫入 %LocalAppData%\VzAiStudio\logs\studio.log。App、錯誤彈窗與綁定監聽共用。</summary>
    public static StudioLogService Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VzAiStudio"));

    /// <summary>此記錄檔對應的行程內記憶體緩衝區。即時面板訂閱此處，不必輪詢 studio.log。</summary>
    public StudioLogMemoryBuffer LiveBuffer => StudioLogHub.ForFile(_file);

    public void Write(string level, string message)
    {
        try
        {
            var safeMessage = message ?? "";
            var now = DateTimeOffset.Now;
            var line = $"{now:yyyy-MM-dd HH:mm:ss.fff}\t{level}\t{safeMessage}{Environment.NewLine}";
            lock (GlobalGate)
            {
                Directory.CreateDirectory(_directory);
                RotateIfNeeded(Encoding.UTF8.GetByteCount(line));
                File.AppendAllText(_file, line, new UTF8Encoding(false));
                // 寫檔成功後才推送到記憶體緩衝區，讓即時面板與 studio.log 內容一致。
                LiveBuffer.Publish(level ?? "資訊", safeMessage, now);
            }
        }
        catch
        {
            // 日誌寫入失敗不可影響主程式。
        }
    }

    /// <summary>
    /// 在與寫檔相同的鎖內讀取最近列，並回傳當下的記憶體序號。
    /// 即時面板應先訂閱，再呼叫此方法，最後只套用序號較大的即時列，避免漏列或重複。
    /// </summary>
    public (List<StudioLogLiveLine> Lines, long Sequence) ReadRecentForLiveView(int maxEntries = StudioLogLiveLimits.OpenLoadCount)
    {
        lock (GlobalGate)
        {
            var lines = StudioLogParser.ReadRecent(_file, _keepFiles, maxEntries);
            return (lines, LiveBuffer.Sequence);
        }
    }

    public void Info(string message) => Write("資訊", message);

    public void Warn(string message) => Write("警告", message);

    /// <summary>記錄錯誤。若附帶例外，會輸出完整 ex.ToString()（含 InnerException 與 StackTrace）。</summary>
    public void Error(string source, string message, Exception? ex = null)
    {
        var text = string.IsNullOrWhiteSpace(source) ? message ?? "" : $"[{source}] {message}";
        if (ex is not null)
            text += Environment.NewLine + ex.ToString();
        Write("錯誤", text);
    }

    /// <summary>記錄 WPF 資料綁定錯誤。</summary>
    public void BindingError(string message) => Write("BINDING_ERROR", message);

    /// <summary>目前檔案加上即將寫入的位元組會超過門檻時，輪替 studio.log → studio.log.1 → … → studio.log.N。</summary>
    private void RotateIfNeeded(int incomingBytes)
    {
        if (!File.Exists(_file))
            return;
        var length = new FileInfo(_file).Length;
        if (length == 0 || length + incomingBytes <= _maxBytes)
            return;

        var oldest = _file + "." + _keepFiles;
        if (File.Exists(oldest))
            File.Delete(oldest);
        for (int i = _keepFiles - 1; i >= 1; i--)
        {
            var from = _file + "." + i;
            var to = _file + "." + (i + 1);
            if (File.Exists(from))
                File.Move(from, to, overwrite: true);
        }

        File.Move(_file, _file + ".1", overwrite: true);
    }

    public List<StudioLogEntry> Read(string? levelFilter = null)
    {
        lock (GlobalGate)
        {
            if (!File.Exists(_file))
                return new List<StudioLogEntry>();
            var list = new List<StudioLogEntry>();
            StudioLogEntry? last = null;
            bool lastIncluded = false;
            foreach (var line in File.ReadAllLines(_file))
            {
                var parts = line.Split('\t');
                if (parts.Length < 3)
                {
                    // 例外堆疊的後續行沒有時間與層級，併回上一筆，讓日誌檢視器也能看到完整堆疊。
                    if (lastIncluded && last is not null)
                        last.Message += Environment.NewLine + line;
                    continue;
                }

                var entry = new StudioLogEntry
                {
                    TimeUtc = DateTimeOffset.TryParse(parts[0], out var t) ? t : DateTimeOffset.Now,
                    Level = parts[1],
                    Message = string.Join('\t', parts.Skip(2))
                };
                if (!string.IsNullOrWhiteSpace(levelFilter) &&
                    !string.Equals(levelFilter, "全部", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(entry.Level, levelFilter, StringComparison.OrdinalIgnoreCase))
                {
                    last = entry;
                    lastIncluded = false;
                    continue;
                }
                last = entry;
                lastIncluded = true;
                list.Add(entry);
            }

            return list;
        }
    }

    public string Export(string destinationPath, string? levelFilter = null)
    {
        var lines = Read(levelFilter).Select(e => $"{e.TimeUtc:yyyy-MM-dd HH:mm:ss}\t{e.Level}\t{e.Message}");
        File.WriteAllLines(destinationPath, lines);
        return destinationPath;
    }
}
