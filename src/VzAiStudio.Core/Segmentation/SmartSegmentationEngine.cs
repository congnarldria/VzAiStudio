namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 第 6 階段純影像智能標注引擎。不依賴訓練模型。
/// 結合色彩距離、邊界梯度阻尼的多源測地距離競爭分割，再可選填孔與平滑。
/// 後續第 7／8 階段可改接模型輔助提案，只要實作 <see cref="ISmartSegmentationProvider"/>。
/// </summary>
public sealed class SmartSegmentationEngine : ISmartSegmentationProvider
{
    public const string AlgorithmDescription =
        "目前為純影像演算法智能標注（不依賴訓練模型）；後續第 7／8 階段訓練模型後可擴充模型輔助提案。";

    /// <summary>分割標注視窗提示列顯示的智能標注使用步驟與顏色約定。</summary>
    public const string UsageHint =
        "智能標注：先用上方「增加筆」／「刪除筆」標記前景與背景，再按「預覽智能標注」與「套用智能標注」；" +
        "增加筆筆劃顯示為綠色實線，刪除筆筆劃顯示為琥珀色虛線。套用後仍需按上方「保存」才會存檔。" +
        AlgorithmDescription;

    public string Description => AlgorithmDescription;
    public bool RequiresTrainedModel => false;

    public SmartSegmentationPreview Preview(
        RgbImageBuffer image,
        IReadOnlyList<SmartAnnotationStroke> strokes,
        bool fillHoles,
        bool smooth,
        MaskRect? roi = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        strokes ??= [];
        var fg = Rasterize(image.Width, image.Height, strokes.Where(s => s.Kind == SmartStrokeKind.Foreground));
        var bg = Rasterize(image.Width, image.Height, strokes.Where(s => s.Kind == SmartStrokeKind.Background));
        if (!HasAny(fg))
        {
            return new SmartSegmentationPreview
            {
                Success = false,
                Message = "請先用上方工具列的「增加筆」在缺陷上畫幾筆（一般畫筆塗的缺陷標注不會當成智能標注筆劃），再按「預覽智能標注」。",
                Width = image.Width,
                Height = image.Height,
                Mask = new byte[image.Width * image.Height]
            };
        }

        var bounds = roi is { } r
            ? MaskRect.ClampTo(r.X, r.Y, r.Width, r.Height, image.Width, image.Height)
            : new MaskRect(0, 0, image.Width, image.Height);

        var gradient = ComputeGradient(image);
        double contrast = Mean(gradient);
        bool lowContrast = contrast < 4.0 && ColorVariance(image) < 18.0;
        var fgDist = Geodesic(image, gradient, fg, bounds);
        var bgDist = HasAny(bg) ? Geodesic(image, gradient, bg, bounds) : null;
        MeanColor(image, fg, out var fgR, out var fgG, out var fgB);
        double colorGate = lowContrast ? 512 : Math.Max(28.0, SeedColorSpread(image, fg) * 2.4 + 18.0);

        var mask = new byte[image.Width * image.Height];
        double maxFgCost = EstimateGrowthCap(fg, image.Width, image.Height, lowContrast);
        int selected = 0;
        for (int y = bounds.Y; y < bounds.Bottom; y++)
        {
            for (int x = bounds.X; x < bounds.Right; x++)
            {
                int i = y * image.Width + x;
                if (bg[i])
                    continue;
                if (fg[i])
                {
                    mask[i] = 1;
                    selected++;
                    continue;
                }

                float dFg = fgDist[i];
                if (float.IsPositiveInfinity(dFg) || dFg > maxFgCost)
                    continue;
                if (bgDist is not null)
                {
                    float dBg = bgDist[i];
                    if (!float.IsPositiveInfinity(dBg) && dBg <= dFg)
                        continue;
                }

                // 有明顯對比時，再用前景種子平均色把關，避免越過清楚邊界。
                if (!lowContrast && image.ColorDistance(x, y, fgR, fgG, fgB) > colorGate)
                    continue;

                mask[i] = 1;
                selected++;
            }
        }

        if (fillHoles)
        {
            MagicWandEngine.FillHoles(mask, image.Width, image.Height, bounds);
            selected = Count(mask);
        }

        if (smooth)
        {
            mask = Smooth(mask, image.Width, image.Height, bounds, bg);
            selected = Count(mask);
        }

        return new SmartSegmentationPreview
        {
            Success = true,
            Message = $"已產生智能標注預覽，選取 {selected} 像素。",
            Mask = mask,
            Width = image.Width,
            Height = image.Height,
            SelectedPixels = selected
        };
    }

