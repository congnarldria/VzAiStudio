namespace VzAiStudio.Core.Anomaly;

public sealed class ElUnsupervisedClsModel
{
    public float[] GlobalCenter { get; set; } = [];
    public List<float[]> LocalPrototypes { get; set; } = [];
    public double RecommendedNgThreshold { get; set; } = 0.5;
}

public sealed class ElUnsupervisedClsResult
{
    public double Score { get; set; }
    public string Judgment { get; set; } = "OK";
    public bool IsNg { get; set; }
}

/// <summary>EL 非監督分類：少量 OK 圖，全域＋局部特徵原型距離。純 CPU 秒跑。</summary>
public static class ElUnsupervisedClsEngine
{
    public static ElUnsupervisedClsModel Build(IReadOnlyList<ElImageSample> okImages)
    {
        if (okImages is null || okImages.Count == 0)
            throw new InvalidOperationException("EL 非監督分類至少需要 1 張 OK 圖。");

        var globals = okImages.Select(ExtractGlobal).ToList();
        var model = new ElUnsupervisedClsModel
        {
            GlobalCenter = Mean(globals),
            LocalPrototypes = okImages.SelectMany(ExtractLocals).ToList()
        };

        var scores = okImages.Select(img => Score(model, img)).OrderBy(x => x).ToList();
        int idx = Math.Clamp((int)Math.Ceiling(0.99 * scores.Count) - 1, 0, scores.Count - 1);
        model.RecommendedNgThreshold = Math.Clamp(scores[idx] * 1.08 + 0.02, 0.15, 0.95);
        return model;
    }

    public static ElUnsupervisedClsResult Infer(ElUnsupervisedClsModel model, ElImageSample image, double ngThreshold)
    {
        double threshold = ngThreshold <= 0 ? model.RecommendedNgThreshold : ngThreshold;
        double score = Score(model, image);
        bool ng = score >= threshold;
        return new ElUnsupervisedClsResult
        {
            Score = score,
            IsNg = ng,
            Judgment = ng ? "NG" : "OK"
        };
    }

    public static double Score(ElUnsupervisedClsModel model, ElImageSample image)
    {
        var g = ExtractGlobal(image);
        double global = Math.Clamp(ElFeatureExtractor.L2(g, model.GlobalCenter) / 1.6, 0, 1);
        double local = 0;
        var locals = ExtractLocals(image);
        if (locals.Count > 0 && model.LocalPrototypes.Count > 0)
        {
            double sum = 0;
            foreach (var feat in locals)
            {
                double best = model.LocalPrototypes.Min(p => ElFeatureExtractor.L2(feat, p));
                sum += Math.Clamp(best / 1.6, 0, 1);
            }

            local = sum / locals.Count;
        }

        return Math.Clamp(0.55 * global + 0.45 * local, 0, 1);
    }

    private static float[] ExtractGlobal(ElImageSample image)
    {
        var color = ElFeatureExtractor.ColorHist(image.Image, image.Width, image.Height, image.Channels);
        var hog = ElFeatureExtractor.Hog(image.Image, image.Width, image.Height, image.Channels);
        return ElFeatureExtractor.Concat(color, hog);
    }

    private static List<float[]> ExtractLocals(ElImageSample image)
    {
        var list = new List<float[]>();
        int patch = Math.Max(4, Math.Min(image.Width, image.Height) / 4);
        int step = Math.Max(2, patch);
        for (int y = 0; y <= image.Height - patch; y += step)
        {
            for (int x = 0; x <= image.Width - patch; x += step)
                list.Add(ElFeatureExtractor.ColorGradientTexture(image.Image, image.Width, image.Height, image.Channels, x, y, patch, patch));
        }

        return list;
    }

    private static float[] Mean(List<float[]> samples)
    {
        var c = new float[samples[0].Length];
        foreach (var s in samples)
        {
            for (int i = 0; i < c.Length; i++)
                c[i] += s[i];
        }

        for (int i = 0; i < c.Length; i++)
            c[i] /= samples.Count;
        return c;
    }
}
