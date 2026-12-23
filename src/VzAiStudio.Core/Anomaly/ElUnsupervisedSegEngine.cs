namespace VzAiStudio.Core.Anomaly;

public sealed class ElUnsupervisedSegConfig
{
    public int RepresentativeCount { get; set; } = 8;
    public int Fineness { get; set; } = 2;
    public int RegistrationError { get; set; } = 2;
    public double PixelScoreThreshold { get; set; } = 0.45;
    public double RegionScoreThreshold { get; set; } = 0.45;

    public void Clamp()
    {
        RepresentativeCount = Math.Clamp(RepresentativeCount, 1, 64);
        Fineness = Math.Clamp(Fineness, 1, 8);
        RegistrationError = Math.Clamp(RegistrationError, 0, 32);
        PixelScoreThreshold = Math.Clamp(PixelScoreThreshold, 0, 1);
        RegionScoreThreshold = Math.Clamp(RegionScoreThreshold, 0, 1);
    }
}

public sealed class ElPatchPrototype
{
    public int Scale { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public float[] Feature { get; set; } = [];
}

public sealed class ElUnsupervisedSegModel
{
    public int PatchSize { get; set; } = 8;
    public int RepresentativeCount { get; set; }
    public int Fineness { get; set; }
    public List<ElPatchPrototype> Prototypes { get; set; } = [];
    public double RecommendedPixelThreshold { get; set; } = 0.45;
}

public sealed class ElImageSample
{
    public string ImageId { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public int Channels { get; set; } = 3;
    public byte[] Image { get; set; } = [];
}

/// <summary>
/// EL 非監督分割：多尺度 Patch 特徵原型庫。純 CPU，5～10 張 OK 圖即可建模。
/// 視圖配準誤差以鄰域滑窗最小距離容錯。調整像素／區域閾值即時重算，不重建模。
/// </summary>
public static class ElUnsupervisedSegEngine
{
    public static ElUnsupervisedSegModel Build(IReadOnlyList<ElImageSample> okImages, ElUnsupervisedSegConfig config)
    {
        ArgumentNullException.ThrowIfNull(okImages);
        config.Clamp();
        if (okImages.Count == 0)
            throw new InvalidOperationException("EL 非監督分割至少需要 1 張 OK 圖。");

        int patch = Math.Max(4, 16 / config.Fineness);
        var all = new List<ElPatchPrototype>();
        int[] scales = config.Fineness >= 3 ? [patch, patch * 2] : [patch];
        foreach (var img in okImages)
        {
            foreach (int scale in scales)
            {
                int step = Math.Max(2, scale / 2);
                for (int y = 0; y <= img.Height - scale; y += step)
                {
                    for (int x = 0; x <= img.Width - scale; x += step)
                    {
                        all.Add(new ElPatchPrototype
                        {
                            Scale = scale,
                            X = x,
                            Y = y,
                            Feature = ElFeatureExtractor.ColorGradientTexture(img.Image, img.Width, img.Height, img.Channels, x, y, scale, scale)
                        });
                    }
                }
            }
        }

        var selected = SelectRepresentatives(all, config.RepresentativeCount);
        var model = new ElUnsupervisedSegModel
        {
            PatchSize = patch,
            RepresentativeCount = config.RepresentativeCount,
            Fineness = config.Fineness,
            Prototypes = selected
        };

        var scores = new List<double>();
        foreach (var img in okImages)
        {
            var map = InferScoreMap(model, img, config.RegistrationError);
            scores.Add(Percentile(map, 0.95));
        }

        model.RecommendedPixelThreshold = scores.Count == 0 ? 0.45 : Math.Clamp(scores.Average() * 1.15, 0.15, 0.9);
        return model;
    }

    public static float[] InferScoreMap(ElUnsupervisedSegModel model, ElImageSample image, int registrationError)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(image);
        int w = image.Width, h = image.Height;
        var scores = new float[w * h];
        var counts = new int[w * h];
        int patch = Math.Max(4, model.PatchSize);
        int step = Math.Max(2, patch / 2);
        int radius = Math.Max(0, registrationError);
        for (int y = 0; y <= h - patch; y += step)
        {
            for (int x = 0; x <= w - patch; x += step)
            {
                var feat = ElFeatureExtractor.ColorGradientTexture(image.Image, w, h, image.Channels, x, y, patch, patch);
                double best = double.MaxValue;
                foreach (var proto in model.Prototypes)
                {
                    // 鄰域滑窗：允許原型位置在配準誤差範圍內平移後再比對。
                    for (int dy = -radius; dy <= radius; dy += Math.Max(1, radius == 0 ? 1 : radius))
                    {
                        for (int dx = -radius; dx <= radius; dx += Math.Max(1, radius == 0 ? 1 : radius))
                        {
                            int px = Math.Clamp(x + dx, 0, Math.Max(0, w - patch));
                            int py = Math.Clamp(y + dy, 0, Math.Max(0, h - patch));
                            var shifted = (dx == 0 && dy == 0)
                                ? feat
                                : ElFeatureExtractor.ColorGradientTexture(image.Image, w, h, image.Channels, px, py, patch, patch);
                            best = Math.Min(best, ElFeatureExtractor.L2(shifted, proto.Feature));
                        }
                    }

                    best = Math.Min(best, ElFeatureExtractor.L2(feat, proto.Feature));
                }

                float score = (float)Math.Clamp(best / 1.8, 0, 1);
                for (int yy = y; yy < y + patch && yy < h; yy++)
                {
                    for (int xx = x; xx < x + patch && xx < w; xx++)
                    {
                        int i = yy * w + xx;
                        scores[i] += score;
                        counts[i]++;
                    }
                }
            }
        }

        for (int i = 0; i < scores.Length; i++)
            scores[i] = counts[i] == 0 ? 0 : scores[i] / counts[i];
        return scores;
    }

    public static UnsupervisedSegPostResult ApplyThresholds(float[] scores, int width, int height, ElUnsupervisedSegConfig config)
    {
        config.Clamp();
        var infer = new UnsupervisedSegInferConfig
        {
            PixelThreshold = config.PixelScoreThreshold,
            RegionThreshold = config.RegionScoreThreshold,
            MinDefectDiameter = 1,
            LogicDefect = false
        };
        return UnsupervisedSegPostProcess.Apply(scores, width, height, infer);
    }

    private static List<ElPatchPrototype> SelectRepresentatives(List<ElPatchPrototype> all, int count)
    {
        if (all.Count <= count)
            return all;
        var selected = new List<ElPatchPrototype> { all[0] };
        while (selected.Count < count)
        {
            ElPatchPrototype? best = null;
            double bestDist = -1;
            foreach (var cand in all)
            {
                double min = selected.Min(s => ElFeatureExtractor.L2(s.Feature, cand.Feature));
                if (min > bestDist)
                {
                    bestDist = min;
                    best = cand;
                }
            }

            if (best is null) break;
            selected.Add(best);
        }

        return selected;
    }

    private static double Percentile(float[] values, double p)
    {
        if (values.Length == 0) return 0;
        var ordered = values.OrderBy(v => v).ToArray();
        int i = Math.Clamp((int)Math.Ceiling(p * ordered.Length) - 1, 0, ordered.Length - 1);
        return ordered[i];
    }
}
