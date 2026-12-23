namespace VzAiStudio.Core.VlmDetection;

public sealed class VlmEvalImage
{
    public string ImageId { get; set; } = "";
    public string FileName { get; set; } = "";
    public double ElapsedMs { get; set; }
    public string? Error { get; set; }
    public List<VlmBox> GroundTruth { get; set; } = new();
    public List<VlmBox> Prediction { get; set; } = new();
}

public sealed class VlmConfusionCell
{
    public string GroundTruth { get; set; } = "";
    public string Prediction { get; set; } = "";
    public int Count { get; set; }
}

public sealed class VlmEvalReport
{
    public int TruePositive { get; set; }
    public int FalsePositive { get; set; }
    public int TrueNegative { get; set; }
    public int FalseNegative { get; set; }
    public double Precision { get; set; }
    public double Recall { get; set; }
    public double F1 { get; set; }
    public double MeanAveragePrecision { get; set; }
    public double IouThreshold { get; set; } = 0.5;
    public List<VlmConfusionCell> ImageConfusion { get; set; } = new();
    public List<VlmConfusionCell> RegionConfusion { get; set; } = new();
    public List<string> ErrorImageIds { get; set; } = new();
    public List<(string ImageId, double ElapsedMs)> Timings { get; set; } = new();
}

/// <summary>VLM 評估：IoU 匹配、TP/FP/TN/FN、P/R/F1、簡易 mAP、圖片級與區域級混淆矩陣。</summary>
public static class VlmEvaluationEngine
{
    public const string OkLabel = "OK";

    public static VlmEvalReport Evaluate(IReadOnlyList<VlmEvalImage> images, IReadOnlyDictionary<byte, string> classNames, double iouThreshold)
    {
        iouThreshold = Math.Clamp(iouThreshold, 0.05, 0.95);
        var report = new VlmEvalReport { IouThreshold = iouThreshold };
        int tp = 0, fp = 0, fn = 0, tn = 0;
        foreach (var img in images)
        {
            report.Timings.Add((img.ImageId, img.ElapsedMs));
            if (!string.IsNullOrWhiteSpace(img.Error))
                report.ErrorImageIds.Add(img.ImageId);

            var match = Match(img, iouThreshold);
            tp += match.Tp;
            fp += match.Fp;
            fn += match.Fn;
            bool gtEmpty = img.GroundTruth.Count == 0;
            bool prEmpty = img.Prediction.Count == 0;
            if (gtEmpty && prEmpty)
                tn++;
        }

        report.TruePositive = tp;
        report.FalsePositive = fp;
        report.FalseNegative = fn;
        report.TrueNegative = tn;
        report.Precision = tp + fp == 0 ? 1 : tp / (double)(tp + fp);
        report.Recall = tp + fn == 0 ? 1 : tp / (double)(tp + fn);
        report.F1 = report.Precision + report.Recall <= 1e-12
            ? 0
            : 2 * report.Precision * report.Recall / (report.Precision + report.Recall);
        report.MeanAveragePrecision = MeanAveragePrecision(images, classNames.Keys, iouThreshold);
        report.ImageConfusion = BuildImageConfusion(images, classNames);
        report.RegionConfusion = BuildRegionConfusion(images, classNames, iouThreshold);
        return report;
    }

    public static (int Tp, int Fp, int Fn) Match(VlmEvalImage img, double iouThreshold)
    {
        var used = new bool[img.GroundTruth.Count];
        int tp = 0, fp = 0;
        foreach (var pred in img.Prediction.OrderByDescending(p => p.Score))
        {
            int best = -1;
            double bestIou = 0;
            for (int i = 0; i < img.GroundTruth.Count; i++)
            {
                if (used[i]) continue;
                double iou = VlmFilterEngine.IoU(img.GroundTruth[i], pred);
                if (iou > bestIou)
                {
                    bestIou = iou;
                    best = i;
                }
            }

            if (best >= 0 && bestIou >= iouThreshold && img.GroundTruth[best].ClassId == pred.ClassId)
            {
                used[best] = true;
                tp++;
            }
            else
            {
                fp++;
            }
        }

        int fn = used.Count(u => !u);
        return (tp, fp, fn);
    }

