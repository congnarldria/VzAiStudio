using System.Windows.Media.Imaging;
using VzAiStudio.Core.Gallery;

namespace VzAiStudio.App.Services;

/// <summary>
/// 主畫布大圖記憶體 LRU。以估計位元組限制總量，讓上下鍵切換時可直接取用已預讀的圖。
/// </summary>
public sealed class FullImageCache
{
    public const long DefaultBudgetBytes = 256L * 1024 * 1024;

    private readonly Dictionary<string, LinkedListNode<Entry>> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<Entry> _order = new();
    private readonly long _budgetBytes;
    private readonly object _gate = new();
    private long _usedBytes;

    public FullImageCache(long budgetBytes = DefaultBudgetBytes)
    {
        _budgetBytes = Math.Max(8L * 1024 * 1024, budgetBytes);
    }

    public bool TryGet(string filePath, out BitmapSource bitmap)
    {
        var key = Normalize(filePath);
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _order.Remove(node);
                _order.AddFirst(node);
                bitmap = node.Value.Bitmap;
                return true;
            }
        }

        bitmap = null!;
        return false;
    }

    public void Set(string filePath, BitmapSource bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        var key = Normalize(filePath);
        long bytes = EstimateBytes(bitmap);
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                _usedBytes = Math.Max(0, _usedBytes - existing.Value.Bytes);
                _order.Remove(existing);
                _map.Remove(key);
            }

            var node = new LinkedListNode<Entry>(new Entry(key, bitmap, bytes));
            _order.AddFirst(node);
            _map[key] = node;
            _usedBytes += bytes;
            TrimUnlocked();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _map.Clear();
            _order.Clear();
            _usedBytes = 0;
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

    private void TrimUnlocked()
    {
        while (_usedBytes > _budgetBytes && _map.Count > 1)
        {
            var last = _order.Last;
            if (last is null)
                break;
            _order.RemoveLast();
            _map.Remove(last.Value.Key);
            _usedBytes = Math.Max(0, _usedBytes - last.Value.Bytes);
        }
    }

    private static long EstimateBytes(BitmapSource bitmap)
    {
        int bpp = Math.Max(1, bitmap.Format.BitsPerPixel);
        return (long)bitmap.PixelWidth * bitmap.PixelHeight * ((bpp + 7) / 8);
    }

    private static string Normalize(string filePath) => ThumbnailCacheKey.NormalizePath(filePath);

    private sealed record Entry(string Key, BitmapSource Bitmap, long Bytes);
}
