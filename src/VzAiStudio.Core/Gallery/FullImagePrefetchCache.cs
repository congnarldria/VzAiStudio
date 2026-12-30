namespace VzAiStudio.Core.Gallery;

/// <summary>
/// 不依賴 WPF 的大圖預讀快取。測試用來驗證命中與前後預讀，不必解碼真正點陣圖。
/// </summary>
public sealed class FullImagePrefetchCache
{
    private readonly LruCache<string, byte[]> _cache;

    public FullImagePrefetchCache(int capacity = 8)
    {
        _cache = new LruCache<string, byte[]>(capacity, StringComparer.OrdinalIgnoreCase);
    }

    public int DecodeCount { get; private set; }

    public bool TryGet(string key, out byte[] payload) => _cache.TryGet(key, out payload!);

    public void Set(string key, byte[] payload) => _cache.Set(key, payload);

    /// <summary>若快取沒有就呼叫 loader 解碼並放入。回傳是否命中既有快取。</summary>
    public bool GetOrLoad(string key, Func<byte[]> loader, out byte[] payload)
    {
        if (_cache.TryGet(key, out payload!))
            return true;

        payload = loader();
        DecodeCount++;
        _cache.Set(key, payload);
        return false;
    }

    /// <summary>預讀指定索引前後鄰居。已在快取中的項目不會再解碼。</summary>
    public int PrefetchNeighbors(
        IReadOnlyList<string> keys,
        int currentIndex,
        Func<string, byte[]> loader,
        int radius = PrefetchWindow.DefaultRadius)
    {
        int loaded = 0;
        foreach (int index in PrefetchWindow.NeighborIndices(currentIndex, keys.Count, radius))
        {
            var key = keys[index];
            if (_cache.TryGet(key, out _))
                continue;
            _cache.Set(key, loader(key));
            DecodeCount++;
            loaded++;
        }

        return loaded;
    }
}
