using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Detection;

/// <summary>單張檢測評估輸入。</summary>
public sealed class DetectionEvalImage
{
    public string ImageId { get; set; } = "";
    public string FileName { get; set; } = "";
    public List<string> ImageTagIds { get; set; } = new();
    public List<string> ViewTagIds { get; set; } = new();
    public bool InTrainSet { get; set; }
    public bool InTestSet { get; set; }
    public List<DetectionBox> GroundTruth { get; set; } = new();
    public List<DetectionBox> Prediction { get; set; } = new();
}

/// <summary>
/// 檢測評估：精確率、召回率、mAP@0.5（IoU=0.5 區域指標）、圖像級正確／錯誤、漏檢／過檢、混淆矩陣。
/// </summary>
public static class DetectionEvaluationEngine
{
    public const string OkLabel = "OK";
    public const double MapIou = 0.5;

    public static EvaluationReport Evaluate(
        string nodeId,
        IReadOnlyList<DetectionEvalImage> images,
        IReadOnlyDictionary<byte, string> classNames,
        ModelTimingStats? timing = null)
    {
        var report = new EvaluationReport { NodeId = nodeId, Timing = timing ?? new ModelTimingStats() };
        var train = images.Where(i => i.InTrainSet).ToList();
        var test = images.Where(i => i.InTestSet).ToList();
        var all = images.ToList();

        var trainPr = RegionPr(train);
        var testPr = RegionPr(test);
        report.Aggregate.TrainPrecision = trainPr.Precision;
        report.Aggregate.TrainRecall = trainPr.Recall;
        report.Aggregate.TestPrecision = testPr.Precision;
        report.Aggregate.TestRecall = testPr.Recall;

        int correct = 0, wrong = 0, miss = 0, over = 0;
        foreach (var img in all)
        {
            var match = Match(img);
            miss += match.Miss;
            over += match.Over;
            bool imageOk = match.Miss == 0 && match.Over == 0 && match.ClassMismatch == 0;
            if (imageOk)
            {
                correct++;
                report.Aggregate.CorrectImageIds.Add(img.ImageId);
            }
            else
            {
                wrong++;
                report.Aggregate.WrongImageIds.Add(img.ImageId);
            }

            if (match.Miss > 0)
                report.Aggregate.MissImageIds.Add(img.ImageId);
            if (match.Over > 0)
                report.Aggregate.OverImageIds.Add(img.ImageId);
        }

        report.Aggregate.ImageCorrect = correct;
        report.Aggregate.ImageWrong = wrong;
        int totalImg = Math.Max(1, correct + wrong);
        report.Aggregate.ImageCorrectRatio = correct / (double)totalImg;
        report.Aggregate.ImageWrongRatio = wrong / (double)totalImg;
        report.Aggregate.RegionMiss = miss;
        report.Aggregate.RegionOver = over;

        foreach (var kv in classNames.OrderBy(k => k.Key))
        {
            var stats = ClassStats(all, kv.Key);
            report.ClassOverview.Add(new ClassOverviewRow
            {
                ClassId = kv.Key,
                ClassName = kv.Value,
                MissCount = stats.Miss,
                OverCount = stats.Over,
                Precision = stats.Precision,
                Recall = stats.Recall
            });
        }

        report.MoreTable.Add(BuildMore("訓練集", train));
        report.MoreTable.Add(BuildMore("測試集", test));
        report.LastMatrix = BuildConfusion(all, classNames, ConfusionScope.All, ConfusionLevel.Image, ConfusionDisplayMode.Count, null, null, null);
        return report;
    }

    /// <summary>mAP@0.5：各類 AP 的平均。AP 以 IoU=0.5 的 precision-recall 曲線面積計算。</summary>
    public static double MeanAveragePrecision(IReadOnlyList<DetectionEvalImage> images, IEnumerable<byte> classIds)
    {
        var aps = new List<double>();
        foreach (var classId in classIds.Distinct())
            aps.Add(AveragePrecision(images, classId, MapIou));
        return aps.Count == 0 ? 0 : aps.Average();
    }

