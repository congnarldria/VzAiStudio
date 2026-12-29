using System.Collections.Concurrent;
using System.Text;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 即時記錄面板用的一筆畫面列。
/// Sequence 為 0 表示從 studio.log 載入的歷史列；大於 0 表示本行程寫入後推進記憶體緩衝區的列。
/// </summary>
public sealed class StudioLogLiveLine
{
    public long Sequence { get; init; }
    public DateTimeOffset Time { get; init; }
    public string Level { get; init; } = "資訊";
    public string Message { get; init; } = "";
    public string DisplayText { get; init; } = "";

    public static string FormatDisplay(DateTimeOffset time, string level, string message) =>
        $"{time:yyyy-MM-dd HH:mm:ss.fff}  [{level}]  {message}";
}

/// <summary>即時記錄的固定上限與開啟時載入筆數。</summary>
public static class StudioLogLiveLimits
{
    /// <summary>開啟面板時先載入的最近列數。</summary>
    public const int OpenLoadCount = 2000;

    /// <summary>畫面與記憶體來源保留的最大列數。</summary>
    public const int DisplayLineLimit = 20000;

    /// <summary>記憶體環狀緩衝區容量，需足以支撐畫面上限。</summary>
    public const int MemoryCapacity = 20000;

    /// <summary>UI 批次更新間隔（毫秒）。</summary>
    public const int UiBatchMilliseconds = 150;

    public const double DefaultPanelHeight = 200;
    public const double MinPanelHeight = 96;
    public const double MaxPanelHeight = 640;

    public static double ClampPanelHeight(double height)
    {
        if (double.IsNaN(height) || double.IsInfinity(height) || height <= 0)
            return DefaultPanelHeight;
        return Math.Clamp(height, MinPanelHeight, MaxPanelHeight);
    }
}

/// <summary>
/// 解析 studio.log 文字。例外堆疊等沒有時間戳的後續行會併回上一筆，與既有 Read() 行為一致。
/// </summary>
public static class StudioLogParser
{
    public static List<StudioLogLiveLine> ParseLines(IEnumerable<string> lines)
    {
        var list = new List<StudioLogLiveLine>();
        StudioLogLiveLine? last = null;
        foreach (var raw in lines)
        {
            var line = raw ?? "";
            var parts = line.Split('\t');
            if (parts.Length < 3)
            {
                if (last is not null)
                {
                    last = new StudioLogLiveLine
                    {
                        Sequence = last.Sequence,
                        Time = last.Time,
                        Level = last.Level,
                        Message = last.Message + Environment.NewLine + line,
                        DisplayText = StudioLogLiveLine.FormatDisplay(last.Time, last.Level, last.Message + Environment.NewLine + line)
                    };
                    list[^1] = last;
                }
                continue;
            }

            var time = DateTimeOffset.TryParse(parts[0], out var parsed) ? parsed : DateTimeOffset.Now;
            var level = parts[1];
            var message = string.Join('\t', parts.Skip(2));
            last = new StudioLogLiveLine
            {
                Sequence = 0,
                Time = time,
                Level = level,
                Message = message,
                DisplayText = StudioLogLiveLine.FormatDisplay(time, level, message)
            };
            list.Add(last);
        }

        return list;
    }

    /// <summary>
    /// 讀取 studio.log 與輪替檔（studio.log.N … studio.log.1）的最近 maxEntries 筆。
    /// 檔案不存在或讀取失敗時回傳空清單，不拋例外。
    /// </summary>
    public static List<StudioLogLiveLine> ReadRecent(string filePath, int keepFiles, int maxEntries)
    {
        if (maxEntries <= 0)
            return new List<StudioLogLiveLine>();

        var collected = new List<StudioLogLiveLine>();
        try
        {
            int archives = Math.Clamp(keepFiles, 1, 20);
            for (int i = archives; i >= 1; i--)
                AppendParsedFile(collected, filePath + "." + i);
            AppendParsedFile(collected, filePath);
        }
        catch
        {
            // 讀檔失敗時仍回傳已解析到的內容。
        }

        if (collected.Count <= maxEntries)
            return collected;
        return collected.GetRange(collected.Count - maxEntries, maxEntries);
    }