    public static bool[] Rasterize(int width, int height, IEnumerable<SmartAnnotationStroke> strokes)
    {
        var canvas = new MaskCanvas(width, height);
        var clip = MaskClip.Full(width, height);
        foreach (var stroke in strokes)
        {
            int radius = Math.Max(1, stroke.Radius);
            int size = radius * 2 + 1;
            if (stroke.Points.Count == 0)
                continue;
            BrushStampEngine.StampPolyline(canvas, AnnotationLayerType.FocusLearning, stroke.Points, size,
                BrushShape.Circle, 1, clip, erase: false, eraseOnlyClass: null);
        }

        var bits = new bool[width * height];
        for (int i = 0; i < bits.Length; i++)
            bits[i] = canvas.Focus[i] != 0;
        return bits;
    }

    private static float[] Geodesic(RgbImageBuffer image, float[] gradient, bool[] seeds, MaskRect bounds)
    {
        int n = image.Width * image.Height;
        var dist = new float[n];
        Array.Fill(dist, float.PositiveInfinity);
        var pq = new PriorityQueue<int, float>();
        for (int y = bounds.Y; y < bounds.Bottom; y++)
        {
            for (int x = bounds.X; x < bounds.Right; x++)
            {
                int i = y * image.Width + x;
                if (!seeds[i])
                    continue;
                dist[i] = 0;
                pq.Enqueue(i, 0);
            }
        }

        int[] dx = [1, -1, 0, 0, 1, 1, -1, -1];
        int[] dy = [0, 0, 1, -1, 1, -1, 1, -1];
        while (pq.Count > 0)
        {
            pq.TryDequeue(out int i, out float d);
            if (d > dist[i] + 1e-5f)
                continue;
            int x = i % image.Width;
            int y = i / image.Width;
            image.GetPixel(x, y, out var r0, out var g0, out var b0);
            for (int k = 0; k < 8; k++)
            {
                int nx = x + dx[k];
                int ny = y + dy[k];
                if (!bounds.Contains(nx, ny))
                    continue;
                int ni = ny * image.Width + nx;
                image.GetPixel(nx, ny, out var r1, out var g1, out var b1);
                int dr = r0 - r1, dg = g0 - g1, db = b0 - b1;
                double color = Math.Sqrt(dr * dr + dg * dg + db * db);
                float step = (float)(1.0 + color / 18.0 + gradient[ni] / 8.0);
                if (k >= 4)
                    step *= 1.4142f;
                float nd = d + step;
                if (nd + 1e-5f < dist[ni])
                {
                    dist[ni] = nd;
                    pq.Enqueue(ni, nd);
                }
            }
        }

        return dist;
    }