    public static double AveragePrecision(IReadOnlyList<DetectionEvalImage> images, byte classId, double iouThr)
    {
        var gts = new Dictionary<string, List<(DetectionBox Box, bool Used)>>(StringComparer.OrdinalIgnoreCase);
        int gtCount = 0;
        foreach (var img in images)
        {
            var list = img.GroundTruth.Where(b => b.ClassId == classId).Select(b => (b, false)).ToList();
            gts[img.ImageId] = list;
            gtCount += list.Count;
        }

        if (gtCount == 0)
            return 0;

        var preds = images
            .SelectMany(img => img.Prediction.Where(b => b.ClassId == classId).Select(b => (img.ImageId, Box: b)))
            .OrderByDescending(p => p.Box.Score)
            .ToList();

        var tp = new double[preds.Count];
        var fp = new double[preds.Count];
        for (int i = 0; i < preds.Count; i++)
        {
            var (imageId, box) = preds[i];
            var candidates = gts[imageId];
            int best = -1;
            double bestIou = 0;
            for (int g = 0; g < candidates.Count; g++)
            {
                if (candidates[g].Used)
                    continue;
                double iou = DetectionBoxGeometry.IoU(candidates[g].Box, box);
                if (iou > bestIou)
                {
                    bestIou = iou;
                    best = g;
                }
            }

            if (best >= 0 && bestIou >= iouThr)
            {
                candidates[best] = (candidates[best].Box, true);
                tp[i] = 1;
            }
            else
            {
                fp[i] = 1;
            }
        }

        double cumTp = 0, cumFp = 0;
        var recalls = new List<double>();
        var precisions = new List<double>();
        for (int i = 0; i < preds.Count; i++)
        {
            cumTp += tp[i];
            cumFp += fp[i];
            recalls.Add(cumTp / gtCount);
            precisions.Add(cumTp / Math.Max(1e-9, cumTp + cumFp));
        }

        // 11 點插值
        double ap = 0;
        for (int t = 0; t <= 10; t++)
        {
            double r = t / 10.0;
            double p = 0;
            for (int i = 0; i < recalls.Count; i++)
            {
                if (recalls[i] + 1e-12 >= r)
                    p = Math.Max(p, precisions[i]);
            }

            ap += p;
        }

        return ap / 11.0;
    }

    public static ConfusionMatrixResult BuildConfusion(
        IReadOnlyList<DetectionEvalImage> images,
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
        foreach (var pr in labels)
            cells[(gt, pr)] = new ConfusionCell { GroundTruth = gt, Prediction = pr };

        if (level == ConfusionLevel.Image)
        {
            foreach (var img in filtered)
            {
                var gt = ImageLabel(img.GroundTruth, classNames);
                var pr = ImageLabel(img.Prediction, classNames);
                var cell = cells[(gt, pr)];
                cell.Count++;
                cell.ImageIds.Add(img.ImageId);
            }
        }
        else
        {
            foreach (var img in filtered)
            {
                var match = MatchPairs(img, classNames);
                foreach (var pair in match)
                {
                    var key = (pair.Gt, pair.Pr);
                    if (!cells.TryGetValue(key, out var cell))
                    {
                        cell = new ConfusionCell { GroundTruth = pair.Gt, Prediction = pair.Pr };
                        cells[key] = cell;
                    }
                    cell.Count++;
                    if (!cell.ImageIds.Contains(img.ImageId))
                        cell.ImageIds.Add(img.ImageId);
                }
            }
        }

        int total = Math.Max(1, cells.Values.Sum(c => c.Count));
        foreach (var cell in cells.Values)
            cell.Probability = cell.Count / (double)total;

        return new ConfusionMatrixResult
        {
            Labels = labels,
            Cells = cells.Values.ToList(),
            Level = level,
            DisplayMode = display,
            Scope = scope
        };
    }

    private static List<DetectionEvalImage> Filter(
        IReadOnlyList<DetectionEvalImage> images,
        ConfusionScope scope,
        string? nameQuery,
        string? imageTagId,
        string? viewTagId)
    {
        IEnumerable<DetectionEvalImage> q = images;
        q = scope switch
        {
            ConfusionScope.TrainSet => q.Where(i => i.InTrainSet),
            ConfusionScope.TestSet => q.Where(i => i.InTestSet),
            ConfusionScope.NameSearch => q.Where(i => string.IsNullOrWhiteSpace(nameQuery) || i.FileName.Contains(nameQuery, StringComparison.OrdinalIgnoreCase)),
            ConfusionScope.ImageTag => q.Where(i => string.IsNullOrWhiteSpace(imageTagId) || i.ImageTagIds.Contains(imageTagId)),
            ConfusionScope.ViewTag => q.Where(i => string.IsNullOrWhiteSpace(viewTagId) || i.ViewTagIds.Contains(viewTagId)),
            _ => q
        };
        return q.ToList();
    }

    private static string ImageLabel(List<DetectionBox> boxes, IReadOnlyDictionary<byte, string> names)
    {
        if (boxes.Count == 0)
            return OkLabel;
        var id = boxes.OrderByDescending(b => b.Area).First().ClassId;
        return names.TryGetValue(id, out var n) ? n : $"類別{id}";
    }

