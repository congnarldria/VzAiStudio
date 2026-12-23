namespace VzAiStudio.Core.Anomaly;

/// <summary>得分分布圖上的樣本標註狀態。</summary>
public enum ScoreLabelKind
{
    Unlabeled = 0,
    Ok = 1,
    Ng = 2
}

/// <summary>單筆影像異常得分。</summary>
public sealed class ScoreSample
{
    public string ImageId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public double Score { get; set; }
    public ScoreLabelKind Label { get; set; } = ScoreLabelKind.Unlabeled;
}

/// <summary>直方圖單一區間。</summary>
public sealed class ScoreBin
{
    public int Index { get; set; }
    public double Start { get; set; }
    public double End { get; set; }
    public int OkCount { get; set; }
    public int NgCount { get; set; }
    public int UnlabeledCount { get; set; }
    public List<string> ImageIds { get; set; } = [];
    public int Total => OkCount + NgCount + UnlabeledCount;
}

/// <summary>依目前閾值即時重算的判定統計。變更閾值不必重跑 GPU。</summary>
public sealed class ScoreEvalMetrics
{
    public double Threshold { get; set; }
    public double ScoreMax { get; set; } = 1;
    public int OkCount { get; set; }
    public int NgCount { get; set; }
    public int UnlabeledCount { get; set; }
    public int TruePositive { get; set; }
    public int FalsePositive { get; set; }
    public int TrueNegative { get; set; }
    public int FalseNegative { get; set; }
    public double Precision { get; set; }
    public double Recall { get; set; }
    public double F1 { get; set; }
    public int LabeledCount => TruePositive + FalsePositive + TrueNegative + FalseNegative;
}

/// <summary>得分分布圖完整結果。</summary>
public sealed class ScoreDistributionResult
{
    public double ScoreMax { get; set; } = 1;
    public double Threshold { get; set; }
    public List<ScoreBin> Bins { get; set; } = [];
    public ScoreEvalMetrics Metrics { get; set; } = new();
    public double SuggestedOkPercentile { get; set; }
    public double SuggestedMaxF1 { get; set; }
}

/// <summary>
/// 互動式得分分布圖引擎。OK 綠、NG 紅、未標注灰。
/// 一般模式分數上限 0..1；邏輯類缺陷模式 0..2。
/// 變更閾值只重算統計，絕不重跑 GPU。
/// </summary>
public static class ScoreDistributionEngine
{
    public const double DefaultScoreMax = 1.0;
    public const double LogicDefectScoreMax = 2.0;
    public const int DefaultBinCount = 20;

    public static double ResolveScoreMax(bool logicDefect) =>
        logicDefect ? LogicDefectScoreMax : DefaultScoreMax;

    public static ScoreDistributionResult Build(
        IReadOnlyList<ScoreSample> samples,
        double threshold,
        double scoreMax = DefaultScoreMax,
        int binCount = DefaultBinCount)
    {
        samples ??= [];
        scoreMax = scoreMax <= 0 ? DefaultScoreMax : scoreMax;
        binCount = Math.Clamp(binCount, 4, 100);
        threshold = Math.Clamp(threshold, 0, scoreMax);

        var bins = new List<ScoreBin>(binCount);
        double width = scoreMax / binCount;
        for (int i = 0; i < binCount; i++)
        {
            bins.Add(new ScoreBin
            {
                Index = i,
                Start = i * width,
                End = i == binCount - 1 ? scoreMax : (i + 1) * width
            });
        }

        foreach (var sample in samples)
        {
            double score = Math.Clamp(sample.Score, 0, scoreMax);
            int idx = Math.Min(binCount - 1, (int)Math.Floor(score / width));
            var bin = bins[idx];
            bin.ImageIds.Add(sample.ImageId);
            switch (sample.Label)
            {
                case ScoreLabelKind.Ok:
                    bin.OkCount++;
                    break;
                case ScoreLabelKind.Ng:
                    bin.NgCount++;
                    break;
                default:
                    bin.UnlabeledCount++;
                    break;
            }
        }

        return new ScoreDistributionResult
        {
            ScoreMax = scoreMax,
            Threshold = threshold,
            Bins = bins,
            Metrics = Recalculate(samples, threshold, scoreMax),
            SuggestedOkPercentile = SuggestOkPercentile(samples, 0.99, scoreMax),
            SuggestedMaxF1 = SuggestMaxF1(samples, scoreMax)
        };
    }

