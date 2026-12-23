namespace VzAiStudio.Core.Anomaly;

/// <summary>EL 輕量模組共用特徵：色彩、梯度、紋理。純 C#，無 LibTorch。</summary>
public static class ElFeatureExtractor
{
    public static float[] ColorGradientTexture(byte[] image, int width, int height, int channels, int x, int y, int w, int h)
    {
        w = Math.Max(2, w);
        h = Math.Max(2, h);
        var hist = new float[24];
        double gxSum = 0, gySum = 0, magSum = 0, magSq = 0;
        int n = 0;
        double mean = 0, m2 = 0;
        for (int yy = 0; yy < h; yy++)
        {
            int sy = Math.Clamp(y + yy, 0, height - 1);
            for (int xx = 0; xx < w; xx++)
            {
                int sx = Math.Clamp(x + xx, 0, width - 1);
                Sample(image, width, height, channels, sx, sy, out var r, out var g, out var b, out var gray);
                hist[Math.Min(7, r / 32)]++;
                hist[8 + Math.Min(7, g / 32)]++;
                hist[16 + Math.Min(7, b / 32)]++;
                Sample(image, width, height, channels, Math.Min(width - 1, sx + 1), sy, out _, out _, out _, out var gx);
                Sample(image, width, height, channels, sx, Math.Min(height - 1, sy + 1), out _, out _, out _, out var gy);
                float dx = gx - gray, dy = gy - gray;
                gxSum += dx;
                gySum += dy;
                float mag = MathF.Sqrt(dx * dx + dy * dy);
                magSum += mag;
                magSq += mag * mag;
                n++;
                double delta = gray - mean;
                mean += delta / n;
                m2 += delta * (gray - mean);
            }
        }

        if (n > 0)
        {
            for (int i = 0; i < hist.Length; i++)
                hist[i] /= n;
        }

        float var = n > 1 ? (float)(m2 / (n - 1)) : 0;
        var feat = new float[28];
        Array.Copy(hist, feat, 24);
        feat[24] = n == 0 ? 0 : (float)(magSum / n) / 255f;
        feat[25] = n == 0 ? 0 : (float)Math.Sqrt(Math.Max(0, magSq / n - (magSum / n) * (magSum / n))) / 255f;
        feat[26] = (float)mean / 255f;
        feat[27] = MathF.Sqrt(Math.Max(0, var)) / 255f;
        return feat;
    }

    public static float[] Hog(byte[] image, int width, int height, int channels, int bins = 8)
    {
        var hist = new float[bins];
        for (int y = 1; y < height - 1; y++)
        {
            for (int x = 1; x < width - 1; x++)
            {
                Sample(image, width, height, channels, x + 1, y, out _, out _, out _, out var r);
                Sample(image, width, height, channels, x - 1, y, out _, out _, out _, out var l);
                Sample(image, width, height, channels, x, y + 1, out _, out _, out _, out var d);
                Sample(image, width, height, channels, x, y - 1, out _, out _, out _, out var u);
                float gx = r - l, gy = d - u;
                float mag = MathF.Sqrt(gx * gx + gy * gy);
                float ang = MathF.Atan2(gy, gx);
                if (ang < 0) ang += MathF.PI;
                int bin = Math.Clamp((int)(ang / MathF.PI * bins), 0, bins - 1);
                hist[bin] += mag;
            }
        }

        Normalize(hist);
        return hist;
    }

    public static float[] SpatialGrid(byte[] image, int width, int height, int channels, int grid = 4)
    {
        grid = Math.Clamp(grid, 2, 8);
        var feat = new float[grid * grid * 5];
        int cw = Math.Max(1, width / grid);
        int ch = Math.Max(1, height / grid);
        int k = 0;
        for (int gy = 0; gy < grid; gy++)
        {
            for (int gx = 0; gx < grid; gx++)
            {
                int x0 = gx * cw;
                int y0 = gy * ch;
                int x1 = gx == grid - 1 ? width : x0 + cw;
                int y1 = gy == grid - 1 ? height : y0 + ch;
                double r = 0, g = 0, b = 0, edge = 0, lum = 0;
                int n = 0;
                for (int y = y0; y < y1; y++)
                {
                    for (int x = x0; x < x1; x++)
                    {
                        Sample(image, width, height, channels, x, y, out var rr, out var gg, out var bb, out var gray);
                        r += rr; g += gg; b += bb; lum += gray;
                        if (x + 1 < width)
                        {
                            Sample(image, width, height, channels, x + 1, y, out _, out _, out _, out var nx);
                            edge += Math.Abs(nx - gray);
                        }

                        n++;
                    }
                }

                n = Math.Max(1, n);
                feat[k++] = (float)(r / n / 255.0);
                feat[k++] = (float)(g / n / 255.0);
                feat[k++] = (float)(b / n / 255.0);
                feat[k++] = (float)(lum / n / 255.0);
                feat[k++] = (float)(edge / n / 255.0);
            }
        }

        return feat;
    }

    public static float[] ColorHist(byte[] image, int width, int height, int channels)
    {
        var hist = new float[24];
        int n = Math.Max(1, width * height);
        for (int i = 0; i < width * height; i++)
        {
            Sample(image, width, height, channels, i % width, i / width, out var r, out var g, out var b, out _);
            hist[Math.Min(7, r / 32)]++;
            hist[8 + Math.Min(7, g / 32)]++;
            hist[16 + Math.Min(7, b / 32)]++;
        }

        for (int i = 0; i < hist.Length; i++)
            hist[i] /= n;
        return hist;
    }

    public static float[] Concat(params float[][] parts)
    {
        int n = parts.Sum(p => p.Length);
        var dst = new float[n];
        int o = 0;
        foreach (var p in parts)
        {
            Array.Copy(p, 0, dst, o, p.Length);
            o += p.Length;
        }

        return dst;
    }

    public static double L2(float[] a, float[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        double s = 0;
        for (int i = 0; i < n; i++)
        {
            double d = a[i] - b[i];
            s += d * d;
        }

        return Math.Sqrt(s);
    }

    public static double Cosine(float[] a, float[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        double dot = 0, na = 0, nb = 0;
        for (int i = 0; i < n; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        if (na <= 1e-12 || nb <= 1e-12) return 0;
        return dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    public static void Rotate180(byte[] src, int width, int height, int channels, byte[] dst)
    {
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int si = (y * width + x) * channels;
                int di = ((height - 1 - y) * width + (width - 1 - x)) * channels;
                for (int c = 0; c < channels; c++)
                    dst[di + c] = src[si + c];
            }
        }
    }

    private static void Sample(byte[] image, int width, int height, int channels, int x, int y, out byte r, out byte g, out byte b, out byte gray)
    {
        x = Math.Clamp(x, 0, width - 1);
        y = Math.Clamp(y, 0, height - 1);
        int i = (y * width + x) * channels;
        if (channels == 1)
        {
            r = g = b = gray = image[i];
            return;
        }

        r = image[i];
        g = image[i + 1];
        b = image[i + 2];
        gray = (byte)((r * 77 + g * 150 + b * 29) >> 8);
    }

    private static void Normalize(float[] v)
    {
        double s = 0;
        foreach (var x in v) s += x * x;
        s = Math.Sqrt(s);
        if (s <= 1e-12) return;
        for (int i = 0; i < v.Length; i++)
            v[i] = (float)(v[i] / s);
    }
}
