namespace VzAiStudio.Core.AssemblyCheck;

/// <summary>EL 裝配檢查：少樣本方向梯度＋灰階原型，無 GPU 秒跑。</summary>
public static class ElAssemblyEngine
{
    public static void UnifyClassSizes(IList<ElAssemblyBox> boxes)
    {
        foreach (var group in boxes.GroupBy(b => b.ClassId))
        {
            double w = group.Average(b => b.Width);
            double h = group.Average(b => b.Height);
            foreach (var box in group)
            {
                double cx = box.X + box.Width * 0.5;
                double cy = box.Y + box.Height * 0.5;
                box.Width = w;
                box.Height = h;
                box.X = cx - w * 0.5;
                box.Y = cy - h * 0.5;
            }
        }
    }

    public static ElAssemblyModel Build(
        IReadOnlyList<(byte[] Image, int Width, int Height, int Channels, IReadOnlyList<ElAssemblyBox> Boxes)> samples,
        bool rotationAugment)
    {
        var model = new ElAssemblyModel { RotationAugment = rotationAugment };
        var scores = new List<double>();
        foreach (var sample in samples)
        {
            var boxes = sample.Boxes.Select(Clone).ToList();
            UnifyClassSizes(boxes);
            foreach (var box in boxes)
            {
                if (!model.ClassSize.ContainsKey(box.ClassId))
                    model.ClassSize[box.ClassId] = (box.Width, box.Height);
                AddPrototype(model, sample.Image, sample.Width, sample.Height, sample.Channels, box, 0);
                if (rotationAugment)
                {
                    AddPrototype(model, sample.Image, sample.Width, sample.Height, sample.Channels, box, 90);
                    AddPrototype(model, sample.Image, sample.Width, sample.Height, sample.Channels, box, 180);
                    AddPrototype(model, sample.Image, sample.Width, sample.Height, sample.Channels, box, 270);
                }

                var feat = Extract(sample.Image, sample.Width, sample.Height, sample.Channels,
                    (int)Math.Round(box.X), (int)Math.Round(box.Y),
                    Math.Max(4, (int)Math.Round(box.Width)), Math.Max(4, (int)Math.Round(box.Height)), 0);
                scores.Add(BestScore(model, box.ClassId, feat));
            }
        }

        model.RecommendedThreshold = RecommendThreshold(scores);
        return model;
    }

    public static double RecommendThreshold(IReadOnlyList<double> positiveScores)
    {
        if (positiveScores.Count == 0)
            return 0.55;
        var ordered = positiveScores.OrderBy(x => x).ToList();
        double median = ordered[ordered.Count / 2];
        double min = ordered[0];
        return Math.Clamp(Math.Min(median * 0.85, min * 0.92), 0.35, 0.9);
    }

    public static ElAssemblyInferResult Infer(
        ElAssemblyModel model,
        ElAssemblyDocument document,
        byte[] image,
        int width,
        int height,
        int channels,
        string viewId = "full")
    {
        double threshold = document.ScoreThreshold <= 0 ? model.RecommendedThreshold : document.ScoreThreshold;
        var detections = new List<ElAssemblyBox>();
        // System.Text.Json 預設不序列化 ValueTuple 欄位，讀回舊模型時 ClassSize 寬高可能為 0；以原型尺寸補齊。
        var sizes = new Dictionary<byte, (double Width, double Height)>();
        foreach (var kv in model.ClassSize)
        {
            double w = kv.Value.Width, h = kv.Value.Height;
            if (w <= 0 || h <= 0)
            {
                var proto = model.Prototypes.FirstOrDefault(p => p.ClassId == kv.Key && p.Width > 0 && p.Height > 0);
                if (proto is not null)
                {
                    w = proto.Width;
                    h = proto.Height;
                }
            }
            sizes[kv.Key] = (w, h);
        }
        foreach (var proto in model.Prototypes)
        {
            if (!sizes.ContainsKey(proto.ClassId) && proto.Width > 0 && proto.Height > 0)
                sizes[proto.ClassId] = (proto.Width, proto.Height);
        }

        foreach (var size in sizes)
        {
            int tw = Math.Max(4, (int)Math.Round(size.Value.Width));
            int th = Math.Max(4, (int)Math.Round(size.Value.Height));
            int step = Math.Max(2, Math.Min(tw, th) / 3);
            var candidates = new List<ElAssemblyBox>();
            for (int y = 0; y <= height - th; y += step)
            for (int x = 0; x <= width - tw; x += step)
            {
                var probe = Extract(image, width, height, channels, x, y, tw, th, 0);
                double score = BestScore(model, size.Key, probe);
                if (score < threshold)
                    continue;
                candidates.Add(new ElAssemblyBox
                {
                    ClassId = size.Key,
                    X = x,
                    Y = y,
                    Width = tw,
                    Height = th,
                    Score = score,
                    ViewId = viewId
                });
            }

            foreach (var hit in candidates.OrderByDescending(c => c.Score))
            {
                if (detections.Any(d => d.ClassId == hit.ClassId && Overlaps(d, hit)))
                    continue;
                detections.Add(hit);
            }
        }

        var result = new ElAssemblyInferResult { Detections = detections, UsedThreshold = threshold, Ok = true };
        foreach (var rule in document.Rules.Where(r => string.IsNullOrWhiteSpace(r.ViewId) || string.Equals(r.ViewId, viewId, StringComparison.OrdinalIgnoreCase)))
        {
            int count = detections.Count(d => d.ClassId == rule.ClassId);
            if (count < rule.MinCount || count > rule.MaxCount)
            {
                result.Ok = false;
                result.Details.Add($"類別 {rule.Name}（{rule.ClassId}）數量 {count} 不在 [{rule.MinCount},{rule.MaxCount}]");
            }
        }

        if (result.Details.Count == 0)
            result.Details.Add("全部類別數量落在範圍內，判定 OK。");
        return result;
    }

