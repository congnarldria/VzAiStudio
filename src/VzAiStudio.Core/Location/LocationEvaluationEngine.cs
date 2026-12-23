using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Location;

public sealed class LocationEvalImage
{
    public string ImageId { get; set; } = "";
    public string FileName { get; set; } = "";
    public List<string> ImageTagIds { get; set; } = new();
    public bool InTrainSet { get; set; }
    public bool InTestSet { get; set; }
    public List<LocationPoint> GroundTruth { get; set; } = new();
    public List<LocationPoint> Prediction { get; set; } = new();
    public List<Pose2D> Poses { get; set; } = new();
    public double ElapsedMs { get; set; }
}

public sealed class LocationEvalReport
{
    public string NodeId { get; set; } = "";
    public int ImageCorrect { get; set; }
    public int ImageWrong { get; set; }
    public double Precision { get; set; }
    public double Recall { get; set; }
    public List<string> MissImageIds { get; set; } = new();
    public List<string> OverImageIds { get; set; } = new();
    public List<double> AngleErrors { get; set; } = new();
    public List<double> LocationErrors { get; set; } = new();
    public double MeanElapsedMs { get; set; }
    public double MaxElapsedMs { get; set; }
    public List<ClassOverviewRow> ClassOverview { get; set; } = new();
}

public sealed class ClassOverviewRow
{
    public byte ClassId { get; set; }
    public string Name { get; set; } = "";
    public int GroundTruth { get; set; }
    public int Predicted { get; set; }
    public int TruePositive { get; set; }
}

/// <summary>定位評估：P/R、漏檢過檢、角度／定位誤差曲線。</summary>
public static class LocationEvaluationEngine
{
    public static LocationEvalReport Evaluate(string nodeId, IReadOnlyList<LocationEvalImage> images, IReadOnlyDictionary<byte, string> names, double matchRadius = 8)
    {
        var report = new LocationEvalReport { NodeId = nodeId };
        int tp = 0, fp = 0, fn = 0;
        var classGt = new Dictionary<byte, int>();
        var classPr = new Dictionary<byte, int>();
        var classTp = new Dictionary<byte, int>();
        foreach (var image in images)
        {
            var used = new bool[image.Prediction.Count];
            int imgTp = 0, imgFn = 0, imgFp = 0;
            foreach (var gt in image.GroundTruth)
            {
                classGt[gt.ClassId] = classGt.GetValueOrDefault(gt.ClassId) + 1;
                int best = -1;
                double bestD = matchRadius;
                for (int i = 0; i < image.Prediction.Count; i++)
                {
                    if (used[i] || image.Prediction[i].ClassId != gt.ClassId)
                        continue;
                    double dx = image.Prediction[i].X - gt.X, dy = image.Prediction[i].Y - gt.Y;
                    double d = Math.Sqrt(dx * dx + dy * dy);
                    if (d <= bestD)
                    {
                        bestD = d;
                        best = i;
                    }
                }

                if (best >= 0)
                {
                    used[best] = true;
                    tp++; imgTp++;
                    classTp[gt.ClassId] = classTp.GetValueOrDefault(gt.ClassId) + 1;
                    report.LocationErrors.Add(bestD);
                    report.AngleErrors.Add(Math.Abs(Normalize(image.Prediction[best].AngleDeg - gt.AngleDeg)));
                }
                else
                {
                    fn++; imgFn++;
                }
            }

            for (int i = 0; i < image.Prediction.Count; i++)
            {
                classPr[image.Prediction[i].ClassId] = classPr.GetValueOrDefault(image.Prediction[i].ClassId) + 1;
                if (!used[i])
                {
                    fp++; imgFp++;
                }
            }

            if (imgFn == 0 && imgFp == 0)
                report.ImageCorrect++;
            else
            {
                report.ImageWrong++;
                if (imgFn > 0) report.MissImageIds.Add(image.ImageId);
                if (imgFp > 0) report.OverImageIds.Add(image.ImageId);
            }
        }

        report.Precision = tp + fp == 0 ? 1 : tp / (double)(tp + fp);
        report.Recall = tp + fn == 0 ? 1 : tp / (double)(tp + fn);
        report.MeanElapsedMs = images.Count == 0 ? 0 : images.Average(i => i.ElapsedMs);
        report.MaxElapsedMs = images.Count == 0 ? 0 : images.Max(i => i.ElapsedMs);
        foreach (var id in classGt.Keys.Union(classPr.Keys).OrderBy(x => x))
        {
            report.ClassOverview.Add(new ClassOverviewRow
            {
                ClassId = id,
                Name = names.TryGetValue(id, out var n) ? n : $"類別{id}",
                GroundTruth = classGt.GetValueOrDefault(id),
                Predicted = classPr.GetValueOrDefault(id),
                TruePositive = classTp.GetValueOrDefault(id)
            });
        }

        return report;
    }

    public static ConfusionMatrixResult BuildConfusion(
        IReadOnlyList<LocationEvalImage> images,
        IReadOnlyDictionary<byte, string> names,
        ConfusionScope scope,
        ConfusionLevel level)
    {
        var filtered = images.Where(i => scope switch
        {
            ConfusionScope.TrainSet => i.InTrainSet,
            ConfusionScope.TestSet => i.InTestSet,
            _ => true
        }).ToList();
        var report = Evaluate("eval", filtered, names);
        var matrix = new ConfusionMatrixResult { Scope = scope, Level = level, DisplayMode = ConfusionDisplayMode.Count, Labels = ["OK", "NG"] };
        matrix.Cells.Add(new ConfusionCell { GroundTruth = "OK", Prediction = "OK", Count = report.ImageCorrect, ImageIds = filtered.Where(i => !report.MissImageIds.Contains(i.ImageId) && !report.OverImageIds.Contains(i.ImageId)).Select(i => i.ImageId).ToList() });
        matrix.Cells.Add(new ConfusionCell { GroundTruth = "OK", Prediction = "NG", Count = report.MissImageIds.Count, ImageIds = report.MissImageIds.ToList() });
        matrix.Cells.Add(new ConfusionCell { GroundTruth = "NG", Prediction = "OK", Count = report.OverImageIds.Count, ImageIds = report.OverImageIds.ToList() });
        return matrix;
    }

    private static double Normalize(double deg)
    {
        while (deg > 180) deg -= 360;
        while (deg < -180) deg += 360;
        return deg;
    }
}
