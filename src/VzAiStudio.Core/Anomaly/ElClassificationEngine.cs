namespace VzAiStudio.Core.Anomaly;

public sealed class ElClassifySample
{
    public string ImageId { get; set; } = "";
    public int ClassId { get; set; } = 1;
    public string ClassName { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public int Channels { get; set; } = 3;
    public byte[] Image { get; set; } = [];
}

public sealed class ElClassPrototype
{
    public int ClassId { get; set; }
    public string ClassName { get; set; } = "";
    public float[] Center { get; set; } = [];
    public List<float[]> Samples { get; set; } = [];
}

public sealed class ElClassificationModel
{
    public List<ElClassPrototype> Classes { get; set; } = [];
    public double RecommendedThreshold { get; set; } = 0.55;
    public Dictionary<int, int> SampleCounts { get; set; } = new();
}

public sealed class ElClassifyResult
{
    public int ClassId { get; set; }
    public string ClassName { get; set; } = "";
    public double Score { get; set; }
    public bool Accepted { get; set; }
    public Dictionary<int, double> Scores { get; set; } = new();
}

/// <summary>EL 分類：少量標注樣本，色彩直方圖＋HOG＋空間紋理。閾值 0 使用自動推薦值。</summary>
public static class ElClassificationEngine
{
    public static ElClassificationModel Build(IReadOnlyList<ElClassifySample> samples, bool rotationAugment)
    {
        if (samples is null || samples.Count == 0)
            throw new InvalidOperationException("EL 分類至少需要少量標注樣本。");

        var model = new ElClassificationModel();
        foreach (var group in samples.GroupBy(s => s.ClassId))
        {
            var proto = new ElClassPrototype
            {
                ClassId = group.Key,
                ClassName = group.First().ClassName
            };
            foreach (var sample in group)
            {
                proto.Samples.Add(Extract(sample));
                if (rotationAugment)
                    proto.Samples.Add(Extract(Rotate(sample)));
            }

            proto.Center = Mean(proto.Samples);
            model.Classes.Add(proto);
            model.SampleCounts[group.Key] = group.Count();
        }

        var positive = new List<double>();
        foreach (var sample in samples)
        {
            var feat = Extract(sample);
            var hit = ClassifyFeature(model, feat, 0);
            positive.Add(hit.Score);
        }

        model.RecommendedThreshold = Recommend(positive);
        return model;
    }

    public static ElClassifyResult Infer(ElClassificationModel model, ElImageSample image, double scoreThreshold)
    {
        var feat = Extract(image);
        double threshold = scoreThreshold <= 0 ? model.RecommendedThreshold : scoreThreshold;
        return ClassifyFeature(model, feat, threshold);
    }

    public static double Recommend(IReadOnlyList<double> positiveScores)
    {
        if (positiveScores.Count == 0) return 0.55;
        var ordered = positiveScores.OrderBy(x => x).ToList();
        double median = ordered[ordered.Count / 2];
        double min = ordered[0];
        return Math.Clamp(Math.Min(median * 0.85, min * 0.92), 0.35, 0.9);
    }

    private static ElClassifyResult ClassifyFeature(ElClassificationModel model, float[] feat, double threshold)
    {
        var result = new ElClassifyResult();
        double best = -1;
        ElClassPrototype? winner = null;
        foreach (var cls in model.Classes)
        {
            double nearest = cls.Samples.Count == 0 ? 0 : cls.Samples.Max(s => ElFeatureExtractor.Cosine(s, feat));
            double center = ElFeatureExtractor.Cosine(cls.Center, feat);
            double score = 0.65 * nearest + 0.35 * center;
            result.Scores[cls.ClassId] = score;
            if (score > best)
            {
                best = score;
                winner = cls;
            }
        }

        result.Score = Math.Max(0, best);
        result.ClassId = winner?.ClassId ?? 0;
        result.ClassName = winner?.ClassName ?? "";
        result.Accepted = threshold <= 0 || result.Score >= threshold;
        return result;
    }

    private static float[] Extract(ElClassifySample sample) =>
        Extract(new ElImageSample
        {
            ImageId = sample.ImageId,
            Width = sample.Width,
            Height = sample.Height,
            Channels = sample.Channels,
            Image = sample.Image
        });

    private static float[] Extract(ElImageSample image)
    {
        var color = ElFeatureExtractor.ColorHist(image.Image, image.Width, image.Height, image.Channels);
        var hog = ElFeatureExtractor.Hog(image.Image, image.Width, image.Height, image.Channels);
        var grid = ElFeatureExtractor.SpatialGrid(image.Image, image.Width, image.Height, image.Channels, 3);
        return ElFeatureExtractor.Concat(color, hog, grid);
    }

    private static ElClassifySample Rotate(ElClassifySample sample)
    {
        var dst = new byte[sample.Image.Length];
        ElFeatureExtractor.Rotate180(sample.Image, sample.Width, sample.Height, sample.Channels, dst);
        return new ElClassifySample
        {
            ImageId = sample.ImageId,
            ClassId = sample.ClassId,
            ClassName = sample.ClassName,
            Width = sample.Width,
            Height = sample.Height,
            Channels = sample.Channels,
            Image = dst
        };
    }

    private static float[] Mean(List<float[]> samples)
    {
        int n = samples[0].Length;
        var c = new float[n];
        foreach (var s in samples)
        {
            for (int i = 0; i < n; i++)
                c[i] += s[i];
        }

        for (int i = 0; i < n; i++)
            c[i] /= samples.Count;
        return c;
    }
}