    private static float[] ComputeGradient(RgbImageBuffer image)
    {
        var g = new float[image.Width * image.Height];
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                int xm = Math.Max(0, x - 1);
                int xp = Math.Min(image.Width - 1, x + 1);
                int ym = Math.Max(0, y - 1);
                int yp = Math.Min(image.Height - 1, y + 1);
                int gx = image.Gray(xp, y) - image.Gray(xm, y);
                int gy = image.Gray(x, yp) - image.Gray(x, ym);
                g[y * image.Width + x] = MathF.Sqrt(gx * gx + gy * gy);
            }
        }

        return g;
    }

    private static double EstimateGrowthCap(bool[] fg, int width, int height, bool lowContrast)
    {
        int minX = width, minY = height, maxX = 0, maxY = 0, count = 0;
        for (int i = 0; i < fg.Length; i++)
        {
            if (!fg[i]) continue;
            int x = i % width;
            int y = i / width;
            count++;
            if (x < minX) minX = x;
            if (y < minY) minY = y;
            if (x > maxX) maxX = x;
            if (y > maxY) maxY = y;
        }

        double diag = Math.Sqrt((maxX - minX + 1) * (maxX - minX + 1) + (maxY - minY + 1) * (maxY - minY + 1));
        if (lowContrast)
        {
            // 純色無對比時限制擴張，避免整張圖被吃掉。
            return Math.Max(12.0, diag * 1.8 + 8.0);
        }

        // 有對比時仍給足夠預算跨越物件內部，但邊界梯度會自然擋住。
        return Math.Max(40.0, Math.Max(width, height) * 1.6);
    }

    private static byte[] Smooth(byte[] mask, int width, int height, MaskRect bounds, bool[] bg)
    {
        var bits = new bool[mask.Length];
        for (int i = 0; i < mask.Length; i++)
            bits[i] = mask[i] != 0;
        var closed = MorphologyEngine.Erode(
            MorphologyEngine.Dilate(bits, width, height, 1, StructuringElementShape.Circle),
            width, height, 1, StructuringElementShape.Circle);
        var result = new byte[mask.Length];
        for (int y = bounds.Y; y < bounds.Bottom; y++)
        {
            for (int x = bounds.X; x < bounds.Right; x++)
            {
                int i = y * width + x;
                if (bg[i])
                    continue;
                result[i] = closed[i] ? (byte)1 : (byte)0;
            }
        }

        return result;
    }

    private static bool HasAny(bool[] bits)
    {
        for (int i = 0; i < bits.Length; i++)
        {
            if (bits[i]) return true;
        }

        return false;
    }

    private static int Count(byte[] mask)
    {
        int n = 0;
        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i] != 0) n++;
        }

        return n;
    }

    private static double Mean(float[] values)
    {
        if (values.Length == 0) return 0;
        double s = 0;
        for (int i = 0; i < values.Length; i++)
            s += values[i];
        return s / values.Length;
    }

    private static void MeanColor(RgbImageBuffer image, bool[] seeds, out byte r, out byte g, out byte b)
    {
        long sr = 0, sg = 0, sb = 0, n = 0;
        for (int i = 0; i < seeds.Length; i++)
        {
            if (!seeds[i]) continue;
            int x = i % image.Width;
            int y = i / image.Width;
            image.GetPixel(x, y, out var pr, out var pg, out var pb);
            sr += pr; sg += pg; sb += pb; n++;
        }

        if (n == 0)
        {
            r = g = b = 0;
            return;
        }

        r = (byte)(sr / n);
        g = (byte)(sg / n);
        b = (byte)(sb / n);
    }

    private static double SeedColorSpread(RgbImageBuffer image, bool[] seeds)
    {
        MeanColor(image, seeds, out var r, out var g, out var b);
        double sum = 0;
        int n = 0;
        for (int i = 0; i < seeds.Length; i++)
        {
            if (!seeds[i]) continue;
            int x = i % image.Width;
            int y = i / image.Width;
            sum += image.ColorDistance(x, y, r, g, b);
            n++;
        }

        return n == 0 ? 0 : sum / n;
    }

    private static double ColorVariance(RgbImageBuffer image)
    {
        int n = image.Width * image.Height;
        if (n == 0) return 0;
        double mean = 0;
        for (int y = 0; y < image.Height; y++)
        for (int x = 0; x < image.Width; x++)
            mean += image.Gray(x, y);
        mean /= n;
        double var = 0;
        for (int y = 0; y < image.Height; y++)
        for (int x = 0; x < image.Width; x++)
        {
            double d = image.Gray(x, y) - mean;
            var += d * d;
        }

        return Math.Sqrt(var / n);
    }
}
