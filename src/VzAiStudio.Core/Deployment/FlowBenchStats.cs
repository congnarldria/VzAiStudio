namespace VzAiStudio.Core.Deployment;

/// <summary>一組耗時樣本的平均與百分位。</summary>
public sealed class FlowTimingStats
{
    public string Name { get; init; } = "";
    public int Count { get; init; }
    public double MeanMs { get; init; }
    public double P50Ms { get; init; }
    public double P95Ms { get; init; }
    public double P99Ms { get; init; }
    public double P999Ms { get; init; }
    public double MaxMs { get; init; }
    public int OverThresholdCount { get; init; }
    public double ThresholdMs { get; init; }
}

/// <summary>第一次與之後分開的尾部統計。</summary>
public sealed class FlowBenchSplitStats
{
    public FlowTimingStats First { get; init; } = new();
    public FlowTimingStats Rest { get; init; } = new();
    public FlowTimingStats All { get; init; } = new();
}

/// <summary>bench 用的百分位統計，不含暖機樣本。</summary>
public static class FlowBenchStats
{
    public static FlowTimingStats Compute(string name, IReadOnlyList<double> samples, double thresholdMs = 1000)
    {
        if (samples.Count == 0)
            return new FlowTimingStats { Name = name, ThresholdMs = thresholdMs };
        var sorted = samples.OrderBy(v => v).ToArray();
        return new FlowTimingStats
        {
            Name = name,
            Count = sorted.Length,
            MeanMs = sorted.Average(),
            P50Ms = Percentile(sorted, 0.50),
            P95Ms = Percentile(sorted, 0.95),
            P99Ms = Percentile(sorted, 0.99),
            P999Ms = Percentile(sorted, 0.999),
            MaxMs = sorted[^1],
            OverThresholdCount = samples.Count(v => v > thresholdMs),
            ThresholdMs = thresholdMs
        };
    }

    /// <summary>把第一次與之後分開統計，方便看出冷啟動是否還留在量測樣本裡。</summary>
    public static FlowBenchSplitStats ComputeSplit(string name, IReadOnlyList<double> samples, double thresholdMs = 1000)
    {
        if (samples.Count == 0)
            return new FlowBenchSplitStats { All = Compute(name, samples, thresholdMs) };
        var first = new[] { samples[0] };
        var rest = samples.Skip(1).ToList();
        return new FlowBenchSplitStats
        {
            First = Compute(name + "／第一次", first, thresholdMs),
            Rest = Compute(name + "／之後", rest, thresholdMs),
            All = Compute(name, samples, thresholdMs)
        };
    }

    public static double Percentile(IReadOnlyList<double> sortedAscending, double p)
    {
        if (sortedAscending.Count == 0) return 0;
        if (sortedAscending.Count == 1) return sortedAscending[0];
        double idx = Math.Clamp(p, 0, 1) * (sortedAscending.Count - 1);
        int lo = (int)Math.Floor(idx);
        int hi = Math.Min(sortedAscending.Count - 1, lo + 1);
        double t = idx - lo;
        return sortedAscending[lo] * (1 - t) + sortedAscending[hi] * t;
    }
}
