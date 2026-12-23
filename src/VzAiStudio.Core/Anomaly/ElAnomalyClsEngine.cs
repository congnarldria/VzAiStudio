namespace VzAiStudio.Core.Anomaly;

public sealed class ElAnomalyClsModel
{
    public float[] Prototype { get; set; } = [];
    public List<float[]> OkVectors { get; set; } = [];
    public double RecommendedThreshold { get; set; } = 0.45;
    public int Grid { get; set; } = 4;
}

public sealed class ElAnomalyClsResult
{
    public double Score { get; set; }
    public double NormalScore { get; set; }
    public string Judgment { get; set; } = "OK";
    public bool IsNg { get; set; }
}

/// <summary>
/// EL 異常分類：分塊空間網格結構特徵。能抓出整圖顏色差不多但局部位置換料／缺件。
/// 輸出 OK／NG 以及正常結果得分 NormalScore。閾值 0 使用自動推薦值。
/// </summary>
public static class ElAnomalyClsEngine
{
    public static ElAnomalyClsModel Build(IReadOnlyList<ElImageSample> okImages, int grid = 4)
    {
        if (okImages is null || okImages.Count == 0)
            throw new InvalidOperationException("EL 異常分類至少需要 1 張 OK 圖。");
        grid = Math.Clamp(grid, 2, 8);
        var vectors = okImages.Select(img => ElFeatureExtractor.SpatialGrid(img.Image, img.Width, img.Height, img.Channels, grid)).ToList();
        var model = new ElAnomalyClsModel
        {
            Grid = grid,
            OkVectors = vectors,
            Prototype = Mean(vectors)
        };
        var scores = okImages.Select(img => Score(model, img)).OrderBy(x => x).ToList();
        int idx = Math.Clamp((int)Math.Ceiling(0.99 * scores.Count) - 1, 0, scores.Count - 1);
        model.RecommendedThreshold = Math.Clamp(scores[idx] * 1.1 + 0.03, 0.12, 0.9);
        return model;
    }

    public static ElAnomalyClsResult Infer(ElAnomalyClsModel model, ElImageSample image, double threshold)
    {
        double t = threshold <= 0 ? model.RecommendedThreshold : threshold;
        double score = Score(model, image);
        bool ng = score >= t;
        return new ElAnomalyClsResult
        {
            Score = score,
            NormalScore = Math.Clamp(1.0 - score, 0, 1),
            IsNg = ng,
            Judgment = ng ? "NG" : "OK"
        };
    }

    public static double Score(ElAnomalyClsModel model, ElImageSample image)
    {
        var feat = ElFeatureExtractor.SpatialGrid(image.Image, image.Width, image.Height, image.Channels, model.Grid);
        double best = model.OkVectors.Count == 0
            ? ElFeatureExtractor.L2(feat, model.Prototype)
            : model.OkVectors.Min(v => ElFeatureExtractor.L2(feat, v));
        // 位置敏感：逐格距離取高分位，局部換料會拉高分數。
        int cells = model.Grid * model.Grid;
        var cellDist = new double[cells];
        int stride = 5;
        for (int c = 0; c < cells; c++)
        {
            double min = double.MaxValue;
            foreach (var ok in model.OkVectors.DefaultIfEmpty(model.Prototype))
            {
                double d = 0;
                for (int k = 0; k < stride; k++)
                {
                    double diff = feat[c * stride + k] - ok[c * stride + k];
                    d += diff * diff;
                }

                min = Math.Min(min, Math.Sqrt(d));
            }

            cellDist[c] = min;
        }

        Array.Sort(cellDist);
        double p90 = cellDist[Math.Clamp((int)(0.9 * (cells - 1)), 0, cells - 1)];
        double fused = 0.45 * Math.Clamp(best / 1.4, 0, 1) + 0.55 * Math.Clamp(p90 / 0.55, 0, 1);
        return Math.Clamp(fused, 0, 1);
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
