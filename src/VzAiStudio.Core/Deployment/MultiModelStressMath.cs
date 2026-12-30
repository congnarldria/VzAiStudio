using System.Globalization;
using System.Text;
using RtResult = VzAiStudio.Runtime.VzInspectionResult;

namespace VzAiStudio.Core.Deployment;

/// <summary>多模型同時推論的耗時摘要，含 150 ms 目標與 1000 ms 硬性上限。</summary>
public sealed class MultiModelTimingSummary
{
    public string Name { get; init; } = "";
    public int Count { get; init; }
    public double MeanMs { get; init; }
    public double P50Ms { get; init; }
    public double P95Ms { get; init; }
    public double P99Ms { get; init; }
    public double MaxMs { get; init; }
    public int Over150Count { get; init; }
    public int Over1000Count { get; init; }
    public IReadOnlyList<MinuteMaxSample> PerMinuteMax { get; init; } = [];
}

/// <summary>某一分鐘內的最大耗時。</summary>
public sealed class MinuteMaxSample
{
    public int MinuteIndex { get; init; }
    public double MaxMs { get; init; }
    public int Count { get; init; }
}

/// <summary>單張推論結果的可比對指紋：OK/NG、個體數、缺陷框。</summary>
public sealed class StressResultFingerprint
{
    public string ImageName { get; init; } = "";
    public string Decision { get; init; } = "";
    public int InstanceCount { get; init; }
    public int DefectCount { get; init; }
    public string InstanceBoxes { get; init; } = "";
    public string DefectBoxes { get; init; } = "";
}

/// <summary>單獨跑與同時跑的單張比對。</summary>
public sealed class StressCompareRow
{
    public string Model { get; init; } = "";
    public string ImageName { get; init; } = "";
    public bool Match { get; init; }
    public string Note { get; init; } = "";
    public string SoloDecision { get; init; } = "";
    public string ConcurrentDecision { get; init; } = "";
}

/// <summary>記憶體／控制代碼趨勢上的一個取樣點。</summary>
public sealed class ResourceSample
{
    public double ElapsedSec { get; init; }
    public int ProcessId { get; init; }
    public double PrivateMb { get; init; }
    public int HandleCount { get; init; }
    public double CpuPercent { get; init; }
}

/// <summary>多模型壓力測試用的統計、指紋與執行緒策略，不依賴原生引擎即可單元測試。</summary>
public static class MultiModelStressMath
{
    public const double TargetMs = 150;
    public const double HardLimitMs = 1000;
    public const double RectTolerancePx = 1.0;

    /// <summary>計算平均、百分位、最大值、超過 150／1000 ms 次數，以及每分鐘最大值。</summary>
    public static MultiModelTimingSummary Summarize(
        string name,
        IReadOnlyList<double> samples,
        IReadOnlyList<double>? elapsedSec = null)
    {
        if (samples.Count == 0)
            return new MultiModelTimingSummary { Name = name };

        var sorted = samples.OrderBy(v => v).ToArray();
        var perMinute = new List<MinuteMaxSample>();
        if (elapsedSec is not null && elapsedSec.Count == samples.Count)
        {
            var buckets = new Dictionary<int, (double Max, int Count)>();
            for (int i = 0; i < samples.Count; i++)
            {
                int minute = Math.Max(0, (int)Math.Floor(elapsedSec[i] / 60.0));
                if (!buckets.TryGetValue(minute, out var cur))
                    cur = (0, 0);
                buckets[minute] = (Math.Max(cur.Max, samples[i]), cur.Count + 1);
            }
            foreach (var kv in buckets.OrderBy(x => x.Key))
                perMinute.Add(new MinuteMaxSample { MinuteIndex = kv.Key, MaxMs = kv.Value.Max, Count = kv.Value.Count });
        }

        return new MultiModelTimingSummary
        {
            Name = name,
            Count = sorted.Length,
            MeanMs = sorted.Average(),
            P50Ms = FlowBenchStats.Percentile(sorted, 0.50),
            P95Ms = FlowBenchStats.Percentile(sorted, 0.95),
            P99Ms = FlowBenchStats.Percentile(sorted, 0.99),
            MaxMs = sorted[^1],
            Over150Count = samples.Count(v => v > TargetMs),
            Over1000Count = samples.Count(v => v > HardLimitMs),
            PerMinuteMax = perMinute
        };
    }

