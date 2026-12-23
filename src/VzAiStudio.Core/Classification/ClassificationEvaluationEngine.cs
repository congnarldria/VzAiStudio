using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Classification;

/// <summary>單張分類評估輸入。</summary>
public sealed class ClassificationEvalImage
{
    public string ImageId { get; set; } = "";
    public string FileName { get; set; } = "";
    public List<string> ImageTagIds { get; set; } = new();
    public List<string> ViewTagIds { get; set; } = new();
    public bool InTrainSet { get; set; }
    public bool InTestSet { get; set; }
    public byte GroundTruth { get; set; }
    public byte Prediction { get; set; }
}

/// <summary>分類評估：整體準確率、圖片級混淆矩陣、類別概覽、曲線資料由呼叫端提供。</summary>
public static class ClassificationEvaluationEngine
{
    public static EvaluationReport Evaluate(
        string nodeId,
        IReadOnlyList<ClassificationEvalImage> images,
        IReadOnlyDictionary<byte, string> classNames,
        ModelTimingStats? timing = null)
    {
        var report = new EvaluationReport { NodeId = nodeId, Timing = timing ?? new ModelTimingStats() };
        var train = images.Where(i => i.InTrainSet).ToList();
        var test = images.Where(i => i.InTestSet).ToList();
        report.Aggregate.TrainPrecision = Accuracy(train);
        report.Aggregate.TrainRecall = report.Aggregate.TrainPrecision;
        report.Aggregate.TestPrecision = Accuracy(test);
        report.Aggregate.TestRecall = report.Aggregate.TestPrecision;

        int correct = 0, wrong = 0;
        foreach (var img in images)
        {
            if (img.GroundTruth == img.Prediction)
            {
                correct++;
                report.Aggregate.CorrectImageIds.Add(img.ImageId);
            }
            else
            {
                wrong++;
                report.Aggregate.WrongImageIds.Add(img.ImageId);
                report.Aggregate.MissImageIds.Add(img.ImageId);
            }
        }

        report.Aggregate.ImageCorrect = correct;
        report.Aggregate.ImageWrong = wrong;
        int total = Math.Max(1, correct + wrong);
        report.Aggregate.ImageCorrectRatio = correct / (double)total;
        report.Aggregate.ImageWrongRatio = wrong / (double)total;

        foreach (var kv in classNames.OrderBy(k => k.Key))
        {
            var subset = images.Where(i => i.GroundTruth == kv.Key).ToList();
            int hit = subset.Count(i => i.Prediction == kv.Key);
            int miss = subset.Count - hit;
            int over = images.Count(i => i.Prediction == kv.Key && i.GroundTruth != kv.Key);
            report.ClassOverview.Add(new ClassOverviewRow
            {
                ClassId = kv.Key,
                ClassName = kv.Value,
                MissCount = miss,
                OverCount = over,
                Precision = hit + over == 0 ? 1 : hit / (double)(hit + over),
                Recall = subset.Count == 0 ? 1 : hit / (double)subset.Count
            });
        }

        report.LastMatrix = BuildConfusion(images, classNames, ConfusionScope.All, ConfusionDisplayMode.Count, null, null, null);
        return report;
    }

    public static double Accuracy(IReadOnlyList<ClassificationEvalImage> images)
    {
        if (images.Count == 0)
            return 0;
        return images.Count(i => i.GroundTruth == i.Prediction) / (double)images.Count;
    }

    public static ConfusionMatrixResult BuildConfusion(
        IReadOnlyList<ClassificationEvalImage> images,
        IReadOnlyDictionary<byte, string> classNames,
        ConfusionScope scope,
        ConfusionDisplayMode display,
        string? nameQuery,
        string? imageTagId,
        string? viewTagId)
    {
        IEnumerable<ClassificationEvalImage> q = images;
        q = scope switch
        {
            ConfusionScope.TrainSet => q.Where(i => i.InTrainSet),
            ConfusionScope.TestSet => q.Where(i => i.InTestSet),
            ConfusionScope.NameSearch => q.Where(i => string.IsNullOrWhiteSpace(nameQuery) || i.FileName.Contains(nameQuery, StringComparison.OrdinalIgnoreCase)),
            ConfusionScope.ImageTag => q.Where(i => string.IsNullOrWhiteSpace(imageTagId) || i.ImageTagIds.Contains(imageTagId)),
            ConfusionScope.ViewTag => q.Where(i => string.IsNullOrWhiteSpace(viewTagId) || i.ViewTagIds.Contains(viewTagId)),
            _ => q
        };
        var filtered = q.ToList();
        var labels = classNames.OrderBy(k => k.Key).Select(k => k.Value).ToList();
        var cells = new Dictionary<(string, string), ConfusionCell>();
        foreach (var gt in labels)
        foreach (var pr in labels)
            cells[(gt, pr)] = new ConfusionCell { GroundTruth = gt, Prediction = pr };

        foreach (var img in filtered)
        {
            var gt = classNames.TryGetValue(img.GroundTruth, out var g) ? g : $"類別{img.GroundTruth}";
            var pr = classNames.TryGetValue(img.Prediction, out var p) ? p : $"類別{img.Prediction}";
            if (!cells.ContainsKey((gt, pr)))
                cells[(gt, pr)] = new ConfusionCell { GroundTruth = gt, Prediction = pr };
            cells[(gt, pr)].Count++;
            cells[(gt, pr)].ImageIds.Add(img.ImageId);
        }

        int total = Math.Max(1, cells.Values.Sum(c => c.Count));
        foreach (var cell in cells.Values)
            cell.Probability = cell.Count / (double)total;

        return new ConfusionMatrixResult
        {
            Labels = labels,
            Cells = cells.Values.ToList(),
            Level = ConfusionLevel.Image,
            DisplayMode = display,
            Scope = scope
        };
    }
}