    private static void AddPrototype(ElAssemblyModel model, byte[] image, int width, int height, int channels, ElAssemblyBox box, double angle)
    {
        int tw = Math.Max(4, (int)Math.Round(box.Width));
        int th = Math.Max(4, (int)Math.Round(box.Height));
        int x = (int)Math.Round(box.X);
        int y = (int)Math.Round(box.Y);
        var feat = Extract(image, width, height, channels, x, y, tw, th, angle);
        model.Prototypes.Add(new ElAssemblyPrototype
        {
            ClassId = box.ClassId,
            Width = tw,
            Height = th,
            Hog = feat.Hog,
            Gray = feat.Gray
        });
    }

    private static double BestScore(ElAssemblyModel model, byte classId, (float[] Hog, float[] Gray) probe)
    {
        double best = 0;
        foreach (var p in model.Prototypes.Where(x => x.ClassId == classId))
            best = Math.Max(best, 0.65 * Cosine(p.Hog, probe.Hog) + 0.35 * Cosine(p.Gray, probe.Gray));
        return best;
    }

    private static (float[] Hog, float[] Gray) Extract(byte[] image, int width, int height, int channels, int x, int y, int tw, int th, double angle)
    {
        var gray = new float[tw * th];
        for (int yy = 0; yy < th; yy++)
        for (int xx = 0; xx < tw; xx++)
        {
            int sx = x + xx, sy = y + yy;
            if (angle != 0)
            {
                double rad = angle * Math.PI / 180.0;
                double cx = tw * 0.5, cy = th * 0.5;
                double dx = xx - cx, dy = yy - cy;
                sx = x + (int)Math.Round(cx + dx * Math.Cos(rad) - dy * Math.Sin(rad));
                sy = y + (int)Math.Round(cy + dx * Math.Sin(rad) + dy * Math.Cos(rad));
            }

            sx = Math.Clamp(sx, 0, width - 1);
            sy = Math.Clamp(sy, 0, height - 1);
            int i = sy * width + sx;
            gray[yy * tw + xx] = channels == 1 ? image[i] : (image[i * 3] * 77 + image[i * 3 + 1] * 150 + image[i * 3 + 2] * 29) / 256f;
        }

        // 灰階正規化，降低亮度線性變化影響。
        float mean = gray.Average();
        float std = MathF.Sqrt(gray.Select(v => (v - mean) * (v - mean)).Average() + 1e-6f);
        for (int i = 0; i < gray.Length; i++)
            gray[i] = (gray[i] - mean) / std;

        var hog = new float[8];
        for (int yy = 1; yy < th - 1; yy++)
        for (int xx = 1; xx < tw - 1; xx++)
        {
            float gx = gray[yy * tw + xx + 1] - gray[yy * tw + xx - 1];
            float gy = gray[(yy + 1) * tw + xx] - gray[(yy - 1) * tw + xx];
            float mag = MathF.Sqrt(gx * gx + gy * gy);
            if (mag < 1e-4)
                continue;
            double ang = Math.Atan2(gy, gx);
            int bin = ((int)Math.Floor((ang + Math.PI) / (Math.PI / 4.0))) % 8;
            hog[bin] += mag;
        }

        float hogNorm = MathF.Sqrt(hog.Sum(v => v * v) + 1e-6f);
        for (int i = 0; i < hog.Length; i++)
            hog[i] /= hogNorm;
        return (hog, gray);
    }

    private static double Cosine(float[] a, float[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        double dot = 0, na = 0, nb = 0;
        for (int i = 0; i < n; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        return na <= 1e-12 || nb <= 1e-12 ? 0 : dot / Math.Sqrt(na * nb);
    }

    private static bool Overlaps(ElAssemblyBox a, ElAssemblyBox b)
    {
        double ax1 = a.X + a.Width, ay1 = a.Y + a.Height;
        double bx1 = b.X + b.Width, by1 = b.Y + b.Height;
        double iw = Math.Max(0, Math.Min(ax1, bx1) - Math.Max(a.X, b.X));
        double ih = Math.Max(0, Math.Min(ay1, by1) - Math.Max(a.Y, b.Y));
        double inter = iw * ih;
        double uni = a.Width * a.Height + b.Width * b.Height - inter;
        return uni > 1e-6 && inter / uni >= 0.3;
    }

    private static ElAssemblyBox Clone(ElAssemblyBox b) => new()
    {
        Id = b.Id,
        ClassId = b.ClassId,
        X = b.X,
        Y = b.Y,
        Width = b.Width,
        Height = b.Height,
        Score = b.Score,
        ViewId = b.ViewId
    };
}

