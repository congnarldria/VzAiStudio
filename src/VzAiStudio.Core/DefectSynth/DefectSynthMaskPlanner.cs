using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.DefectSynth;

/// <summary>
/// 把看圖建議轉成不規則、實心填滿的缺陷遮罩。
/// 標註慣例：遮罩不可以是矩形；紅鏽只保留深褐色中間層；牙傷不標牙頂均勻反光。
/// </summary>
public static class DefectSynthMaskPlanner
{
    /// <summary>依建議框產生實心不規則遮罩，並可與個體／端面前景相交。</summary>
    public static byte[] Plan(
        RgbImageBuffer image,
        DefectSynthAdvice advice,
        DefectSynthKind kind,
        byte[]? locateMask = null,
        int seed = 1)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(advice);
        int w = image.Width, h = image.Height;
        var mask = new byte[w * h];
        var rng = new Random(seed);

        int x0 = Math.Clamp(advice.X, 1, Math.Max(1, w - 3));
        int y0 = Math.Clamp(advice.Y, 1, Math.Max(1, h - 3));
        int x1 = Math.Clamp(advice.X + Math.Max(6, advice.Width), x0 + 4, w - 1);
        int y1 = Math.Clamp(advice.Y + Math.Max(6, advice.Height), y0 + 4, h - 1);

