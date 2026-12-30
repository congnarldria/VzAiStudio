namespace VzAiStudio.Core.Services.Export;

/// <summary>資料集切分結果。</summary>
public sealed class DatasetSplitResult<T>
{
    public List<T> Train { get; init; } = [];
    public List<T> Val { get; init; } = [];
    public List<T> Test { get; init; } = [];
}

/// <summary>
/// 確定性資料集切分器：先依穩定鍵值排序，再以固定種子洗牌，確保同種子在不同機器與次數下切分完全一致。
/// </summary>
public static class DatasetSplitter
{
    /// <summary>
    /// 將項目依訓練／驗證／測試比例切分。
    /// <paramref name="testRatio"/> 為 0 時，Test 清單為空，剩餘全部歸入 Val。
    /// </summary>
    public static DatasetSplitResult<T> Split<T>(
        IEnumerable<T> items,
        Func<T, string> stableKeySelector,
        double trainRatio = 0.8,
        double testRatio = 0.0,
        int seed = 42)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(stableKeySelector);

        if (double.IsNaN(trainRatio) || trainRatio <= 0 || trainRatio >= 1)
            throw new ArgumentOutOfRangeException(nameof(trainRatio), "訓練集比例必須介於 0 與 1 之間（不含端點）。");
        if (double.IsNaN(testRatio) || testRatio < 0 || testRatio >= 1)
            throw new ArgumentOutOfRangeException(nameof(testRatio), "測試集比例必須介於 0（含）與 1（不含）之間。");
        if (trainRatio + testRatio >= 1.0)
            throw new ArgumentException("訓練集比例與測試集比例總和必須小於 1.0，以保留驗證集。");

        var list = items
            .OrderBy(stableKeySelector, StringComparer.Ordinal)
            .ToList();

        int n = list.Count;
        if (n == 0)
            return new DatasetSplitResult<T>();
        if (n == 1)
            return new DatasetSplitResult<T> { Train = list };

        // 固定演算法（SplitMix64）進行 Fisher-Yates 洗牌，避免不同 .NET 版本 Random 實作差異
        ulong state = unchecked((ulong)seed);
        for (int i = n - 1; i > 0; i--)
        {
            int j = (int)(NextUInt64(ref state) % (ulong)(i + 1));
            (list[i], list[j]) = (list[j], list[i]);
        }

        int trainCount = (int)Math.Round(n * trainRatio, MidpointRounding.AwayFromZero);
        int testCount = testRatio > 0 ? (int)Math.Round(n * testRatio, MidpointRounding.AwayFromZero) : 0;

        // 至少保留 1 張訓練與 1 張驗證（當總數 >= 2）
        if (trainCount < 1) trainCount = 1;
        if (testRatio > 0 && n >= 3 && testCount < 1) testCount = 1;

        while (trainCount + testCount >= n)
        {
            if (testCount > 0 && (testCount > 1 || n < 3))
                testCount--;
            else if (trainCount > 1)
                trainCount--;
            else
                break;
        }

        int valCount = n - trainCount - testCount;

        return new DatasetSplitResult<T>
        {
            Train = list.GetRange(0, trainCount),
            Val = list.GetRange(trainCount, valCount),
            Test = testCount > 0 ? list.GetRange(trainCount + valCount, testCount) : []
        };
    }

    private static ulong NextUInt64(ref ulong state)
    {
        ulong z = state += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}
