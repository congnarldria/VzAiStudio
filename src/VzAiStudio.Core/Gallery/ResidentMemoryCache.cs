namespace VzAiStudio.Core.Gallery;

/// <summary>
/// 以檔案路徑、修改時間與大小為鍵的記憶體快取。檔案被改寫後舊項目失效。
/// 測試用位元組內容驗證失效，不必建立 WPF 點陣圖。
/// </summary>
public sealed class ResidentMemoryCache
{
    private readonly Dictionary<string, Entry> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private long _usedBytes;

    public int Count
    {
        get { lock (_gate) return _map.Count; }
    }

    public long UsedBytes
    {
        get { lock (_gate) return _usedBytes; }
    }

    public bool TryGet(string path, long lastWriteUtcTicks, long fileSizeBytes, out byte[] payload)
    {
        var key = Normalize(path);
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var entry) &&
                entry.LastWriteUtcTicks == lastWriteUtcTicks &&
                entry.FileSizeBytes == fileSizeBytes)
            {
                payload = entry.Payload;
                return true;
            }
        }

        payload = [];
        return false;
    }

    /// <summary>檔案內容已變時移除舊項目，回傳是否真的移除。</summary>
    public bool InvalidateIfChanged(string path, long lastWriteUtcTicks, long fileSizeBytes)
    {
        var key = Normalize(path);
        lock (_gate)
        {
            if (!_map.TryGetValue(key, out var entry))
                return false;
            if (entry.LastWriteUtcTicks == lastWriteUtcTicks && entry.FileSizeBytes == fileSizeBytes)
                return false;
            RemoveUnlocked(key, entry);
            return true;
        }
    }

    public void Set(string path, long lastWriteUtcTicks, long fileSizeBytes, byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var key = Normalize(path);
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var existing))
                RemoveUnlocked(key, existing);
            _map[key] = new Entry(lastWriteUtcTicks, fileSizeBytes, payload);
            _usedBytes += payload.LongLength;
        }
    }

    public void Remove(string path)
    {
        var key = Normalize(path);
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var entry))
                RemoveUnlocked(key, entry);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _map.Clear();
            _usedBytes = 0;
        }
    }

    private void RemoveUnlocked(string key, Entry entry)
    {
        _map.Remove(key);
        _usedBytes = Math.Max(0, _usedBytes - entry.Payload.LongLength);
    }

    private static string Normalize(string path) => ThumbnailCacheKey.NormalizePath(path);

    private sealed record Entry(long LastWriteUtcTicks, long FileSizeBytes, byte[] Payload);
}
