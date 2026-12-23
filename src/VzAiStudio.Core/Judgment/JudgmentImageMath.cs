namespace VzAiStudio.Core.Judgment;

/// <summary>
/// 綜合判定影像計算：平均灰階、對比度、相對灰度。
/// </summary>
public static class JudgmentImageMath
{
    public static double MeanGray(JudgmentImage image, IReadOnlyList<int>? pixelIndices = null, JudgmentRegion? region = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.GrayPixels.Length == 0 || image.Width <= 0 || image.Height <= 0)
            return 0;

        if (pixelIndices is { Count: > 0 })
        {
            double sum = 0;
            int n = 0;
            foreach (var i in pixelIndices)
            {
                if ((uint)i < (uint)image.GrayPixels.Length)
                {
                    sum += image.GrayPixels[i];
                    n++;
                }
            }

            return n == 0 ? 0 : sum / n;
        }

        if (region is not null)
            return MeanGrayInBox(image, region.X, region.Y, region.Width, region.Height);

        double all = 0;
        foreach (var g in image.GrayPixels)
            all += g;
        return all / image.GrayPixels.Length;
    }

    /// <summary>區域對比度：區域內灰階標準差。</summary>
    public static double Contrast(JudgmentImage image, JudgmentRegion region)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(region);
        var samples = CollectSamples(image, region);
        if (samples.Count == 0)
            return 0;
        double mean = samples.Average();
        double var = samples.Sum(v => (v - mean) * (v - mean)) / samples.Count;
        return Math.Sqrt(var);
    }

    /// <summary>相對灰度：區域平均灰階減去周邊背景平均灰階。</summary>
    public static double RelativeGray(JudgmentImage image, JudgmentRegion region, int margin = 6)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(region);
        double inner = MeanGray(image, region.PixelIndices.Count > 0 ? region.PixelIndices : null, region);
        double background = MeanBackground(image, region, Math.Max(1, margin));
        return inner - background;
    }

    public static void FillRegionStats(JudgmentImage image, JudgmentRegion region)
    {
        if (region.PixelIndices.Count == 0 && region.Width > 0 && region.Height > 0)
        {
            int x0 = Math.Clamp((int)Math.Floor(region.X), 0, Math.Max(0, image.Width - 1));
            int y0 = Math.Clamp((int)Math.Floor(region.Y), 0, Math.Max(0, image.Height - 1));
            int x1 = Math.Clamp((int)Math.Ceiling(region.X + region.Width), 0, image.Width);
            int y1 = Math.Clamp((int)Math.Ceiling(region.Y + region.Height), 0, image.Height);
            for (int y = y0; y < y1; y++)
            {
                for (int x = x0; x < x1; x++)
                    region.PixelIndices.Add(y * image.Width + x);
            }
        }

        if (region.Area <= 0)
            region.Area = region.PixelIndices.Count > 0 ? region.PixelIndices.Count : Math.Max(0, region.Width * region.Height);

        if (region.LongSide <= 0 || region.ShortSide <= 0)
        {
            var sides = JudgmentGeometry.SideLengths(region.Width, region.Height);
            region.LongSide = sides.LongSide;
            region.ShortSide = sides.ShortSide;
        }

        if (region.Perimeter <= 0)
        {
            region.Perimeter = region.Contour.Count >= 3
                ? JudgmentGeometry.Perimeter(region.Contour)
                : 2 * (Math.Max(1, region.Width) + Math.Max(1, region.Height));
        }

        if (region.Roundness <= 0)
            region.Roundness = JudgmentGeometry.Roundness(region.Area, region.Perimeter);

        bool hasImage = image.GrayPixels.Any(v => v != 0);
        if (hasImage || region.MeanGray == 0)
            region.MeanGray = MeanGray(image, region.PixelIndices.Count > 0 ? region.PixelIndices : null, region);
        if (hasImage || region.Contrast == 0)
            region.Contrast = Contrast(image, region);
        if (hasImage || region.RelativeGray == 0)
            region.RelativeGray = RelativeGray(image, region);
        if (region.CenterX == 0 && region.CenterY == 0)
        {
            region.CenterX = region.X + region.Width * 0.5;
            region.CenterY = region.Y + region.Height * 0.5;
        }
    }

    private static double MeanGrayInBox(JudgmentImage image, double x, double y, double w, double h)
    {
        int x0 = Math.Clamp((int)Math.Floor(x), 0, Math.Max(0, image.Width - 1));
        int y0 = Math.Clamp((int)Math.Floor(y), 0, Math.Max(0, image.Height - 1));
        int x1 = Math.Clamp((int)Math.Ceiling(x + Math.Max(1, w)), 0, image.Width);
        int y1 = Math.Clamp((int)Math.Ceiling(y + Math.Max(1, h)), 0, image.Height);
        double sum = 0;
        int n = 0;
        for (int yy = y0; yy < y1; yy++)
        {
            for (int xx = x0; xx < x1; xx++)
            {
                sum += image.GetGray(xx, yy);
                n++;
            }
        }

        return n == 0 ? 0 : sum / n;
    }

    private static List<double> CollectSamples(JudgmentImage image, JudgmentRegion region)
    {
        var samples = new List<double>();
        if (region.PixelIndices.Count > 0)
        {
            foreach (var i in region.PixelIndices)
            {
                if ((uint)i < (uint)image.GrayPixels.Length)
                    samples.Add(image.GrayPixels[i]);
            }

            return samples;
        }

        int x0 = Math.Clamp((int)Math.Floor(region.X), 0, Math.Max(0, image.Width - 1));
        int y0 = Math.Clamp((int)Math.Floor(region.Y), 0, Math.Max(0, image.Height - 1));
        int x1 = Math.Clamp((int)Math.Ceiling(region.X + Math.Max(1, region.Width)), 0, image.Width);
        int y1 = Math.Clamp((int)Math.Ceiling(region.Y + Math.Max(1, region.Height)), 0, image.Height);
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
                samples.Add(image.GetGray(x, y));
        }

        return samples;
    }

    private static double MeanBackground(JudgmentImage image, JudgmentRegion region, int margin)
    {
        int x0 = Math.Clamp((int)Math.Floor(region.X) - margin, 0, Math.Max(0, image.Width - 1));
        int y0 = Math.Clamp((int)Math.Floor(region.Y) - margin, 0, Math.Max(0, image.Height - 1));
        int x1 = Math.Clamp((int)Math.Ceiling(region.X + Math.Max(1, region.Width)) + margin, 0, image.Width);
        int y1 = Math.Clamp((int)Math.Ceiling(region.Y + Math.Max(1, region.Height)) + margin, 0, image.Height);
        int ix0 = Math.Clamp((int)Math.Floor(region.X), 0, image.Width);
        int iy0 = Math.Clamp((int)Math.Floor(region.Y), 0, image.Height);
        int ix1 = Math.Clamp((int)Math.Ceiling(region.X + Math.Max(1, region.Width)), 0, image.Width);
        int iy1 = Math.Clamp((int)Math.Ceiling(region.Y + Math.Max(1, region.Height)), 0, image.Height);

        double sum = 0;
        int n = 0;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                if (x >= ix0 && x < ix1 && y >= iy0 && y < iy1)
                    continue;
                sum += image.GetGray(x, y);
                n++;
            }
        }

        return n == 0 ? MeanGray(image) : sum / n;
    }
}
