namespace VzAiStudio.Core.Ocr;

public sealed class OcrEvalImage
{
    public string ImageId { get; set; } = "";
    public bool InTrainSet { get; set; }
    public bool InTestSet { get; set; }
    public List<OcrCharBox> GroundTruth { get; set; } = new();
    public List<OcrCharBox> Prediction { get; set; } = new();
    public double ElapsedMs { get; set; }
}

public sealed class OcrEvalReport
{
    public double Precision { get; set; }
    public double Recall { get; set; }
    public int ImageCorrect { get; set; }
    public int ImageWrong { get; set; }
    public List<string> MissImageIds { get; set; } = new();
    public List<string> OverImageIds { get; set; } = new();
    public List<double> WidthErrors { get; set; } = new();
    public List<double> HeightErrors { get; set; } = new();
    public List<double> PositionErrors { get; set; } = new();
    public double MeanElapsedMs { get; set; }
}

public static class OcrEvaluationEngine
{
    public static OcrEvalReport Evaluate(IReadOnlyList<OcrEvalImage> images, double matchRadius = 10)
    {
        var report = new OcrEvalReport();
        int tp = 0, fp = 0, fn = 0;
        foreach (var image in images)
        {
            var used = new bool[image.Prediction.Count];
            int imgFn = 0, imgFp = 0;
            foreach (var gt in image.GroundTruth)
            {
                int best = -1;
                double bestD = matchRadius;
                for (int i = 0; i < image.Prediction.Count; i++)
                {
                    if (used[i] || image.Prediction[i].ClassId != gt.ClassId)
                        continue;
                    double dx = image.Prediction[i].CenterX - gt.CenterX;
                    double dy = image.Prediction[i].CenterY - gt.CenterY;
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
                    tp++;
                    report.PositionErrors.Add(bestD);
                    report.WidthErrors.Add(Math.Abs(image.Prediction[best].Width - gt.Width));
                    report.HeightErrors.Add(Math.Abs(image.Prediction[best].Height - gt.Height));
                }
                else
                {
                    fn++; imgFn++;
                }
            }

            for (int i = 0; i < image.Prediction.Count; i++)
                if (!used[i]) { fp++; imgFp++; }

            if (imgFn == 0 && imgFp == 0) report.ImageCorrect++;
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
        return report;
    }
}
