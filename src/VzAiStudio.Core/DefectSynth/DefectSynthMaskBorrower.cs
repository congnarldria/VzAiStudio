using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.DefectSynth;

/// <summary>
/// 從真實缺陷遮罩借用單一連通區域，做小幅旋轉、縮放或鏡像後放到 OK 圖上。
/// 牙傷會對齊牙頂亮帶；不再畫大橢圓或矩形。
/// </summary>
public static class DefectSynthMaskBorrower
{
    public sealed class Donor
    {
        public string Name { get; set; } = "";
        public int Width { get; set; }
        public int Height { get; set; }
        public byte[] Mask { get; set; } = [];
        public DefectSynthThreadSubtype Subtype { get; set; }
    }

    public static List<Donor> LoadDonors(string directory, Dictionary<string, DefectSynthThreadSubtype>? subtypes = null)
    {
        var list = new List<Donor>();
        if (!Directory.Exists(directory))
            return list;
        subtypes ??= new Dictionary<string, DefectSynthThreadSubtype>(StringComparer.OrdinalIgnoreCase);

        foreach (var maskPath in Directory.GetFiles(directory).Where(IsMaskFile).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var decoded = StudioImageCodec.DecodeFile(maskPath);
            var gray = decoded.Buffer.ToGrayscaleBytes();
            var mask = new byte[gray.Length];
            for (int i = 0; i < gray.Length; i++)
                mask[i] = gray[i] > 0 ? (byte)1 : (byte)0;
            var component = LargestComponent(mask, decoded.Width, decoded.Height);
            if (Count(component) < 8)
                continue;
            var stem = Path.GetFileNameWithoutExtension(maskPath);
            if (stem.EndsWith(".mask", StringComparison.OrdinalIgnoreCase))
                stem = stem[..^5];
            list.Add(new Donor
            {
                Name = stem,
                Width = decoded.Width,
                Height = decoded.Height,
                Mask = component,
                Subtype = DefectSynthPrompts.Lookup(subtypes, stem)
            });
        }

        return list;
    }

    public static byte[] Place(
        RgbImageBuffer image,
        IReadOnlyList<Donor> donors,
        DefectSynthKind kind,
        DefectSynthThreadSubtype subtype,
        int seed)
    {
        if (donors.Count == 0)
            throw new InvalidOperationException("沒有可借用的真實缺陷遮罩。");

        var pool = donors.Where(d => subtype == DefectSynthThreadSubtype.Generic || d.Subtype == subtype || d.Subtype == DefectSynthThreadSubtype.Generic).ToList();
        if (pool.Count == 0)
            pool = donors.ToList();

        var rng = new Random(seed);
        var donor = pool[rng.Next(pool.Count)];
        var transformed = Transform(donor, rng);
        var placed = new byte[image.Width * image.Height];
        var (cx, cy) = TargetCenter(image, kind, rng);
        Stamp(transformed.Mask, transformed.Width, transformed.Height, placed, image.Width, image.Height, cx, cy);
        KeepForeground(image, placed);
        if (Count(placed) < 8)
            Stamp(donor.Mask, donor.Width, donor.Height, placed, image.Width, image.Height, image.Width / 2, cy);
        KeepForeground(image, placed);
        return placed;
    }

    public static int[] FindCrestRows(RgbImageBuffer image)
    {
        var gray = image.ToGrayscaleBytes();
        int w = image.Width, h = image.Height;
        var profile = new double[h];
        for (int y = 0; y < h; y++)
        {
            double sum = 0;
            int n = 0;
            for (int x = 0; x < w; x++)
            {
                byte v = gray[y * w + x];
                if (v < 18)
                    continue;
                sum += v;
                n++;
            }

            profile[y] = n == 0 ? 0 : sum / n;
        }

        var smooth = new double[h];
        for (int y = 0; y < h; y++)
        {
            double sum = 0;
            int n = 0;
            for (int k = -2; k <= 2; k++)
            {
                int yy = y + k;
                if ((uint)yy >= (uint)h)
                    continue;
                sum += profile[yy];
                n++;
            }

            smooth[y] = sum / Math.Max(1, n);
        }

        var crests = new List<int>();
        for (int y = 3; y < h - 3; y++)
        {
            if (smooth[y] < 70)
                continue;
            if (smooth[y] >= smooth[y - 1] && smooth[y] >= smooth[y + 1] &&
                smooth[y] >= smooth[y - 2] && smooth[y] >= smooth[y + 2])
                crests.Add(y);
        }

        return crests.ToArray();
    }

