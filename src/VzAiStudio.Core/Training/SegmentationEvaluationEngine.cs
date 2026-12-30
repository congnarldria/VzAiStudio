namespace VzAiStudio.Core.Training;

/// <summary>
/// 分割評估：綜合指標、混淆矩陣、類別概覽、耗時與「更多」表。
/// </summary>
public static partial class SegmentationEvaluationEngine
{
    public const string OkLabel = "OK";
    public const string BackgroundLabel = "背景";

    public static EvaluationReport Evaluate(
        string nodeId,
        IReadOnlyList<EvaluationImageSample> images,
        IReadOnlyDictionary<byte, string> classNames,
        ModelTimingStats? timing = null)
    {
        var report = new EvaluationReport { NodeId = nodeId, Timing = timing ?? new ModelTimingStats() };
        var train = images.Where(i => i.InTrainSet).ToList();
        var test = images.Where(i => i.InTestSet).ToList();
        var all = images.ToList();

        var trainPix = PixelStats(train);
        var testPix = PixelStats(test);
        report.Aggregate.TrainPrecision = trainPix.Precision;
        report.Aggregate.TrainRecall = trainPix.Recall;
        report.Aggregate.TestPrecision = testPix.Precision;
        report.Aggregate.TestRecall = testPix.Recall;
        report.Aggregate.TrainPrecisionAvailable = trainPix.PrecisionAvailable;
        report.Aggregate.TrainRecallAvailable = trainPix.RecallAvailable;
        report.Aggregate.TestPrecisionAvailable = testPix.PrecisionAvailable;
        report.Aggregate.TestRecallAvailable = testPix.RecallAvailable;
        report.Aggregate.TrainPrecisionUnavailableReason = trainPix.PrecisionUnavailableReason;
        report.Aggregate.TrainRecallUnavailableReason = trainPix.RecallUnavailableReason;
        report.Aggregate.TestPrecisionUnavailableReason = testPix.PrecisionUnavailableReason;
        report.Aggregate.TestRecallUnavailableReason = testPix.RecallUnavailableReason;
        report.Aggregate.ForegroundWarning = BuildForegroundWarning(all, trainPix, testPix);

        int correct = 0, wrong = 0, miss = 0, over = 0;
        foreach (var img in all)
        {
            bool gtNg = HasDefect(img.GroundTruth, img.Ignore);
            bool prNg = HasDefect(img.Prediction, img.Ignore);
            if (gtNg == prNg)
            {
                correct++;
                report.Aggregate.CorrectImageIds.Add(img.ImageId);
            }
            else
            {
                wrong++;
                report.Aggregate.WrongImageIds.Add(img.ImageId);
            }

            var match = MatchRegions(img);
            miss += match.Miss;
            over += match.Over;
            if (match.Miss > 0)
                report.Aggregate.MissImageIds.Add(img.ImageId);
            if (match.Over > 0)
                report.Aggregate.OverImageIds.Add(img.ImageId);
        }

        report.Aggregate.ImageCorrect = correct;
        report.Aggregate.ImageWrong = wrong;
        int totalImg = correct + wrong;
        report.Aggregate.ImageCorrectRatio = totalImg == 0 ? 0 : correct / (double)totalImg;
        report.Aggregate.ImageWrongRatio = totalImg == 0 ? 0 : wrong / (double)totalImg;
        report.Aggregate.RegionMiss = miss;
        report.Aggregate.RegionOver = over;

        foreach (var kv in classNames.OrderBy(k => k.Key))
        {
            var stats = ClassRegionStats(all, kv.Key);
            report.ClassOverview.Add(new ClassOverviewRow
            {
                ClassId = kv.Key,
                ClassName = kv.Value,
                MissCount = stats.Miss,
                OverCount = stats.Over,
                Precision = stats.Precision,
                Recall = stats.Recall,
                PrecisionAvailable = stats.PrecisionAvailable,
                RecallAvailable = stats.RecallAvailable,
                PrecisionUnavailableReason = stats.PrecisionAvailable ? "" : "此類別沒有預測區域，精確率無法計算",
                RecallUnavailableReason = stats.RecallAvailable ? "" : "此類別沒有標註區域，召回率無法計算"
            });
        }

        report.MoreTable.Add(BuildMore("訓練集", train));
        report.MoreTable.Add(BuildMore("測試集", test));
        report.LastMatrix = BuildConfusion(all, classNames, ConfusionScope.All, ConfusionLevel.Image, ConfusionDisplayMode.Count, null, null, null);
        return report;
    }

