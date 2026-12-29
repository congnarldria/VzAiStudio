namespace VzAiStudio.Core.Deployment;

/// <summary>一組耗時樣本的平均、P50、P95。</summary>
public sealed class FlowTimingStats
{
    public string Name { get; init; } = "";
    public int Count { get; init; }
    public double MeanMs { get; init; }
    public double P50Ms { get; init; }
    public double P95Ms { get; init; }
}

/// <summary>bench 用的百分位統計，不含暖機樣本。</summary>
public static class FlowBenchStats
{
    public static FlowTimingStats Compute(string name, IReadOnlyList<double> samples)
    {
        if (samples.Count == 0)
            return new FlowTimingStats { Name = name };
        var sorted = samples.OrderBy(v => v).ToArray();
        return new FlowTimingStats
        {
            Name = name,
            Count = sorted.Length,
            MeanMs = sorted.Average(),
            P50Ms = Percentile(sorted, 0.50),
            P95Ms = Percentile(sorted, 0.95)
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
