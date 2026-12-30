namespace VzAiStudio.Core.Gallery;

/// <summary>計算目前影像前後要預讀的索引，供主畫布快速上下切換。</summary>
public static class PrefetchWindow
{
    public const int DefaultRadius = 2;

    /// <summary>
    /// 回傳目前索引前後各 <paramref name="radius"/> 張的索引（不含目前這張），並夾在合法範圍內。
    /// </summary>
    public static IReadOnlyList<int> NeighborIndices(int currentIndex, int count, int radius = DefaultRadius)
    {
        if (count <= 0 || currentIndex < 0 || currentIndex >= count || radius <= 0)
            return [];

        var list = new List<int>(radius * 2);
        for (int delta = 1; delta <= radius; delta++)
        {
            int prev = currentIndex - delta;
            int next = currentIndex + delta;
            if (prev >= 0)
                list.Add(prev);
            if (next < count)
                list.Add(next);
        }

        return list;
    }

    /// <summary>可見範圍加上前後緩衝，供虛擬化清單只載入即將看到的縮圖。</summary>
    public static (int Start, int EndInclusive) VisibleRangeWithBuffer(
        int firstVisible,
        int lastVisible,
        int count,
        int buffer)
    {
        if (count <= 0)
            return (0, -1);

        int start = Math.Max(0, firstVisible - Math.Max(0, buffer));
        int end = Math.Min(count - 1, lastVisible + Math.Max(0, buffer));
        if (end < start)
            return (0, -1);
        return (start, end);
    }
}
