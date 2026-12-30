namespace VzAiStudio.Core.Gallery;

/// <summary>縮圖與大圖載入統計。寫入 studio.log 時會節流，避免每張都寫一筆。</summary>
public sealed class GalleryLoadStats
{
    private readonly object _gate = new();
    private long _memoryHits;
    private long _diskHits;
    private long _misses;
    private long _cancels;
    private long _decodeCount;
    private double _decodeMsTotal;
    private DateTime _lastLogUtc = DateTime.MinValue;

    public void RecordMemoryHit() { lock (_gate) _memoryHits++; }
    public void RecordDiskHit() { lock (_gate) _diskHits++; }
    public void RecordMiss() { lock (_gate) _misses++; }
    public void RecordCancel() { lock (_gate) _cancels++; }

    public void RecordDecode(double milliseconds)
    {
        lock (_gate)
        {
            _decodeCount++;
            _decodeMsTotal += Math.Max(0, milliseconds);
        }
    }

    public GalleryLoadStatsSnapshot Snapshot()
    {
        lock (_gate)
        {
            long hits = _memoryHits + _diskHits;
            long total = hits + _misses;
            return new GalleryLoadStatsSnapshot(
                _memoryHits,
                _diskHits,
                _misses,
                _cancels,
                _decodeCount,
                _decodeCount == 0 ? 0 : _decodeMsTotal / _decodeCount,
                total == 0 ? 0 : hits / (double)total);
        }
    }

    /// <summary>距離上次寫入超過間隔，或累積次數達到門檻時回傳摘要文字。</summary>
    public string? TryBuildLogLine(TimeSpan minInterval, int minEvents = 20)
    {
        lock (_gate)
        {
            long events = _memoryHits + _diskHits + _misses + _cancels;
            if (events == 0)
                return null;
            if (events < minEvents && DateTime.UtcNow - _lastLogUtc < minInterval)
                return null;
            if (DateTime.UtcNow - _lastLogUtc < minInterval && events < minEvents * 4)
                return null;

            _lastLogUtc = DateTime.UtcNow;
            var snap = SnapshotUnlocked();
            return
                $"圖庫載入摘要：記憶體命中 {snap.MemoryHits}、磁碟命中 {snap.DiskHits}、未命中 {snap.Misses}、取消 {snap.Cancels}、" +
                $"命中率 {snap.HitRate:P0}、平均解碼 {snap.AverageDecodeMs:F1} ms（{snap.DecodeCount} 次）。";
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _memoryHits = _diskHits = _misses = _cancels = _decodeCount = 0;
            _decodeMsTotal = 0;
        }
    }

    private GalleryLoadStatsSnapshot SnapshotUnlocked()
    {
        long hits = _memoryHits + _diskHits;
        long total = hits + _misses;
        return new GalleryLoadStatsSnapshot(
            _memoryHits,
            _diskHits,
            _misses,
            _cancels,
            _decodeCount,
            _decodeCount == 0 ? 0 : _decodeMsTotal / _decodeCount,
            total == 0 ? 0 : hits / (double)total);
    }
}

public readonly record struct GalleryLoadStatsSnapshot(
    long MemoryHits,
    long DiskHits,
    long Misses,
    long Cancels,
    long DecodeCount,
    double AverageDecodeMs,
    double HitRate);