    /// <summary>分數 &lt; 閾值為 OK，分數 &gt;= 閾值為 NG。</summary>
    public static ScoreEvalMetrics Recalculate(
        IReadOnlyList<ScoreSample> samples,
        double threshold,
        double scoreMax = DefaultScoreMax)
    {
        samples ??= [];
        scoreMax = scoreMax <= 0 ? DefaultScoreMax : scoreMax;
        threshold = Math.Clamp(threshold, 0, scoreMax);
        var m = new ScoreEvalMetrics { Threshold = threshold, ScoreMax = scoreMax };
        foreach (var sample in samples)
        {
            bool predNg = sample.Score >= threshold;
            if (predNg) m.NgCount++;
            else m.OkCount++;
            if (sample.Label == ScoreLabelKind.Unlabeled)
            {
                m.UnlabeledCount++;
                continue;
            }

            bool actualNg = sample.Label == ScoreLabelKind.Ng;
            if (actualNg && predNg) m.TruePositive++;
            else if (!actualNg && predNg) m.FalsePositive++;
            else if (!actualNg && !predNg) m.TrueNegative++;
            else m.FalseNegative++;
        }

        m.Precision = m.TruePositive + m.FalsePositive == 0 ? 0 : (double)m.TruePositive / (m.TruePositive + m.FalsePositive);
        m.Recall = m.TruePositive + m.FalseNegative == 0 ? 0 : (double)m.TruePositive / (m.TruePositive + m.FalseNegative);
        m.F1 = m.Precision + m.Recall <= 0 ? 0 : 2 * m.Precision * m.Recall / (m.Precision + m.Recall);
        return m;
    }

    public static double SuggestOkPercentile(IReadOnlyList<ScoreSample> samples, double percentile = 0.99, double scoreMax = DefaultScoreMax)
    {
        var ok = (samples ?? []).Where(s => s.Label == ScoreLabelKind.Ok).Select(s => s.Score).OrderBy(x => x).ToList();
        if (ok.Count == 0)
        {
            var all = (samples ?? []).Select(s => s.Score).OrderBy(x => x).ToList();
            if (all.Count == 0) return Math.Min(0.5, scoreMax);
            int i = Math.Clamp((int)Math.Ceiling(percentile * all.Count) - 1, 0, all.Count - 1);
            return Math.Clamp(all[i], 0, scoreMax);
        }

        int idx = Math.Clamp((int)Math.Ceiling(percentile * ok.Count) - 1, 0, ok.Count - 1);
        return Math.Clamp(ok[idx], 0, scoreMax);
    }

    public static double SuggestMaxF1(IReadOnlyList<ScoreSample> samples, double scoreMax = DefaultScoreMax)
    {
        samples ??= [];
        var labeled = samples.Where(s => s.Label != ScoreLabelKind.Unlabeled).ToList();
        if (labeled.Count == 0)
            return SuggestOkPercentile(samples, 0.99, scoreMax);

        var candidates = labeled.Select(s => s.Score).Distinct().OrderBy(x => x).ToList();
        if (candidates.Count == 0)
            return SuggestOkPercentile(samples, 0.99, scoreMax);

        double bestT = candidates[0];
        double bestF1 = -1;
        foreach (var t in candidates)
        {
            var m = Recalculate(labeled, t, scoreMax);
            if (m.F1 > bestF1 + 1e-12 || (Math.Abs(m.F1 - bestF1) < 1e-12 && t < bestT))
            {
                bestF1 = m.F1;
                bestT = t;
            }
        }

        return Math.Clamp(bestT, 0, scoreMax);
    }

    public static IReadOnlyList<string> ImagesInBin(ScoreDistributionResult result, int binIndex)
    {
        if (result?.Bins is null || binIndex < 0 || binIndex >= result.Bins.Count)
            return [];
        return result.Bins[binIndex].ImageIds;
    }
}
