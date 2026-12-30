namespace VzAiStudio.Core.Gallery;

/// <summary>
/// 固定容量的最近最少使用快取。超過容量時淘汰最久沒被讀寫的項目。
/// </summary>
public sealed class LruCache<TKey, TValue> where TKey : notnull
{
    private readonly int _capacity;
    private readonly Dictionary<TKey, LinkedListNode<Entry>> _map;
    private readonly LinkedList<Entry> _order = new();
    private readonly object _gate = new();
    private readonly Action<TKey, TValue>? _onEvict;

    public LruCache(int capacity, IEqualityComparer<TKey>? comparer = null, Action<TKey, TValue>? onEvict = null)
    {
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity), "LRU 容量必須大於 0。");
        _capacity = capacity;
        _map = new Dictionary<TKey, LinkedListNode<Entry>>(comparer);
        _onEvict = onEvict;
    }

    public int Capacity => _capacity;

    public int Count
    {
        get { lock (_gate) return _map.Count; }
    }

    public bool TryGet(TKey key, out TValue value)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _order.Remove(node);
                _order.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
        }

        value = default!;
        return false;
    }

    public void Set(TKey key, TValue value)
    {
        TKey? evictedKey = default;
        TValue? evictedValue = default;
        bool evicted = false;

        lock (_gate)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                existing.Value = new Entry(key, value);
                _order.Remove(existing);
                _order.AddFirst(existing);
                return;
            }

            var node = new LinkedListNode<Entry>(new Entry(key, value));
            _order.AddFirst(node);
            _map[key] = node;

            if (_map.Count > _capacity)
            {
                var last = _order.Last!;
                _order.RemoveLast();
                _map.Remove(last.Value.Key);
                evictedKey = last.Value.Key;
                evictedValue = last.Value.Value;
                evicted = true;
            }
        }

        if (evicted)
            _onEvict?.Invoke(evictedKey!, evictedValue!);
    }

    public bool Remove(TKey key)
    {
        TValue? removed = default;
        bool found;
        lock (_gate)
        {
            found = _map.TryGetValue(key, out var node);
            if (found)
            {
                removed = node!.Value.Value;
                _order.Remove(node);
                _map.Remove(key);
            }
        }

        if (found)
            _onEvict?.Invoke(key, removed!);
        return found;
    }

    public void Clear()
    {
        List<Entry> snapshot;
        lock (_gate)
        {
            snapshot = _order.ToList();
            _order.Clear();
            _map.Clear();
        }

        if (_onEvict is null)
            return;
        foreach (var entry in snapshot)
            _onEvict(entry.Key, entry.Value);
    }

    public IReadOnlyList<TKey> SnapshotKeys()
    {
        lock (_gate)
            return _order.Select(e => e.Key).ToList();
    }

    private readonly record struct Entry(TKey Key, TValue Value);
}