    public static ConfusionMatrixResult BuildConfusion(
        IReadOnlyList<EvaluationImageSample> images,
        IReadOnlyDictionary<byte, string> classNames,
        ConfusionScope scope,
        ConfusionLevel level,
        ConfusionDisplayMode display,
        string? nameQuery,
        string? imageTagId,
        string? viewTagId)
    {
        var filtered = Filter(images, scope, nameQuery, imageTagId, viewTagId);
        var labels = new List<string> { OkLabel };
        labels.AddRange(classNames.OrderBy(k => k.Key).Select(k => k.Value));

        var cells = new Dictionary<(string Gt, string Pr), ConfusionCell>();
        foreach (var gt in labels)
        {
            foreach (var pr in labels)
            {
                cells[(gt, pr)] = new ConfusionCell { GroundTruth = gt, Prediction = pr };
            }
        }

        if (level == ConfusionLevel.Image)
        {
            foreach (var img in filtered)
            {
                var gt = ImageLabel(img.GroundTruth, img.Ignore, classNames);
                var pr = ImageLabel(img.Prediction, img.Ignore, classNames);
                if (!cells.ContainsKey((gt, pr)))
                    cells[(gt, pr)] = new ConfusionCell { GroundTruth = gt, Prediction = pr };
                cells[(gt, pr)].Count++;
                cells[(gt, pr)].ImageIds.Add(img.ImageId);
            }
        }
        else
        {
            foreach (var img in filtered)
            {
                var gtRegions = RegionsOf(img.GroundTruth, img.Width, img.Height, img.Ignore);
                var prRegions = RegionsOf(img.Prediction, img.Width, img.Height, img.Ignore);
                var usedPr = new bool[prRegions.Count];
                foreach (var gt in gtRegions)
                {
                    int best = -1;
                    double bestIou = 0;
                    for (int i = 0; i < prRegions.Count; i++)
                    {
                        if (usedPr[i] || prRegions[i].ClassId != gt.ClassId)
                            continue;
                        double iou = IoU(gt, prRegions[i]);
                        if (iou > bestIou)
                        {
                            bestIou = iou;
                            best = i;
                        }
                    }

                    string gtName = classNames.TryGetValue(gt.ClassId, out var n) ? n : $"類別{gt.ClassId}";
                    if (best >= 0 && bestIou >= 0.1)
                    {
                        usedPr[best] = true;
                        string prName = classNames.TryGetValue(prRegions[best].ClassId, out var pn) ? pn : $"類別{prRegions[best].ClassId}";
                        Ensure(cells, gtName, prName).Count++;
                        Ensure(cells, gtName, prName).ImageIds.Add(img.ImageId);
                    }
                    else
                    {
                        Ensure(cells, gtName, OkLabel).Count++;
                        Ensure(cells, gtName, OkLabel).ImageIds.Add(img.ImageId);
                    }
                }

                for (int i = 0; i < prRegions.Count; i++)
                {
                    if (usedPr[i])
                        continue;
                    string prName = classNames.TryGetValue(prRegions[i].ClassId, out var pn) ? pn : $"類別{prRegions[i].ClassId}";
                    Ensure(cells, OkLabel, prName).Count++;
                    Ensure(cells, OkLabel, prName).ImageIds.Add(img.ImageId);
                }
            }
        }

        int total = Math.Max(1, cells.Values.Sum(c => c.Count));
        foreach (var cell in cells.Values)
            cell.Probability = cell.Count / (double)total;

        var labelSet = cells.Keys.SelectMany(k => new[] { k.Gt, k.Pr }).Distinct().ToList();
        foreach (var extra in labelSet)
        {
            if (!labels.Contains(extra))
                labels.Add(extra);
        }

        return new ConfusionMatrixResult
        {
            Labels = labels,
            Cells = cells.Values.ToList(),
            Level = level,
            DisplayMode = display,
            Scope = scope
        };
    }

    public static List<string> JumpList(ConfusionMatrixResult matrix, string groundTruth, string prediction)
    {
        var cell = matrix.Cells.FirstOrDefault(c => c.GroundTruth == groundTruth && c.Prediction == prediction);
        return cell?.ImageIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
    }

    public static ModelTimingStats ComputeTiming(double totalMs, IReadOnlyList<double> imageMs, IReadOnlyList<double> epochMs)
    {
        return new ModelTimingStats
        {
            TotalMs = totalMs,
            ImageAvgMs = imageMs.Count == 0 ? 0 : imageMs.Average(),
            ImageMaxMs = imageMs.Count == 0 ? 0 : imageMs.Max(),
            EpochAvgMs = epochMs.Count == 0 ? 0 : epochMs.Average(),
            EpochMaxMs = epochMs.Count == 0 ? 0 : epochMs.Max()
        };
    }