    private static (byte[] Mask, int Width, int Height) Transform(Donor donor, Random rng)
    {
        bool mirror = rng.Next(2) == 0;
        double scale = 0.90 + rng.NextDouble() * 0.20;
        double angle = (rng.NextDouble() * 16.0 - 8.0) * Math.PI / 180.0;
        int w = donor.Width, h = donor.Height;
        var src = donor.Mask;
        Centroid(src, w, h, out double cx, out double cy);

        int outW = w, outH = h;
        var dst = new byte[outW * outH];
        double cos = Math.Cos(angle), sin = Math.Sin(angle);
        for (int y = 0; y < outH; y++)
        {
            for (int x = 0; x < outW; x++)
            {
                double dx = (x - cx) / scale;
                double dy = (y - cy) / scale;
                double sx = cos * dx + sin * dy + cx;
                double sy = -sin * dx + cos * dy + cy;
                if (mirror)
                    sx = (w - 1) - sx;
                int ix = (int)Math.Round(sx);
                int iy = (int)Math.Round(sy);
                if ((uint)ix < (uint)w && (uint)iy < (uint)h && src[iy * w + ix] != 0)
                    dst[y * outW + x] = 1;
            }
        }

        return (LargestComponent(dst, outW, outH), outW, outH);
    }

    private static (int X, int Y) TargetCenter(RgbImageBuffer image, DefectSynthKind kind, Random rng)
    {
        int w = image.Width, h = image.Height;
        if (kind == DefectSynthKind.ThreadDamage)
        {
            var crests = FindCrestRows(image);
            int y = crests.Length > 0 ? crests[rng.Next(crests.Length)] : h / 2;
            int x = w / 2 + rng.Next(-Math.Max(1, w / 8), Math.Max(2, w / 8));
            return (Math.Clamp(x, 4, w - 5), Math.Clamp(y, 4, h - 5));
        }

        var gray = image.ToGrayscaleBytes();
        var candidates = new List<int>();
        for (int i = 0; i < gray.Length; i++)
        {
            if (gray[i] >= 28)
                candidates.Add(i);
        }

        if (candidates.Count == 0)
            return (w / 2, h / 2);
        int pick = candidates[rng.Next(candidates.Count)];
        return (pick % w, pick / w);
    }

    private static void Stamp(byte[] src, int sw, int sh, byte[] dst, int dw, int dh, int cx, int cy)
    {
        Centroid(src, sw, sh, out double scx, out double scy);
        int ox = (int)Math.Round(cx - scx);
        int oy = (int)Math.Round(cy - scy);
        Array.Clear(dst);
        for (int y = 0; y < sh; y++)
        {
            int dy = y + oy;
            if ((uint)dy >= (uint)dh)
                continue;
            for (int x = 0; x < sw; x++)
            {
                if (src[y * sw + x] == 0)
                    continue;
                int dx = x + ox;
                if ((uint)dx >= (uint)dw)
                    continue;
                dst[dy * dw + dx] = 1;
            }
        }
    }

    private static void KeepForeground(RgbImageBuffer image, byte[] mask)
    {
        var gray = image.ToGrayscaleBytes();
        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i] != 0 && gray[i] < 18)
                mask[i] = 0;
        }
    }

    internal static byte[] LargestComponent(byte[] mask, int width, int height)
    {
        var seen = new bool[mask.Length];
        var best = new byte[mask.Length];
        int bestCount = 0;
        var stack = new Stack<int>();
        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i] == 0 || seen[i])
                continue;
            var current = new List<int>();
            stack.Push(i);
            seen[i] = true;
            while (stack.Count > 0)
            {
                int p = stack.Pop();
                current.Add(p);
                int x = p % width, y = p / width;
                TryPush(x - 1, y);
                TryPush(x + 1, y);
                TryPush(x, y - 1);
                TryPush(x, y + 1);
            }

            if (current.Count > bestCount)
            {
                bestCount = current.Count;
                Array.Clear(best);
                foreach (var p in current)
                    best[p] = 1;
            }

            void TryPush(int x, int y)
            {
                if ((uint)x >= (uint)width || (uint)y >= (uint)height)
                    return;
                int n = y * width + x;
                if (seen[n] || mask[n] == 0)
                    return;
                seen[n] = true;
                stack.Push(n);
            }
        }

        return best;
    }

    private static void Centroid(byte[] mask, int width, int height, out double cx, out double cy)
    {
        double sx = 0, sy = 0;
        int n = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (mask[y * width + x] == 0)
                    continue;
                sx += x;
                sy += y;
                n++;
            }
        }

        cx = n == 0 ? width / 2.0 : sx / n;
        cy = n == 0 ? height / 2.0 : sy / n;
    }

    private static int Count(byte[] mask)
    {
        int n = 0;
        foreach (var v in mask)
        {
            if (v != 0)
                n++;
        }

        return n;
    }

    private static bool IsMaskFile(string path)
    {
        var name = Path.GetFileName(path);
        return name.EndsWith(".mask.png", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith("_mask.png", StringComparison.OrdinalIgnoreCase);
    }
}