    /// <summary>把推論結果收成可比對的指紋。</summary>
    public static StressResultFingerprint Fingerprint(string imageName, RtResult result)
    {
        var inst = result.Instances
            .OrderBy(i => i.Rect.Y).ThenBy(i => i.Rect.X).ThenBy(i => i.Rect.Width).ThenBy(i => i.Rect.Height)
            .Select(i => BoxText(i.Rect.X, i.Rect.Y, i.Rect.Width, i.Rect.Height));
        var def = result.Defects
            .OrderBy(d => d.Y).ThenBy(d => d.X).ThenBy(d => d.Width).ThenBy(d => d.Height)
            .Select(d => BoxText(d.X, d.Y, d.Width, d.Height) + "#" + d.ClassId);
        return new StressResultFingerprint
        {
            ImageName = imageName,
            Decision = result.IsOk ? "OK" : "NG",
            InstanceCount = result.Instances.Count,
            DefectCount = result.Defects.Count,
            InstanceBoxes = string.Join(";", inst),
            DefectBoxes = string.Join(";", def)
        };
    }

    /// <summary>比對單獨跑與同時跑的指紋。矩形容許 1 px。</summary>
    public static StressCompareRow Compare(string model, StressResultFingerprint solo, StressResultFingerprint concurrent)
    {
        string note = "";
        bool match = true;
        if (!string.Equals(solo.Decision, concurrent.Decision, StringComparison.OrdinalIgnoreCase))
        {
            match = false;
            note = "OK/NG 不一致（單獨 " + solo.Decision + "，同時 " + concurrent.Decision + "）";
        }
        else if (solo.InstanceCount != concurrent.InstanceCount)
        {
            match = false;
            note = "個體數不一致（單獨 " + solo.InstanceCount + "，同時 " + concurrent.InstanceCount + "）";
        }
        else if (solo.DefectCount != concurrent.DefectCount)
        {
            match = false;
            note = "缺陷數不一致（單獨 " + solo.DefectCount + "，同時 " + concurrent.DefectCount + "）";
        }
        else if (!BoxesClose(solo.InstanceBoxes, concurrent.InstanceBoxes))
        {
            match = false;
            note = "個體框不一致";
        }
        else if (!BoxesClose(solo.DefectBoxes, concurrent.DefectBoxes, ignoreClass: false))
        {
            match = false;
            note = "缺陷框不一致";
        }

        return new StressCompareRow
        {
            Model = model,
            ImageName = solo.ImageName,
            Match = match,
            Note = note,
            SoloDecision = solo.Decision,
            ConcurrentDecision = concurrent.Decision
        };
    }