    private static IEnumerable<EvaluationImageSample> Filter(
        IReadOnlyList<EvaluationImageSample> images,
        ConfusionScope scope,
        string? nameQuery,
        string? imageTagId,
        string? viewTagId)
    {
        IEnumerable<EvaluationImageSample> q = images;
        switch (scope)
        {
            case ConfusionScope.NameSearch:
                if (!string.IsNullOrWhiteSpace(nameQuery))
                    q = q.Where(i => i.FileName.Contains(nameQuery.Trim(), StringComparison.OrdinalIgnoreCase));
                break;
            case ConfusionScope.ImageTag:
                if (!string.IsNullOrWhiteSpace(imageTagId))
                    q = q.Where(i => i.ImageTagIds.Contains(imageTagId, StringComparer.OrdinalIgnoreCase));
                break;
            case ConfusionScope.ViewTag:
                if (!string.IsNullOrWhiteSpace(viewTagId))
                    q = q.Where(i => i.ViewTagIds.Contains(viewTagId, StringComparer.OrdinalIgnoreCase));
                break;
            case ConfusionScope.TrainSet:
                q = q.Where(i => i.InTrainSet);
                break;
            case ConfusionScope.TestSet:
                q = q.Where(i => i.InTestSet);
                break;
        }

        return q;
    }

    private static ConfusionCell Ensure(Dictionary<(string Gt, string Pr), ConfusionCell> cells, string gt, string pr)
    {
        if (!cells.TryGetValue((gt, pr), out var cell))
        {
            cell = new ConfusionCell { GroundTruth = gt, Prediction = pr };
            cells[(gt, pr)] = cell;
        }

        return cell;
    }

    private static string ImageLabel(ushort[] mask, byte[]? ignore, IReadOnlyDictionary<byte, string> classNames)
    {
        var counts = new Dictionary<byte, int>();
        for (int i = 0; i < mask.Length; i++)
        {
            if (ignore is not null && i < ignore.Length && ignore[i] != 0)
                continue;
            if (mask[i] == 0)
                continue;
            counts.TryGetValue((byte)mask[i], out var n);
            counts[(byte)mask[i]] = n + 1;
        }

        if (counts.Count == 0)
            return OkLabel;
        var best = counts.OrderByDescending(k => k.Value).First().Key;
        return classNames.TryGetValue(best, out var name) ? name : $"類別{best}";
    }

    private static bool HasDefect(ushort[] mask, byte[]? ignore)
    {
        for (int i = 0; i < mask.Length; i++)
        {
            if (ignore is not null && i < ignore.Length && ignore[i] != 0)
                continue;
            if (mask[i] != 0)
                return true;
        }

        return false;
    }

    private static PixelMetricCalculator.Result PixelStats(IReadOnlyList<EvaluationImageSample> images) =>
        PixelMetricCalculator.Compute(images);

    /// <summary>標註有前景但模型幾乎沒預測出來時，回傳繁中警告。</summary>
    private static string BuildForegroundWarning(
        IReadOnlyList<EvaluationImageSample> images,
        PixelMetricCalculator.Result trainPix,
        PixelMetricCalculator.Result testPix)
    {
        long gt = 0, pred = 0;
        foreach (var img in images)
        {
            int n = Math.Min(img.GroundTruth.Length, img.Prediction.Length);
            for (int i = 0; i < n; i++)
            {
                if (img.Ignore is not null && i < img.Ignore.Length && img.Ignore[i] != 0)
                    continue;
                if (img.GroundTruth[i] != 0) gt++;
                if (img.Prediction[i] != 0) pred++;
            }
        }

        if (gt == 0)
            return "評估影像的標註沒有前景像素，請檢查標註是否正確讀入。";
        if (pred == 0)
            return "模型幾乎沒有預測出缺陷，請檢查標註。";
        if (trainPix.RecallAvailable && trainPix.Recall < 0.05)
            return "模型幾乎沒有預測出缺陷，請檢查標註。";
        if (!trainPix.RecallAvailable && testPix.RecallAvailable && testPix.Recall < 0.05)
            return "模型幾乎沒有預測出缺陷，請檢查標註。";
        return "";
    }