    public static double MeanAveragePrecision(IReadOnlyList<VlmEvalImage> images, IEnumerable<byte> classIds, double iouThr)
    {
        var aps = new List<double>();
        foreach (var classId in classIds.Distinct())
            aps.Add(AveragePrecision(images, classId, iouThr));
        return aps.Count == 0 ? 0 : aps.Average();
    }

    public static double AveragePrecision(IReadOnlyList<VlmEvalImage> images, byte classId, double iouThr)
    {
        var gts = new Dictionary<string, List<(VlmBox Box, bool Used)>>(StringComparer.OrdinalIgnoreCase);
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
                if (candidates[g].Used) continue;
                double iou = VlmFilterEngine.IoU(candidates[g].Box, box);
                if (iou > bestIou) { bestIou = iou; best = g; }
            }

            if (best >= 0 && bestIou >= iouThr)
            {
                candidates[best] = (candidates[best].Box, true);
                tp[i] = 1;
            }
            else fp[i] = 1;
        }

        double cumTp = 0, cumFp = 0, ap = 0;
        var recalls = new List<double>();
        var precisions = new List<double>();
        for (int i = 0; i < preds.Count; i++)
        {
            cumTp += tp[i];
            cumFp += fp[i];
            recalls.Add(cumTp / gtCount);
            precisions.Add(cumTp / Math.Max(1e-9, cumTp + cumFp));
        }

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

    private static List<VlmConfusionCell> BuildImageConfusion(IReadOnlyList<VlmEvalImage> images, IReadOnlyDictionary<byte, string> names)
    {
        var labels = new List<string> { OkLabel };
        labels.AddRange(names.OrderBy(k => k.Key).Select(k => k.Value));
        var cells = labels.SelectMany(gt => labels.Select(pr => new VlmConfusionCell { GroundTruth = gt, Prediction = pr })).ToList();
        foreach (var img in images)
        {
            var gt = ImageLabel(img.GroundTruth, names);
            var pr = ImageLabel(img.Prediction, names);
            var cell = cells.First(c => c.GroundTruth == gt && c.Prediction == pr);
            cell.Count++;
        }

        return cells;
    }

    private static List<VlmConfusionCell> BuildRegionConfusion(IReadOnlyList<VlmEvalImage> images, IReadOnlyDictionary<byte, string> names, double iouThr)
    {
        string NameOf(byte id) => names.TryGetValue(id, out var n) ? n : $"類別{id}";
        var cells = new Dictionary<(string, string), VlmConfusionCell>();
        void Add(string gt, string pr)
        {
            if (!cells.TryGetValue((gt, pr), out var cell))
            {
                cell = new VlmConfusionCell { GroundTruth = gt, Prediction = pr };
                cells[(gt, pr)] = cell;
            }

            cell.Count++;
        }

        foreach (var img in images)
        {
            var used = new bool[img.GroundTruth.Count];
            foreach (var pred in img.Prediction)
            {
                int best = -1;
                double bestIou = 0;
                for (int i = 0; i < img.GroundTruth.Count; i++)
                {
                    if (used[i]) continue;
                    double iou = VlmFilterEngine.IoU(img.GroundTruth[i], pred);
                    if (iou > bestIou) { bestIou = iou; best = i; }
                }

                if (best >= 0 && bestIou >= iouThr)
                {
                    used[best] = true;
                    Add(NameOf(img.GroundTruth[best].ClassId), NameOf(pred.ClassId));
                }
                else
                {
                    Add(OkLabel, NameOf(pred.ClassId));
                }
            }

            for (int i = 0; i < img.GroundTruth.Count; i++)
            {
                if (!used[i])
                    Add(NameOf(img.GroundTruth[i].ClassId), OkLabel);
            }

            if (img.GroundTruth.Count == 0 && img.Prediction.Count == 0)
                Add(OkLabel, OkLabel);
        }

        return cells.Values.ToList();
    }

    private static string ImageLabel(List<VlmBox> boxes, IReadOnlyDictionary<byte, string> names)
    {
        if (boxes.Count == 0) return OkLabel;
        var id = boxes.OrderByDescending(b => b.Area).First().ClassId;
        return names.TryGetValue(id, out var n) ? n : $"類別{id}";
    }
}