    private static void AppendParsedFile(List<StudioLogLiveLine> collected, string path)
    {
        if (!File.Exists(path))
            return;
        string[] lines;
        try
        {
            lines = File.ReadAllLines(path, Encoding.UTF8);
        }
        catch
        {
            return;
        }

        collected.AddRange(ParseLines(lines));
    }
}

/// <summary>
/// 行程內依 studio.log 路徑共用的記憶體環狀緩衝區。
/// StudioLogService 寫檔成功後推送；即時面板訂閱此處，不必輪詢檔案。
/// </summary>
public sealed class StudioLogMemoryBuffer
{
    private readonly object _gate = new();
    private readonly StudioLogLiveLine[] _ring;
    private readonly List<Action<StudioLogLiveLine>> _subscribers = new();
    private int _start;
    private int _count;
    private long _sequence;

    public StudioLogMemoryBuffer(int capacity = StudioLogLiveLimits.MemoryCapacity)
    {
        int size = capacity > 0 ? capacity : StudioLogLiveLimits.MemoryCapacity;
        _ring = new StudioLogLiveLine[size];
    }

    public int Capacity => _ring.Length;

    public long Sequence
    {
        get { lock (_gate) return _sequence; }
    }

    public int Count
    {
        get { lock (_gate) return _count; }
    }

    /// <summary>寫入一筆並通知訂閱者。回傳帶有遞增 Sequence 的列。</summary>
    public StudioLogLiveLine Publish(string level, string message, DateTimeOffset time)
    {
        StudioLogLiveLine line;
        Action<StudioLogLiveLine>[] listeners;
        lock (_gate)
        {
            _sequence++;
            var safeLevel = string.IsNullOrWhiteSpace(level) ? "資訊" : level;
            var safeMessage = message ?? "";
            line = new StudioLogLiveLine
            {
                Sequence = _sequence,
                Time = time,
                Level = safeLevel,
                Message = safeMessage,
                DisplayText = StudioLogLiveLine.FormatDisplay(time, safeLevel, safeMessage)
            };

            int index = (_start + _count) % _ring.Length;
            if (_count == _ring.Length)
            {
                _ring[_start] = line;
                _start = (_start + 1) % _ring.Length;
            }
            else
            {
                _ring[index] = line;
                _count++;
            }

            listeners = _subscribers.ToArray();
        }

        foreach (var listener in listeners)
        {
            try { listener(line); }
            catch
            {
                // 訂閱端例外不可影響寫檔或其他訂閱者。
            }
        }

        return line;
    }

    public IReadOnlyList<StudioLogLiveLine> Snapshot()
    {
        lock (_gate)
        {
            var list = new List<StudioLogLiveLine>(_count);
            for (int i = 0; i < _count; i++)
                list.Add(_ring[(_start + i) % _ring.Length]);
            return list;
        }
    }

    public IReadOnlyList<StudioLogLiveLine> SnapshotAfter(long sequence)
    {
        lock (_gate)
        {
            var list = new List<StudioLogLiveLine>();
            for (int i = 0; i < _count; i++)
            {
                var line = _ring[(_start + i) % _ring.Length];
                if (line.Sequence > sequence)
                    list.Add(line);
            }
            return list;
        }
    }

    /// <summary>訂閱後續寫入。回傳的物件 Dispose 後取消訂閱。</summary>
    public IDisposable Subscribe(Action<StudioLogLiveLine> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (_gate)
            _subscribers.Add(handler);
        return new Subscription(this, handler);
    }

    private void Unsubscribe(Action<StudioLogLiveLine> handler)
    {
        lock (_gate)
            _subscribers.Remove(handler);
    }

    private sealed class Subscription : IDisposable
    {
        private StudioLogMemoryBuffer? _owner;
        private readonly Action<StudioLogLiveLine> _handler;

        public Subscription(StudioLogMemoryBuffer owner, Action<StudioLogLiveLine> handler)
        {
            _owner = owner;
            _handler = handler;
        }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.Unsubscribe(_handler);
        }
    }
}

/// <summary>依 studio.log 完整路徑取得共用記憶體緩衝區。相同路徑的多個 StudioLogService 實例共用一份。</summary>
public static class StudioLogHub
{
    private static readonly ConcurrentDictionary<string, StudioLogMemoryBuffer> Buffers = new(StringComparer.OrdinalIgnoreCase);