    private static EvaluationMoreRow BuildMore(string name, IReadOnlyList<EvaluationImageSample> images)
    {
        var pix = PixelStats(images);
        int miss = 0, over = 0, gtCount = 0, prCount = 0, matched = 0;
        foreach (var img in images)
        {
            var m = MatchRegions(img);
            miss += m.Miss;
            over += m.Over;
            gtCount += m.Gt;
            prCount += m.Pred;
            matched += m.Matched;
        }

        return new EvaluationMoreRow
        {
            SplitName = name,
            PixelRecall = pix.Recall,
            PixelPrecision = pix.Precision,
            LabeledCount = (int)Math.Min(int.MaxValue, pix.PixelCounts.Labeled),
            RecalledCount = (int)Math.Min(int.MaxValue, pix.PixelCounts.Recalled),
            PixelRecallAvailable = pix.RecallAvailable,
            PixelPrecisionAvailable = pix.PrecisionAvailable,
            PixelRecallUnavailableReason = pix.RecallUnavailableReason,
            PixelPrecisionUnavailableReason = pix.PrecisionUnavailableReason,
            RegionPrecisionAvailable = prCount > 0,
            RegionRecallAvailable = gtCount > 0,
            RegionPrecision = prCount == 0 ? 0 : matched / (double)prCount,
            RegionRecall = gtCount == 0 ? 0 : matched / (double)gtCount,
            RegionPrecisionUnavailableReason = prCount == 0 ? "沒有預測出任何區域，區域精確率無法計算" : "",
            RegionRecallUnavailableReason = gtCount == 0 ? "標註中沒有前景區域，區域召回率無法計算" : ""
        };
    }

    private static (int Miss, int Over, int Gt, int Pred, int Matched) MatchRegions(EvaluationImageSample img)
    {
        var gt = RegionsOf(img.GroundTruth, img.Width, img.Height, img.Ignore);
        var pr = RegionsOf(img.Prediction, img.Width, img.Height, img.Ignore);
        var used = new bool[pr.Count];
        int matched = 0;
        foreach (var g in gt)
        {
            int best = -1;
            double bestIou = 0;
            for (int i = 0; i < pr.Count; i++)
            {
                if (used[i] || pr[i].ClassId != g.ClassId)
                    continue;
                double iou = IoU(g, pr[i]);
                if (iou > bestIou)
                {
                    bestIou = iou;
                    best = i;
                }
            }

            if (best >= 0 && bestIou >= 0.1)
            {
                used[best] = true;
                matched++;
            }
        }

        return (gt.Count - matched, pr.Count - matched, gt.Count, pr.Count, matched);
    }

    private static (int Miss, int Over, double Precision, double Recall, bool PrecisionAvailable, bool RecallAvailable) ClassRegionStats(
        IReadOnlyList<EvaluationImageSample> images,
        byte classId)
    {
        int miss = 0, over = 0, gt = 0, pred = 0, matched = 0;
        foreach (var img in images)
        {
            var g = RegionsOf(img.GroundTruth, img.Width, img.Height, img.Ignore).Where(r => r.ClassId == classId).ToList();
            var p = RegionsOf(img.Prediction, img.Width, img.Height, img.Ignore).Where(r => r.ClassId == classId).ToList();
            var used = new bool[p.Count];
            int m = 0;
            foreach (var region in g)
            {
                int best = -1;
                double bestIou = 0;
                for (int i = 0; i < p.Count; i++)
                {
                    if (used[i]) continue;
                    double iou = IoU(region, p[i]);
                    if (iou > bestIou)
                    {
                        bestIou = iou;
                        best = i;
                    }
                }

                if (best >= 0 && bestIou >= 0.1)
                {
                    used[best] = true;
                    m++;
                }
            }

            gt += g.Count;
            pred += p.Count;
            matched += m;
            miss += g.Count - m;
            over += p.Count - m;
        }

        // 沒有預測或沒有標註區域時不可記成 1，改標示無法計算。
        bool precisionAvailable = pred > 0;
        bool recallAvailable = gt > 0;
        double precision = precisionAvailable ? matched / (double)pred : 0;
        double recall = recallAvailable ? matched / (double)gt : 0;
        return (miss, over, precision, recall, precisionAvailable, recallAvailable);
    }

    private static List<PredictedRegion> RegionsOf(ushort[] mask, int width, int height, byte[]? ignore)
    {
        var scores = new float[mask.Length];
        var copy = (ushort[])mask.Clone();
        if (ignore is not null)
        {
            for (int i = 0; i < copy.Length && i < ignore.Length; i++)
            {
                if (ignore[i] != 0)
                    copy[i] = 0;
            }
        }

        for (int i = 0; i < copy.Length; i++)
            scores[i] = copy[i] == 0 ? 0 : 1;
        if (width <= 0 || height <= 0 || copy.Length < width * height)
            return [];
        return SegmentationThresholdEngine.ExtractRegions(copy, scores, width, height);
    }

    private static double IoU(PredictedRegion a, PredictedRegion b)
    {
        var sa = a.PixelIndices.ToHashSet();
        int inter = b.PixelIndices.Count(sa.Contains);
        int union = a.PixelIndices.Count + b.PixelIndices.Count - inter;
        return union <= 0 ? 0 : inter / (double)union;
    }
}
