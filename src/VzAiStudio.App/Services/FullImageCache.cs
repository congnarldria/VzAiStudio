using System.IO;
using System.Windows.Media.Imaging;
using VzAiStudio.Core.Gallery;

namespace VzAiStudio.App.Services;

/// <summary>
/// 主畫布大圖記憶體快取。每張圖各自保存 Gray8、Bgr24 或帶 alpha 的格式。
/// 移除項目或清空時只放下快取自己的參考；仍被畫面或訓練租用時，要等最後一個租約釋放才解除對應。
/// </summary>
public sealed class FullImageCache
{
    public const long DefaultBudgetBytes = 256L * 1024 * 1024;

    private readonly Dictionary<string, LinkedListNode<Entry>> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<Entry> _order = new();
    private readonly HashSet<CachedFullImage> _live = new();
    private long _budgetBytes;
    private readonly object _gate = new();
    private long _usedBytes;

    public FullImageCache(long budgetBytes = DefaultBudgetBytes)
    {
        _budgetBytes = Math.Max(8L * 1024 * 1024, budgetBytes);
    }

    /// <summary>調整快取上限。常駐預載期間用記憶體政策算出的預算，關閉功能後回到預設 LRU。</summary>
    public void SetBudgetBytes(long budgetBytes)
    {
        lock (_gate)
        {
            _budgetBytes = Math.Max(8L * 1024 * 1024, budgetBytes);
            TrimUnlocked();
        }
    }

    public long BudgetBytes
    {
        get { lock (_gate) return _budgetBytes; }
    }

    public bool Contains(string filePath)
    {
        var key = Normalize(filePath);
        if (!TryReadStamp(filePath, out long ticks, out long size))
        {
            Remove(filePath);
            return false;
        }

        lock (_gate)
        {
            if (!_map.TryGetValue(key, out var node))
                return false;
            if (node.Value.LastWriteUtcTicks == ticks && node.Value.FileSizeBytes == size)
                return true;
        }

        Remove(filePath);
        return false;
    }

    /// <summary>取得使用權。呼叫端用完必須 Dispose。檔案已變動時視為未命中。</summary>
    public bool TryAcquire(string filePath, out PixelLease lease)
    {
        var key = Normalize(filePath);
        if (!TryReadStamp(filePath, out long ticks, out long size))
        {
            Remove(filePath);
            lease = null!;
            return false;
        }

        lock (_gate)
        {
            if (_map.TryGetValue(key, out var node))
            {
                if (node.Value.LastWriteUtcTicks != ticks || node.Value.FileSizeBytes != size)
                {
                    DropUnlocked(node);
                }
                else
                {
                    _order.Remove(node);
                    _order.AddFirst(node);
                    lease = node.Value.Image.Acquire();
                    return true;
                }
            }
        }

        lease = null!;
        return false;
    }

    /// <summary>相容舊呼叫：命中時回傳凍結點陣圖。顯示端仍應改用 TryAcquire，以免關專案後繼續使用已釋放區段。</summary>
    public bool TryGet(string filePath, out BitmapSource bitmap)
    {
        if (TryAcquire(filePath, out var lease))
        {
            bitmap = lease.Bitmap;
            // 舊呼叫端沒有租約物件。快取項目仍在時，擁有者參考會保住區段。
            // 這裡立刻釋放這次額外參考，避免每次 TryGet 都增加計數。
            lease.Dispose();
            return true;
        }

        bitmap = null!;
        return false;
    }

    public bool TryGetInfo(string filePath, out string pixelFormatName, out int channels, out int stride, out long bytes)
    {
        pixelFormatName = "";
        channels = 0;
        stride = 0;
        bytes = 0;
        if (!TryAcquire(filePath, out var lease))
            return false;
        using (lease)
        {
            pixelFormatName = lease.PixelFormatName;
            channels = lease.Channels;
            stride = lease.Stride;
            bytes = lease.ByteLength;
            return true;
        }
    }

    public void Remove(string filePath)
    {
        var key = Normalize(filePath);
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var node))
                DropUnlocked(node);
        }
    }

    public void Adopt(string filePath, CachedFullImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var key = Normalize(filePath);
        TryReadStamp(filePath, out long ticks, out long size);
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var existing))
                DropUnlocked(existing);

            var node = new LinkedListNode<Entry>(new Entry(key, image, image.ByteLength, ticks, size));
            _order.AddFirst(node);
            _map[key] = node;
            _live.Add(image);
            _usedBytes += image.ByteLength;
            TrimUnlocked();
        }
    }

    public void Set(string filePath, BitmapSource bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        Adopt(filePath, CachedFullImage.FromFallback(filePath, bitmap.IsFrozen ? bitmap : FreezeCopy(bitmap)));
    }

    public void Clear()
    {
        lock (_gate)
        {
            foreach (var node in _map.Values)
                node.Value.Image.ReleaseOwner();
            _map.Clear();
            _order.Clear();
            _usedBytes = 0;
            _live.RemoveWhere(image => image.SectionReleased || !image.UsesSharedSection);
        }
    }

    public int Count
    {
        get { lock (_gate) return _map.Count; }
    }

    public long UsedBytes
    {
        get { lock (_gate) return _usedBytes; }
    }

    /// <summary>仍對應中的共用區段數，含已移出快取但租約尚未釋放的項目。</summary>
    public int LiveSectionCount
    {
        get
        {
            lock (_gate)
            {
                int count = 0;
                foreach (var image in _live)
                {
                    if (image.UsesSharedSection && !image.SectionReleased)
                        count++;
                }
                return count;
            }
        }
    }

    public long LiveMappedBytes
    {
        get
        {
            lock (_gate)
            {
                long bytes = 0;
                foreach (var image in _live)
                {
                    if (image.UsesSharedSection && !image.SectionReleased)
                        bytes += image.ByteLength;
                }
                return bytes;
            }
        }
    }

    internal bool TryMapWriteForTest(string filePath)
    {
        lock (_gate)
        {
            var key = Normalize(filePath);
            return _map.TryGetValue(key, out var node) && node.Value.Image.TryMapWrite();
        }
    }

    private void DropUnlocked(LinkedListNode<Entry> node)
    {
        _usedBytes = Math.Max(0, _usedBytes - node.Value.Bytes);
        _order.Remove(node);
        _map.Remove(node.Value.Key);
        node.Value.Image.ReleaseOwner();
        if (node.Value.Image.SectionReleased || !node.Value.Image.UsesSharedSection)
            _live.Remove(node.Value.Image);
    }

    private void TrimUnlocked()
    {
        while (_usedBytes > _budgetBytes && _map.Count > 1)
        {
            var last = _order.Last;
            if (last is null)
                break;
            DropUnlocked(last);
        }
    }

    private static BitmapSource FreezeCopy(BitmapSource bitmap)
    {
        var copy = bitmap.Clone();
        copy.Freeze();
        return copy;
    }

    private static string Normalize(string filePath) => ThumbnailCacheKey.NormalizePath(filePath);

    private static bool TryReadStamp(string filePath, out long ticks, out long size)
    {
        ticks = 0;
        size = 0;
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists)
                return false;
            ticks = info.LastWriteTimeUtc.Ticks;
            size = info.Length;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private sealed record Entry(string Key, CachedFullImage Image, long Bytes, long LastWriteUtcTicks, long FileSizeBytes);
}