    public static StudioLogMemoryBuffer ForFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var key = Path.GetFullPath(filePath);
        return Buffers.GetOrAdd(key, _ => new StudioLogMemoryBuffer());
    }
}

/// <summary>
/// 即時記錄畫面的來源列、等級篩選、關鍵字搜尋與行數上限。
/// 不含 WPF，可供單元測試直接驗證。
/// </summary>
public sealed class StudioLogLiveBuffer
{
    private readonly List<StudioLogLiveLine> _source = new();
    private readonly HashSet<string> _levels = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _displayLimit;
    private string _keyword = "";
    private bool _filterAllLevels = true;

    public StudioLogLiveBuffer(int displayLimit = StudioLogLiveLimits.DisplayLineLimit)
    {
        _displayLimit = displayLimit > 0 ? displayLimit : StudioLogLiveLimits.DisplayLineLimit;
    }

    public int DisplayLimit => _displayLimit;
    public int SourceCount => _source.Count;
    public IReadOnlyList<StudioLogLiveLine> SourceLines => _source;
    public string Keyword => _keyword;
    public bool FilterAllLevels => _filterAllLevels;

    public IReadOnlyCollection<string> SelectedLevels => _levels;

    /// <summary>以一批列取代目前畫面來源（開啟面板載入歷史時使用）。</summary>
    public void Reset(IEnumerable<StudioLogLiveLine> lines)
    {
        _source.Clear();
        if (lines is not null)
        {
            foreach (var line in lines)
            {
                if (line is not null)
                    _source.Add(line);
            }
        }

        TrimSource();
    }

    public void Append(StudioLogLiveLine line)
    {
        if (line is null)
            return;
        _source.Add(line);
        TrimSource();
    }

    public void AppendRange(IEnumerable<StudioLogLiveLine> lines)
    {
        if (lines is null)
            return;
        foreach (var line in lines)
        {
            if (line is not null)
                _source.Add(line);
        }
        TrimSource();
    }

    /// <summary>只清畫面來源，不刪 studio.log。</summary>
    public void ClearScreen() => _source.Clear();

    /// <summary>levels 為空或含「全部」時顯示所有等級。</summary>
    public void SetLevelFilter(IEnumerable<string>? levels)
    {
        _levels.Clear();
        _filterAllLevels = true;
        if (levels is null)
            return;

        foreach (var level in levels)
        {
            if (string.IsNullOrWhiteSpace(level))
                continue;
            if (string.Equals(level, "全部", StringComparison.OrdinalIgnoreCase))
            {
                _levels.Clear();
                _filterAllLevels = true;
                return;
            }

            _levels.Add(level.Trim());
            _filterAllLevels = false;
        }
    }

    public void SetKeyword(string? keyword) =>
        _keyword = keyword?.Trim() ?? "";

    public List<StudioLogLiveLine> GetVisibleLines()
    {
        var visible = new List<StudioLogLiveLine>();
        foreach (var line in _source)
        {
            if (Matches(line))
                visible.Add(line);
        }

        if (visible.Count <= _displayLimit)
            return visible;
        return visible.GetRange(visible.Count - _displayLimit, _displayLimit);
    }

    public bool Matches(StudioLogLiveLine line)
    {
        if (line is null)
            return false;
        if (!_filterAllLevels && !_levels.Contains(line.Level))
            return false;
        if (_keyword.Length == 0)
            return true;
        return ContainsIgnoreCase(line.DisplayText, _keyword)
            || ContainsIgnoreCase(line.Message, _keyword)
            || ContainsIgnoreCase(line.Level, _keyword);
    }

    public static string FormatCopyText(IEnumerable<StudioLogLiveLine> lines)
    {
        if (lines is null)
            return "";
        return string.Join(Environment.NewLine, lines.Where(l => l is not null).Select(l => l.DisplayText));
    }

    private void TrimSource()
    {
        int extra = _source.Count - _displayLimit;
        if (extra > 0)
            _source.RemoveRange(0, extra);
    }

    private static bool ContainsIgnoreCase(string? text, string keyword) =>
        !string.IsNullOrEmpty(text) && text.Contains(keyword, StringComparison.OrdinalIgnoreCase);
}