    private static (int Miss, int Over, int ClassMismatch) Match(DetectionEvalImage img)
    {
        var usedGt = new bool[img.GroundTruth.Count];
        int over = 0, mismatch = 0;
        foreach (var pred in img.Prediction)
        {
            int best = -1;
            double bestIou = 0;
            for (int i = 0; i < img.GroundTruth.Count; i++)
            {
                if (usedGt[i])
                    continue;
                double iou = DetectionBoxGeometry.IoU(img.GroundTruth[i], pred);
                if (iou > bestIou)
                {
                    bestIou = iou;
                    best = i;
                }
            }

            if (best >= 0 && bestIou >= MapIou)
            {
                usedGt[best] = true;
                if (img.GroundTruth[best].ClassId != pred.ClassId)
                    mismatch++;
            }
            else
            {
                over++;
            }
        }

        int miss = usedGt.Count(u => !u);
        return (miss, over, mismatch);
    }

    private static List<(string Gt, string Pr)> MatchPairs(DetectionEvalImage img, IReadOnlyDictionary<byte, string> classNames)
    {
        string NameOf(byte id) => classNames.TryGetValue(id, out var n) ? n : $"類別{id}";
        var pairs = new List<(string, string)>();
        var usedGt = new bool[img.GroundTruth.Count];
        foreach (var pred in img.Prediction)
        {
            int best = -1;
            double bestIou = 0;
            for (int i = 0; i < img.GroundTruth.Count; i++)
            {
                if (usedGt[i])
                    continue;
                double iou = DetectionBoxGeometry.IoU(img.GroundTruth[i], pred);
                if (iou > bestIou)
                {
                    bestIou = iou;
                    best = i;
                }
            }

            if (best >= 0 && bestIou >= MapIou)
            {
                usedGt[best] = true;
                pairs.Add((NameOf(img.GroundTruth[best].ClassId), NameOf(pred.ClassId)));
            }
            else
            {
                pairs.Add((OkLabel, NameOf(pred.ClassId)));
            }
        }

        for (int i = 0; i < img.GroundTruth.Count; i++)
        {
            if (!usedGt[i])
                pairs.Add((NameOf(img.GroundTruth[i].ClassId), OkLabel));
        }

        if (pairs.Count == 0)
            pairs.Add((OkLabel, OkLabel));
        return pairs;
    }

    private static (double Precision, double Recall) RegionPr(List<DetectionEvalImage> images)
    {
        int tp = 0, fp = 0, fn = 0;
        foreach (var img in images)
        {
            var m = Match(img);
            int matched = img.GroundTruth.Count - m.Miss;
            tp += matched;
            fn += m.Miss;
            fp += m.Over;
        }

        double precision = tp + fp == 0 ? 1 : tp / (double)(tp + fp);
        double recall = tp + fn == 0 ? 1 : tp / (double)(tp + fn);
        return (precision, recall);
    }

    private static (int Miss, int Over, double Precision, double Recall) ClassStats(List<DetectionEvalImage> images, byte classId)
    {
        int tp = 0, fp = 0, fn = 0;
        foreach (var img in images)
        {
            var gt = img.GroundTruth.Where(b => b.ClassId == classId).ToList();
            var pr = img.Prediction.Where(b => b.ClassId == classId).ToList();
            var used = new bool[gt.Count];
            foreach (var p in pr)
            {
                int best = -1;
                double bestIou = 0;
                for (int i = 0; i < gt.Count; i++)
                {
                    if (used[i]) continue;
                    double iou = DetectionBoxGeometry.IoU(gt[i], p);
                    if (iou > bestIou) { bestIou = iou; best = i; }
                }

                if (best >= 0 && bestIou >= MapIou)
                {
                    used[best] = true;
                    tp++;
                }
                else fp++;
            }

            fn += used.Count(u => !u);
        }

        double precision = tp + fp == 0 ? 1 : tp / (double)(tp + fp);
        double recall = tp + fn == 0 ? 1 : tp / (double)(tp + fn);
        return (fn, fp, precision, recall);
    }

    private static EvaluationMoreRow BuildMore(string name, List<DetectionEvalImage> images)
    {
        var pr = RegionPr(images);
        return new EvaluationMoreRow
        {
            SplitName = name,
            PixelPrecision = pr.Precision,
            PixelRecall = pr.Recall,
            LabeledCount = images.Sum(i => i.GroundTruth.Count),
            RecalledCount = images.Sum(i => i.GroundTruth.Count) - images.Sum(i => Match(i).Miss),
            RegionPrecision = pr.Precision,
            RegionRecall = pr.Recall
        };
    }
}
