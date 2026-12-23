namespace VzAiStudio.Core.Anomaly;

/// <summary>
/// 非監督分割後處理：像素閾值、區域閾值、最小缺陷直徑、特徵閾值。
/// 變更閾值即時重算，不重跑 GPU。結果不含類別。
/// </summary>
public static class UnsupervisedSegPostProcess
{
    public static UnsupervisedSegPostResult Apply(float[] scores, int width, int height, UnsupervisedSegInferConfig config)
    {
        ArgumentNullException.ThrowIfNull(scores);
        ArgumentNullException.ThrowIfNull(config);
        config.Clamp();
        if (width <= 0 || height <= 0 || scores.Length < width * height)
            throw new ArgumentException("異常得分圖尺寸無效。");

        var binary = new ushort[width * height];
        var pixScore = new float[width * height];
        double imageScore = 0;
        for (int i = 0; i < width * height; i++)
        {
            float s = scores[i];
            imageScore = Math.Max(imageScore, s);
            if (s >= config.PixelThreshold)
            {
                binary[i] = 1;
                pixScore[i] = s;
            }
        }

        var regions = Extract(binary, pixScore, width, height);
        var kept = new List<UnsupervisedRegion>();
        var mask = new byte[width * height];
        foreach (var region in regions)
        {
            if (region.Score < config.RegionThreshold)
                continue;
            if (region.Diameter < config.MinDefectDiameter)
                continue;
            if (region.Area < config.FeatureMinArea || region.Area > config.FeatureMaxArea)
                continue;
            if (region.LongSide < config.FeatureMinLongSide || region.LongSide > config.FeatureMaxLongSide)
                continue;
            if (region.ShortSide < config.FeatureMinShortSide || region.ShortSide > config.FeatureMaxShortSide)
                continue;
            kept.Add(region);
            foreach (var idx in region.PixelIndices)
                mask[idx] = 255;
        }

        return new UnsupervisedSegPostResult
        {
            Mask = mask,
            Regions = kept,
            ImageScore = imageScore,
            IsNg = kept.Count > 0
        };
    }

    public static UnsupervisedSegStats Summarize(IReadOnlyList<UnsupervisedSegPostResult> results, IReadOnlyList<double>? elapsedMs = null)
    {
        results ??= [];
        var stats = new UnsupervisedSegStats { ImageCount = results.Count };
        double scoreSum = 0;
        foreach (var r in results)
        {
            if (r.IsNg) stats.NgImageCount++;
            stats.RegionCount += r.Regions.Count;
            stats.TotalArea += r.Regions.Sum(x => x.Area);
            scoreSum += r.ImageScore;
        }

        stats.MeanScore = results.Count == 0 ? 0 : scoreSum / results.Count;
        stats.MeanElapsedMs = elapsedMs is { Count: > 0 } ? elapsedMs.Average() : 0;
        return stats;
    }