        double cx = (x0 + x1) / 2.0;
        double cy = (y0 + y1) / 2.0;
        double rx = Math.Max(3, (x1 - x0) / 2.0 * (kind == DefectSynthKind.ThreadDamage ? 0.72 : 0.55));
        double ry = Math.Max(3, (y1 - y0) / 2.0 * (kind == DefectSynthKind.ThreadDamage ? 0.38 : 0.50));
        double phase = rng.NextDouble() * Math.PI * 2;
        double wobble = 0.18 + rng.NextDouble() * 0.10;

        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                double nx = (x - cx) / rx;
                double ny = (y - cy) / ry;
                double ang = Math.Atan2(ny, nx);
                double r = Math.Sqrt(nx * nx + ny * ny);
                double edge = 1.0 + wobble * Math.Sin(3 * ang + phase) + 0.08 * Math.Sin(7 * ang - phase);
                if (r <= edge)
                    mask[y * w + x] = 1;
            }
        }

        if (locateMask is not null && locateMask.Length >= w * h)
        {
            for (int i = 0; i < w * h; i++)
            {
                if (locateMask[i] == 0)
                    mask[i] = 0;
            }
        }
        else
        {
            ApplyForegroundConstraint(image, mask);
        }

        // 規劃階段只避開牙頂均勻反光與黑底。紅鏽的深褐色條件要等生成後再套，因為 OK 圖通常還沒有鏽色。
        if (kind != DefectSynthKind.Rust)
            ApplyAnnotationConventions(image, mask, kind);
        FillHoles(mask, w, h);
        EnsureNotRectangle(mask, w, h);
        if (!HasAny(mask))
            FallbackBlob(mask, w, h, cx, cy, Math.Max(3, rx * 0.5), Math.Max(3, ry * 0.5));

        return mask;
    }

    /// <summary>生成後依像素變化收斂遮罩，仍維持實心、非矩形。</summary>
    public static byte[] RefineAfterGenerate(
        RgbImageBuffer original,
        RgbImageBuffer generated,
        byte[] plannedMask,
        DefectSynthKind kind)
    {
        int w = original.Width, h = original.Height;
        var refined = new byte[w * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                if (plannedMask[i] == 0)
                    continue;
                original.GetPixel(x, y, out var r0, out var g0, out var b0);
                generated.GetPixel(x, y, out var r1, out var g1, out var b1);
                int diff = Math.Abs(r0 - r1) + Math.Abs(g0 - g1) + Math.Abs(b0 - b1);
                if (diff >= 18)
                    refined[i] = 1;
            }
        }

        ApplyAnnotationConventions(generated, refined, kind);
        FillHoles(refined, w, h);
        Dilate(refined, w, h, 1);
        for (int i = 0; i < refined.Length; i++)
        {
            if (plannedMask[i] == 0)
                refined[i] = 0;
        }

        EnsureNotRectangle(refined, w, h);
        if (Count(refined) < 8)
            return (byte[])plannedMask.Clone();
        return refined;
    }

    public static bool IsAxisAlignedRectangle(byte[] mask, int width, int height)
    {
        int minX = width, minY = height, maxX = -1, maxY = -1, count = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (mask[y * width + x] == 0)
                    continue;
                count++;
                if (x < minX) minX = x;
                if (y < minY) minY = y;
                if (x > maxX) maxX = x;
                if (y > maxY) maxY = y;
            }
        }

        if (count == 0 || maxX < minX)
            return false;
        int box = (maxX - minX + 1) * (maxY - minY + 1);
        return box > 0 && count == box;
    }

    public static bool IsSolidFilled(byte[] mask, int width, int height)
    {
        // 實心：前景內部不應有被前景包圍的空洞。
        var copy = (byte[])mask.Clone();
        FillHoles(copy, width, height);
        for (int i = 0; i < mask.Length; i++)
        {
            if (copy[i] != 0 && mask[i] == 0)
                return false;
        }

        return Count(mask) > 0;
    }

    /// <summary>從專案定位節點或外部 PNG／vzrle 讀取前景限制遮罩。</summary>
    public static byte[]? TryLoadLocateMask(string? path, int width, int height)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;
        try
        {
            if (path.EndsWith(".vzrle", StringComparison.OrdinalIgnoreCase))
            {
                var decoded = MaskRleCodec.DecodeUInt16(File.ReadAllBytes(path), out int mw, out int mh);
                if (mw != width || mh != height)
                    return null;
                var mask = new byte[width * height];
                for (int i = 0; i < mask.Length; i++)
                    mask[i] = decoded[i] > 0 ? (byte)1 : (byte)0;
                return mask;
            }

            var decodedImg = StudioImageCodec.DecodeFile(path);
            if (decodedImg.Width != width || decodedImg.Height != height)
                return null;
            var gray = decodedImg.Buffer.ToGrayscaleBytes();
            var result = new byte[width * height];
            for (int i = 0; i < result.Length; i++)
                result[i] = gray[i] > 0 ? (byte)1 : (byte)0;
            return result;
        }
        catch
        {
            return null;
        }
    }

    private static void ApplyForegroundConstraint(RgbImageBuffer image, byte[] mask)
    {
        // 沒有個體遮罩時，用亮度把接近全黑的背景拿掉，避免缺陷畫到黑底。
        var gray = image.ToGrayscaleBytes();
        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i] != 0 && gray[i] < 18)
                mask[i] = 0;
        }
    }

    private static void ApplyAnnotationConventions(RgbImageBuffer image, byte[] mask, DefectSynthKind kind)
    {
        int w = image.Width, h = image.Height;
        if (kind == DefectSynthKind.Rust)
        {
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    if (mask[i] == 0)
                        continue;
                    image.GetPixel(x, y, out var r, out var g, out var b);
                    if (!IsDarkBrownMiddleLayer(r, g, b))
                        mask[i] = 0;
                }
            }
        }
        else
        {
            var gray = image.ToGrayscaleBytes();
            for (int y = 1; y < h - 1; y++)
            {
                for (int x = 1; x < w - 1; x++)
                {
                    int i = y * w + x;
                    if (mask[i] == 0)
                        continue;
                    if (IsUniformCrestHighlight(gray, w, x, y))
                        mask[i] = 0;
                }
            }
        }
    }

    /// <summary>紅鏽只塗深褐色中間層：偏紅褐、中低亮度，排除淺黃高光與灰金屬。</summary>
    public static bool IsDarkBrownMiddleLayer(byte r, byte g, byte b)
    {
        int luma = (r * 77 + g * 150 + b * 29) >> 8;
        if (luma < 25 || luma > 150)
            return false;
        if (r < g || g < b)
            return false;
        if (r - b < 18)
            return false;
        return true;
    }

    /// <summary>牙頂均勻反光：局部很亮且鄰域變異小，不當成牙傷。</summary>
    public static bool IsUniformCrestHighlight(byte[] gray, int width, int x, int y)
    {
        int i = y * width + x;
        if (gray[i] < 200)
            return false;
        int min = 255, max = 0, sum = 0, n = 0;
        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                byte v = gray[(y + dy) * width + (x + dx)];
                if (v < min) min = v;
                if (v > max) max = v;
                sum += v;
                n++;
            }
        }

        int mean = sum / n;
        return mean >= 200 && (max - min) <= 12;
    }

    private static void FillHoles(byte[] mask, int width, int height)
    {
        var outside = new bool[mask.Length];
        var stack = new Stack<int>();
        void Push(int x, int y)
        {
            if ((uint)x >= (uint)width || (uint)y >= (uint)height)
                return;
            int i = y * width + x;
            if (outside[i] || mask[i] != 0)
                return;
            outside[i] = true;
            stack.Push(i);
        }

        for (int x = 0; x < width; x++)
        {
            Push(x, 0);
            Push(x, height - 1);
        }

        for (int y = 0; y < height; y++)
        {
            Push(0, y);
            Push(width - 1, y);
        }

        while (stack.Count > 0)
        {
            int i = stack.Pop();
            int x = i % width;
            int y = i / width;
            Push(x - 1, y);
            Push(x + 1, y);
            Push(x, y - 1);
            Push(x, y + 1);
        }

        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i] == 0 && !outside[i])
                mask[i] = 1;
        }
    }

    private static void EnsureNotRectangle(byte[] mask, int width, int height)
    {
        if (!IsAxisAlignedRectangle(mask, width, height))
            return;

        int minX = width, minY = height, maxX = -1, maxY = -1;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (mask[y * width + x] == 0)
                    continue;
                if (x < minX) minX = x;
                if (y < minY) minY = y;
                if (x > maxX) maxX = x;
                if (y > maxY) maxY = y;
            }
        }

        // 切掉四角，讓遮罩不再是矩形，但仍維持實心。
        int cut = Math.Max(1, Math.Min(maxX - minX, maxY - minY) / 6);
        for (int y = minY; y <= maxY; y++)
        {
            for (int x = minX; x <= maxX; x++)
            {
                bool corner =
                    (x - minX) + (y - minY) < cut ||
                    (maxX - x) + (y - minY) < cut ||
                    (x - minX) + (maxY - y) < cut ||
                    (maxX - x) + (maxY - y) < cut;
                if (corner)
                    mask[y * width + x] = 0;
            }
        }
    }

    private static void Dilate(byte[] mask, int width, int height, int radius)
    {
        var src = (byte[])mask.Clone();
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (src[y * width + x] == 0)
                    continue;
                for (int dy = -radius; dy <= radius; dy++)
                {
                    for (int dx = -radius; dx <= radius; dx++)
                    {
                        int xx = x + dx, yy = y + dy;
                        if ((uint)xx < (uint)width && (uint)yy < (uint)height)
                            mask[yy * width + xx] = 1;
                    }
                }
            }
        }
    }

    private static void FallbackBlob(byte[] mask, int width, int height, double cx, double cy, double rx, double ry)
    {
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                double nx = (x - cx) / rx;
                double ny = (y - cy) / ry;
                if (nx * nx + ny * ny <= 1.0)
                    mask[y * width + x] = 1;
            }
        }
    }

    private static bool HasAny(byte[] mask)
    {
        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i] != 0)
                return true;
        }

        return false;
    }

    private static int Count(byte[] mask)
    {
        int n = 0;
        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i] != 0)
                n++;
        }

        return n;
    }
}