    /// <summary>
    /// 解析執行緒策略。
    /// auto：依本行程目前 CPU 模型數分配；
    /// cpushare：即使模型在不同行程，也依「整機同時模型數」分配；
    /// 固定 N：每個模型 N 條 intra-op。
    /// 回傳 0 表示交給 CpuShare 自動計算。
    /// </summary>
    public static int ResolveFixedThreads(string strategy, int physicalCores, int shareModels)
    {
        if (string.Equals(strategy, "auto", StringComparison.OrdinalIgnoreCase))
            return 0;
        if (string.Equals(strategy, "cpushare", StringComparison.OrdinalIgnoreCase))
            return 0;
        if (int.TryParse(strategy, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n > 0)
            return Math.Min(n, 256);
        throw new ArgumentException("執行緒策略只能是 auto、cpushare 或正整數。");
    }

    /// <summary>cpushare 在跨行程時應告知每個行程的整機模型數；auto 則只看本行程。</summary>
    public static int ShareModelCount(string strategy, string isolation, int slotCount)
    {
        int slots = Math.Max(1, slotCount);
        if (string.Equals(strategy, "cpushare", StringComparison.OrdinalIgnoreCase))
            return slots;
        if (string.Equals(isolation, "inproc", StringComparison.OrdinalIgnoreCase))
            return slots;
        return 1;
    }

    /// <summary>
    /// 若後半段平均私有記憶體比前半段高出門檻，且幾乎單調上升，視為可能外洩。
    /// </summary>
    public static bool LooksLikeLeak(IReadOnlyList<double> privateMb, double minRiseMb = 64)
    {
        if (privateMb.Count < 6)
            return false;
        int mid = privateMb.Count / 2;
        double first = privateMb.Take(mid).Average();
        double last = privateMb.Skip(mid).Average();
        if (last - first < minRiseMb)
            return false;
        int rises = 0;
        for (int i = 1; i < privateMb.Count; i++)
        {
            if (privateMb[i] + 0.5 >= privateMb[i - 1])
                rises++;
        }
        return rises >= (privateMb.Count - 1) * 0.7;
    }

    public static string FormatSummary(MultiModelTimingSummary s)
    {
        var sb = new StringBuilder();
        sb.Append(s.Name);
        sb.Append("：樣本 ").Append(s.Count);
        sb.Append("，平均 ").Append(Fmt(s.MeanMs)).Append(" ms");
        sb.Append("，P50 ").Append(Fmt(s.P50Ms)).Append(" ms");
        sb.Append("，P95 ").Append(Fmt(s.P95Ms)).Append(" ms");
        sb.Append("，P99 ").Append(Fmt(s.P99Ms)).Append(" ms");
        sb.Append("，最大 ").Append(Fmt(s.MaxMs)).Append(" ms");
        sb.Append("，超過 150 ms ").Append(s.Over150Count).Append(" 次");
        sb.Append("，超過 1000 ms ").Append(s.Over1000Count).Append(" 次");
        return sb.ToString();
    }

    private static string BoxText(int x, int y, int w, int h) =>
        x.ToString(CultureInfo.InvariantCulture) + "," +
        y.ToString(CultureInfo.InvariantCulture) + "," +
        w.ToString(CultureInfo.InvariantCulture) + "," +
        h.ToString(CultureInfo.InvariantCulture);

    private static bool BoxesClose(string a, string b, bool ignoreClass = true)
    {
        var left = SplitBoxes(a);
        var right = SplitBoxes(b);
        if (left.Count != right.Count)
            return false;
        for (int i = 0; i < left.Count; i++)
        {
            if (!ignoreClass && left[i].Cls != right[i].Cls)
                return false;
            if (Math.Abs(left[i].X - right[i].X) > RectTolerancePx) return false;
            if (Math.Abs(left[i].Y - right[i].Y) > RectTolerancePx) return false;
            if (Math.Abs(left[i].W - right[i].W) > RectTolerancePx) return false;
            if (Math.Abs(left[i].H - right[i].H) > RectTolerancePx) return false;
        }
        return true;
    }

    private static List<(int X, int Y, int W, int H, int Cls)> SplitBoxes(string text)
    {
        var list = new List<(int, int, int, int, int)>();
        if (string.IsNullOrWhiteSpace(text))
            return list;
        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string box = part;
            int cls = 0;
            int hash = part.IndexOf('#');
            if (hash >= 0)
            {
                box = part[..hash];
                int.TryParse(part[(hash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out cls);
            }
            var n = box.Split(',');
            if (n.Length < 4)
                continue;
            list.Add((
                int.Parse(n[0], CultureInfo.InvariantCulture),
                int.Parse(n[1], CultureInfo.InvariantCulture),
                int.Parse(n[2], CultureInfo.InvariantCulture),
                int.Parse(n[3], CultureInfo.InvariantCulture),
                cls));
        }
        return list;
    }

    private static string Fmt(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
}
