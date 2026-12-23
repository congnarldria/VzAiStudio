namespace VzAiStudio.Core.Ocr;

/// <summary>EL OCR：少樣本方向梯度＋灰階正規化原型庫，無顯卡秒跑。</summary>
public static class ElOcrEngine
{
    public static ElOcrModel Build(
        IReadOnlyList<(byte[] Image, int Width, int Height, int Channels, IReadOnlyList<OcrCharBox> Boxes)> samples,
        OcrPolarity polarity,
        bool rotationAugment)
    {
        var model = new ElOcrModel { Polarity = polarity };
        var scores = new List<double>();
        foreach (var sample in samples)
        {
            var prepared = ApplyPolarity(sample.Image, polarity);
            foreach (var box in sample.Boxes)
            {
                Add(model, prepared, sample.Width, sample.Height, sample.Channels, box, 0);
                if (rotationAugment)
                {
                    Add(model, prepared, sample.Width, sample.Height, sample.Channels, box, 8);
                    Add(model, prepared, sample.Width, sample.Height, sample.Channels, box, -8);
                }

                var feat = Extract(prepared, sample.Width, sample.Height, sample.Channels,
                    (int)box.X, (int)box.Y, Math.Max(4, (int)Math.Round(box.Width)), Math.Max(4, (int)Math.Round(box.Height)));
                double best = 0;
                foreach (var p in model.Prototypes)
                    best = Math.Max(best, 0.65 * Cosine(p.Hog, feat.Hog) + 0.35 * Cosine(p.Gray, feat.Gray));
                scores.Add(best);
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

    public static List<OcrCharBox> Infer(
        ElOcrModel model,
        ElOcrDocument document,
        byte[] image,
        int width,
        int height,
        int channels)
    {
        double threshold = document.ScoreThreshold <= 0 ? model.RecommendedThreshold : document.ScoreThreshold;
        var prepared = ApplyPolarity(image, document.Polarity);
        var hits = new List<OcrCharBox>();
        int tw = 16, th = 24;
        if (document.Images.Values.SelectMany(i => i.Views.Values).SelectMany(v => v.Boxes).Any())
        {
            var boxes = document.Images.Values.SelectMany(i => i.Views.Values).SelectMany(v => v.Boxes).ToList();
            tw = Math.Max(4, (int)Math.Round(boxes.Average(b => b.Width)));
            th = Math.Max(4, (int)Math.Round(boxes.Average(b => b.Height)));
        }

        int step = Math.Max(3, Math.Min(tw, th) / 3);
        for (int y = 0; y <= height - th; y += step)
        for (int x = 0; x <= width - tw; x += step)
        {
            var feat = Extract(prepared, width, height, channels, x, y, tw, th);
            ElOcrPrototype? best = null;
            double bestScore = 0;
            foreach (var p in model.Prototypes)
            {
                double s = 0.65 * Cosine(p.Hog, feat.Hog) + 0.35 * Cosine(p.Gray, feat.Gray);
                if (s > bestScore)
                {
                    bestScore = s;
                    best = p;
                }
            }

            if (best is null || bestScore < threshold)
                continue;
            var cls = document.Palette.Classes.FirstOrDefault(c => c.Id == best.ClassId);
            if (cls is not null && !cls.Enabled)
                continue;
            hits.Add(new OcrCharBox
            {
                ClassId = best.ClassId,
                Text = best.Character,
                X = x,
                Y = y,
                Width = tw,
                Height = th,
                Score = bestScore
            });
        }

        return OcrPaletteService.FilterDisabled(document.Palette, Nms(hits));
    }

    public static byte[] ApplyPolarity(byte[] image, OcrPolarity polarity)
    {
        if (polarity != OcrPolarity.WhiteBackgroundBlackText)
            return image;
        var inv = new byte[image.Length];
        for (int i = 0; i < image.Length; i++)
            inv[i] = (byte)(255 - image[i]);
        return inv;
    }

    private static void Add(ElOcrModel model, byte[] image, int width, int height, int channels, OcrCharBox box, double angle)
    {
        int tw = Math.Max(4, (int)Math.Round(box.Width));
        int th = Math.Max(4, (int)Math.Round(box.Height));
        var feat = Extract(image, width, height, channels, (int)box.X, (int)box.Y, tw, th, angle);
        model.Prototypes.Add(new ElOcrPrototype
        {
            ClassId = box.ClassId,
            Character = box.Text,
            Hog = feat.Hog,
            Gray = feat.Gray
        });
    }

    private static (float[] Hog, float[] Gray) Extract(byte[] image, int width, int height, int channels, int x, int y, int tw, int th, double angle = 0)
    {
        const int nw = 16, nh = 24;
        var gray = new float[nw * nh];
        for (int yy = 0; yy < nh; yy++)
        for (int xx = 0; xx < nw; xx++)
        {
            int sx = x + xx * tw / nw;
            int sy = y + yy * th / nh;
            if (angle != 0)
            {
                double rad = angle * Math.PI / 180.0;
                double cx = nw * 0.5, cy = nh * 0.5;
                double dx = xx - cx, dy = yy - cy;
                sx = x + (int)Math.Round((cx + dx * Math.Cos(rad) - dy * Math.Sin(rad)) * tw / nw);
                sy = y + (int)Math.Round((cy + dx * Math.Sin(rad) + dy * Math.Cos(rad)) * th / nh);
            }

            sx = Math.Clamp(sx, 0, width - 1);
            sy = Math.Clamp(sy, 0, height - 1);
            int i = sy * width + sx;
            gray[yy * nw + xx] = channels == 1 ? image[Math.Min(i, image.Length - 1)] :
                (image[Math.Min(i * 3, image.Length - 3)] * 77 + image[Math.Min(i * 3 + 1, image.Length - 2)] * 150 + image[Math.Min(i * 3 + 2, image.Length - 1)] * 29) / 256f;
        }

        float mean = gray.Average();
        float std = MathF.Sqrt(gray.Select(v => (v - mean) * (v - mean)).Average() + 1e-6f);
        for (int i = 0; i < gray.Length; i++)
            gray[i] = (gray[i] - mean) / std;
        var hog = new float[8];
        for (int yy = 1; yy < nh - 1; yy++)
        for (int xx = 1; xx < nw - 1; xx++)
        {
            float gx = gray[yy * nw + xx + 1] - gray[yy * nw + xx - 1];
            float gy = gray[(yy + 1) * nw + xx] - gray[(yy - 1) * nw + xx];
            float mag = MathF.Sqrt(gx * gx + gy * gy);
            int bin = ((int)Math.Floor((Math.Atan2(gy, gx) + Math.PI) / (Math.PI / 4.0))) % 8;
            hog[bin] += mag;
        }

        float n = MathF.Sqrt(hog.Sum(v => v * v) + 1e-6f);
        for (int i = 0; i < hog.Length; i++)
            hog[i] /= n;
        return (hog, gray);
    }

    private static List<OcrCharBox> Nms(List<OcrCharBox> hits)
    {
        var kept = new List<OcrCharBox>();
        foreach (var h in hits.OrderByDescending(x => x.Score))
        {
            if (kept.Any(k => Math.Abs(k.CenterX - h.CenterX) < 8 && Math.Abs(k.CenterY - h.CenterY) < 10))
                continue;
            kept.Add(h);
        }

        return kept;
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
}
