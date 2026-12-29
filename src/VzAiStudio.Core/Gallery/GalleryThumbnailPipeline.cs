using System.Diagnostics;
using VzAiStudio.Core.Imaging;

namespace VzAiStudio.Core.Gallery;

/// <summary>
/// 不依賴 WPF 的縮圖管線：記憶體 LRU → 磁碟快取 → 灰階 BMP 解碼。
/// App 層對 PNG／JPG 等格式會在未命中時改走 WPF 解碼，再寫回同一套快取。
/// </summary>
public sealed class GalleryThumbnailPipeline
{
    public const int DefaultMemoryCapacity = 256;

    private readonly LruCache<string, CachedThumbnail> _memory;
    private readonly DiskThumbnailCache _disk;
    private readonly GalleryLoadStats _stats;

    public GalleryThumbnailPipeline(
        DiskThumbnailCache disk,
        GalleryLoadStats? stats = null,
        int memoryCapacity = DefaultMemoryCapacity)
    {
        _disk = disk ?? throw new ArgumentNullException(nameof(disk));
        _stats = stats ?? new GalleryLoadStats();
        _memory = new LruCache<string, CachedThumbnail>(memoryCapacity, StringComparer.Ordinal);
    }

    public DiskThumbnailCache Disk => _disk;
    public GalleryLoadStats Stats => _stats;
    public LruCache<string, CachedThumbnail> Memory => _memory;

    public bool TryGetCached(ThumbnailCacheKey key, out CachedThumbnail thumbnail)
    {
        var memoryKey = MemoryKey(key);
        if (_memory.TryGet(memoryKey, out thumbnail!))
        {
            _stats.RecordMemoryHit();
            return true;
        }

        if (_disk.TryRead(key, out thumbnail!))
        {
            _memory.Set(memoryKey, thumbnail);
            _stats.RecordDiskHit();
            return true;
        }

        thumbnail = null!;
        return false;
    }

    public void Store(ThumbnailCacheKey key, CachedThumbnail thumbnail)
    {
        _memory.Set(MemoryKey(key), thumbnail);
        _disk.Write(key, thumbnail);
    }

    /// <summary>載入灰階 BMP 縮圖。其他格式請由呼叫端解碼後呼叫 <see cref="Store"/>。</summary>
    public CachedThumbnail LoadGrayBmp(string filePath, int decodePixelWidth, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = ThumbnailCacheKey.FromFile(filePath, decodePixelWidth);
        if (TryGetCached(key, out var cached))
            return cached;

        _stats.RecordMiss();
        var sw = Stopwatch.StartNew();
        var decoded = GrayBmpThumbnail.Create(filePath, decodePixelWidth, cancellationToken);
        sw.Stop();
        _stats.RecordDecode(sw.Elapsed.TotalMilliseconds);
        Store(key, decoded);
        return decoded;
    }

    public void ClearMemory() => _memory.Clear();

    public int ClearAll()
    {
        _memory.Clear();
        return _disk.Clear();
    }

    private static string MemoryKey(ThumbnailCacheKey key) =>
        key.NormalizedPath + "|" + key.LastWriteUtcTicks + "|" + key.FileSizeBytes + "|" + key.DecodePixelWidth;
}