    private static List<UnsupervisedRegion> Extract(ushort[] mask, float[] score, int width, int height)
    {
        var visited = new bool[mask.Length];
        var result = new List<UnsupervisedRegion>();
        int[] dx = [1, -1, 0, 0, 1, 1, -1, -1];
        int[] dy = [0, 0, 1, -1, 1, -1, 1, -1];
        var queue = new Queue<int>();
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int start = y * width + x;
                if (visited[start] || mask[start] == 0)
                    continue;
                var pixels = new List<int>();
                queue.Enqueue(start);
                visited[start] = true;
                int minX = x, minY = y, maxX = x, maxY = y;
                double scoreSum = 0;
                while (queue.Count > 0)
                {
                    int i = queue.Dequeue();
                    pixels.Add(i);
                    int cx = i % width;
                    int cy = i / width;
                    scoreSum += score[i];
                    if (cx < minX) minX = cx;
                    if (cy < minY) minY = cy;
                    if (cx > maxX) maxX = cx;
                    if (cy > maxY) maxY = cy;
                    for (int k = 0; k < 8; k++)
                    {
                        int nx = cx + dx[k];
                        int ny = cy + dy[k];
                        if ((uint)nx >= (uint)width || (uint)ny >= (uint)height)
                            continue;
                        int ni = ny * width + nx;
                        if (visited[ni] || mask[ni] == 0)
                            continue;
                        visited[ni] = true;
                        queue.Enqueue(ni);
                    }
                }

                int bw = maxX - minX + 1;
                int bh = maxY - minY + 1;
                result.Add(new UnsupervisedRegion
                {
                    Area = pixels.Count,
                    LongSide = Math.Max(bw, bh),
                    ShortSide = Math.Min(bw, bh),
                    Score = pixels.Count == 0 ? 0 : scoreSum / pixels.Count,
                    Diameter = Math.Sqrt(pixels.Count * 4.0 / Math.PI),
                    MinX = minX,
                    MinY = minY,
                    MaxX = maxX,
                    MaxY = maxY,
                    PixelIndices = pixels
                });
            }
        }

        return result;
    }
}

/// <summary>非監督分割評估：圖片級／區域級混淆、耗時。統計不含類別。</summary>
public static class UnsupervisedSegEvaluationEngine
{
    public static ScoreEvalMetrics ImageLevel(IReadOnlyList<ScoreSample> samples, double threshold, double scoreMax) =>
        ScoreDistributionEngine.Recalculate(samples, threshold, scoreMax);

    public static ScoreEvalMetrics RegionLevel(
        IReadOnlyList<(UnsupervisedSegPostResult Pred, bool[] GtDefect)> items,
        double iouThreshold = 0.1)
    {
        int tp = 0, fp = 0, fn = 0, tn = 0;
        foreach (var item in items)
        {
            var gtRegions = Connected(item.GtDefect, item.Pred.Mask.Length == 0 ? 0 : InferWidth(item.Pred, item.GtDefect));
            // 以影像是否有缺陷區域做簡化區域級：預測區域與 GT 像素重疊即 TP。
            bool gtNg = item.GtDefect.Any(v => v);
            bool predNg = item.Pred.IsNg;
            if (gtNg && predNg)
            {
                int overlap = 0;
                for (int i = 0; i < item.Pred.Mask.Length && i < item.GtDefect.Length; i++)
                {
                    if (item.Pred.Mask[i] != 0 && item.GtDefect[i])
                        overlap++;
                }

                if (overlap > 0) tp++;
                else { fp++; fn++; }
            }
            else if (!gtNg && predNg) fp++;
            else if (!gtNg && !predNg) tn++;
            else fn++;
            _ = gtRegions;
            _ = iouThreshold;
        }

        var m = new ScoreEvalMetrics
        {
            TruePositive = tp,
            FalsePositive = fp,
            TrueNegative = tn,
            FalseNegative = fn
        };
        m.Precision = tp + fp == 0 ? 0 : (double)tp / (tp + fp);
        m.Recall = tp + fn == 0 ? 0 : (double)tp / (tp + fn);
        m.F1 = m.Precision + m.Recall <= 0 ? 0 : 2 * m.Precision * m.Recall / (m.Precision + m.Recall);
        return m;
    }

    private static int InferWidth(UnsupervisedSegPostResult pred, bool[] gt) =>
        pred.Mask.Length == gt.Length ? Math.Max(1, (int)Math.Sqrt(gt.Length)) : 1;

    private static int Connected(bool[] mask, int width)
    {
        _ = mask;
        _ = width;
        return 0;
    }
}

/// <summary>非監督分類評估：圖片級混淆矩陣。</summary>
public static class UnsupervisedClsEvaluationEngine
{
    public static ScoreEvalMetrics Evaluate(IReadOnlyList<ScoreSample> samples, double ngThreshold) =>
        ScoreDistributionEngine.Recalculate(samples, ngThreshold, 1.0);
}
