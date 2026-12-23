using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Tooling;

/// <summary>
/// 傳統視覺共用幾何：灰階、光柵化、輪廓追蹤、特徵、凸包與形態學。
/// </summary>
public static class VisionGeometry
{
    public static byte[] ToGray(RgbImageBuffer image)
    {
        var gray = new byte[image.Width * image.Height];
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
                gray[y * image.Width + x] = image.Gray(x, y);
        }

        return gray;
    }

    public static RgbImageBuffer FromGrayKeepSize(int width, int height, byte[] gray) =>
        RgbImageBuffer.FromGray(width, height, gray);

    public static RgbImageBuffer Clone(RgbImageBuffer image)
    {
        var rgb = new byte[image.Rgb.Length];
        Buffer.BlockCopy(image.Rgb, 0, rgb, 0, image.Rgb.Length);
        return new RgbImageBuffer(image.Width, image.Height, rgb, image.IsGrayscale);
    }

    public static byte[] RasterizePolygon(IReadOnlyList<VisionPoint> polygon, int width, int height)
    {
        var mask = new byte[width * height];
        if (polygon.Count < 3)
            return mask;

        int minY = height - 1, maxY = 0;
        foreach (var p in polygon)
        {
            minY = Math.Min(minY, (int)Math.Floor(p.Y));
            maxY = Math.Max(maxY, (int)Math.Ceiling(p.Y));
        }

        minY = Math.Clamp(minY, 0, height - 1);
        maxY = Math.Clamp(maxY, 0, height - 1);
        var nodes = new List<double>();
        for (int y = minY; y <= maxY; y++)
        {
            nodes.Clear();
            double scanY = y + 0.5;
            for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
            {
                var a = polygon[j];
                var b = polygon[i];
                if ((a.Y < scanY && b.Y >= scanY) || (b.Y < scanY && a.Y >= scanY))
                {
                    double t = (scanY - a.Y) / (b.Y - a.Y + 1e-12);
                    nodes.Add(a.X + t * (b.X - a.X));
                }
            }

            nodes.Sort();
            for (int k = 0; k + 1 < nodes.Count; k += 2)
            {
                int x0 = Math.Clamp((int)Math.Ceiling(nodes[k] - 0.5), 0, width - 1);
                int x1 = Math.Clamp((int)Math.Floor(nodes[k + 1] - 0.5), 0, width - 1);
                for (int x = x0; x <= x1; x++)
                    mask[y * width + x] = 1;
            }
        }

        return mask;
    }

    public static byte[] RasterizeRegions(IEnumerable<VisionRegion> regions, int width, int height)
    {
        var mask = new byte[width * height];
        foreach (var region in regions)
        {
            var one = region.Contour.Count >= 3
                ? RasterizePolygon(region.Contour, width, height)
                : RasterizeBox(region, width, height);
            for (int i = 0; i < mask.Length; i++)
            {
                if (one[i] != 0)
                    mask[i] = 1;
            }
        }

        return mask;
    }

    public static byte[] RasterizeBox(VisionRegion region, int width, int height)
    {
        var mask = new byte[width * height];
        int x0 = Math.Clamp((int)Math.Floor(region.MinX), 0, width - 1);
        int y0 = Math.Clamp((int)Math.Floor(region.MinY), 0, height - 1);
        int x1 = Math.Clamp((int)Math.Ceiling(region.MaxX), 0, width - 1);
        int y1 = Math.Clamp((int)Math.Ceiling(region.MaxY), 0, height - 1);
        for (int y = y0; y <= y1; y++)
        {
            for (int x = x0; x <= x1; x++)
                mask[y * width + x] = 1;
        }

        return mask;
    }

    public static VisionRegion RectRegion(double x, double y, double w, double h, string className = "區域")
    {
        var region = new VisionRegion
        {
            ClassName = className,
            Contour =
            [
                new VisionPoint(x, y),
                new VisionPoint(x + w, y),
                new VisionPoint(x + w, y + h),
                new VisionPoint(x, y + h)
            ]
        };
        FillFeaturesFromContour(region);
        return region;
    }

    public static List<VisionRegion> MaskToRegions(byte[] mask, int width, int height, byte[]? gray, string className, ConnectivityKind connectivity)
    {
        var labels = new int[mask.Length];
        int next = 1;
        var regions = new List<VisionRegion>();
        int[] dx4 = [1, -1, 0, 0];
        int[] dy4 = [0, 0, 1, -1];
        int[] dx8 = [1, -1, 0, 0, 1, 1, -1, -1];
        int[] dy8 = [0, 0, 1, -1, 1, -1, 1, -1];
        bool eight = connectivity == ConnectivityKind.Eight;
        var dx = eight ? dx8 : dx4;
        var dy = eight ? dy8 : dy4;

        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i] == 0 || labels[i] != 0)
                continue;

            var pixels = new List<int>();
            var queue = new Queue<int>();
            queue.Enqueue(i);
            labels[i] = next;
            while (queue.Count > 0)
            {
                int cur = queue.Dequeue();
                pixels.Add(cur);
                int cx = cur % width;
                int cy = cur / width;
                for (int k = 0; k < dx.Length; k++)
                {
                    int nx = cx + dx[k];
                    int ny = cy + dy[k];
                    if ((uint)nx >= (uint)width || (uint)ny >= (uint)height)
                        continue;
                    int ni = ny * width + nx;
                    if (mask[ni] == 0 || labels[ni] != 0)
                        continue;
                    labels[ni] = next;
                    queue.Enqueue(ni);
                }
            }

            var region = RegionFromPixels(pixels, width, height, gray, className);
            if (region.Area > 0)
                regions.Add(region);
            next++;
        }

        return regions;
    }

    public static VisionRegion RegionFromPixels(List<int> pixels, int width, int height, byte[]? gray, string className)
    {
        var region = new VisionRegion { ClassName = className, Area = pixels.Count };
        if (pixels.Count == 0)
            return region;

        double sx = 0, sy = 0;
        int minX = width, minY = height, maxX = 0, maxY = 0;
        double minG = 255, maxG = 0, sumG = 0;
        var set = new HashSet<int>(pixels);
        foreach (var i in pixels)
        {
            int x = i % width;
            int y = i / width;
            sx += x;
            sy += y;
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
            if (gray is not null && i < gray.Length)
            {
                minG = Math.Min(minG, gray[i]);
                maxG = Math.Max(maxG, gray[i]);
                sumG += gray[i];
            }
        }

        region.CentroidX = sx / pixels.Count;
        region.CentroidY = sy / pixels.Count;
        region.MinX = minX;
        region.MinY = minY;
        region.MaxX = maxX;
        region.MaxY = maxY;
        region.MeanGray = gray is null ? 0 : sumG / pixels.Count;
        region.MinGray = gray is null ? 0 : minG;
        region.MaxGray = gray is null ? 0 : maxG;
        region.Contour = TraceOuterContour(set, width, height, minX, minY);
        region.Perimeter = ContourLength(region.Contour);
        ComputeOrientedBox(pixels, width, region);
        double boxArea = Math.Max(1, region.Width * region.Height);
        region.FillRatio = region.Area / boxArea;
        region.Roundness = region.Perimeter <= 1e-6 ? 0 : 4 * Math.PI * region.Area / (region.Perimeter * region.Perimeter);
        return region;
    }

    public static void FillFeaturesFromContour(VisionRegion region)
    {
        if (region.Contour.Count == 0)
            return;
        double minX = region.Contour.Min(p => p.X);
        double minY = region.Contour.Min(p => p.Y);
        double maxX = region.Contour.Max(p => p.X);
        double maxY = region.Contour.Max(p => p.Y);
        region.MinX = minX;
        region.MinY = minY;
        region.MaxX = maxX;
        region.MaxY = maxY;
        region.CentroidX = region.Contour.Average(p => p.X);
        region.CentroidY = region.Contour.Average(p => p.Y);
        region.Area = Math.Abs(PolygonArea(region.Contour));
        region.Perimeter = ContourLength(region.Contour);
        region.LongSide = Math.Max(region.Width, region.Height);
        region.ShortSide = Math.Min(region.Width, region.Height);
        region.FillRatio = 1;
        region.Roundness = region.Perimeter <= 1e-6 ? 0 : 4 * Math.PI * region.Area / (region.Perimeter * region.Perimeter);
    }

    public static double PolygonArea(IReadOnlyList<VisionPoint> pts)
    {
        double a = 0;
        for (int i = 0, j = pts.Count - 1; i < pts.Count; j = i++)
            a += pts[j].X * pts[i].Y - pts[i].X * pts[j].Y;
        return a * 0.5;
    }

    public static double ContourLength(IReadOnlyList<VisionPoint> pts)
    {
        if (pts.Count < 2)
            return 0;
        double len = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Count];
            double dx = a.X - b.X, dy = a.Y - b.Y;
            len += Math.Sqrt(dx * dx + dy * dy);
        }

        return len;
    }

    public static List<VisionPoint> ConvexHull(IReadOnlyList<VisionPoint> points)
    {
        var pts = points.Distinct().OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
        if (pts.Count <= 2)
            return pts;

        static double Cross(VisionPoint o, VisionPoint a, VisionPoint b) =>
            (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

        var lower = new List<VisionPoint>();
        foreach (var p in pts)
        {
            while (lower.Count >= 2 && Cross(lower[^2], lower[^1], p) <= 0)
                lower.RemoveAt(lower.Count - 1);
            lower.Add(p);
        }

        var upper = new List<VisionPoint>();
        for (int i = pts.Count - 1; i >= 0; i--)
        {
            var p = pts[i];
            while (upper.Count >= 2 && Cross(upper[^2], upper[^1], p) <= 0)
                upper.RemoveAt(upper.Count - 1);
            upper.Add(p);
        }

        lower.RemoveAt(lower.Count - 1);
        upper.RemoveAt(upper.Count - 1);
        lower.AddRange(upper);
        return lower;
    }

    public static byte[] Morph(byte[] mask, int width, int height, MorphOp op, int kernel, int iterations)
    {
        kernel = Math.Clamp(kernel | 1, 1, 31);
        iterations = Math.Clamp(iterations, 1, 20);
        var current = (byte[])mask.Clone();
        for (int n = 0; n < iterations; n++)
        {
            current = op switch
            {
                MorphOp.Erode => Erode(current, width, height, kernel),
                MorphOp.Dilate => Dilate(current, width, height, kernel),
                MorphOp.Open => Dilate(Erode(current, width, height, kernel), width, height, kernel),
                MorphOp.Close => Erode(Dilate(current, width, height, kernel), width, height, kernel),
                _ => current
            };
        }

        return current;
    }

    public static int CountMaskDiff(byte[] a, byte[] b)
    {
        int n = 0;
        int len = Math.Min(a.Length, b.Length);
        for (int i = 0; i < len; i++)
        {
            if (a[i] != b[i])
                n++;
        }

        return n;
    }

    public static int CountImageDiff(RgbImageBuffer a, RgbImageBuffer b)
    {
        int n = 0;
        int w = Math.Min(a.Width, b.Width);
        int h = Math.Min(a.Height, b.Height);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                if (a.Gray(x, y) != b.Gray(x, y))
                    n++;
            }
        }

        return n;
    }

    private static byte[] Erode(byte[] mask, int width, int height, int kernel)
    {
        int r = kernel / 2;
        var dest = new byte[mask.Length];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool keep = true;
                for (int ky = -r; ky <= r && keep; ky++)
                {
                    for (int kx = -r; kx <= r; kx++)
                    {
                        int nx = x + kx, ny = y + ky;
                        if ((uint)nx >= (uint)width || (uint)ny >= (uint)height || mask[ny * width + nx] == 0)
                        {
                            keep = false;
                            break;
                        }
                    }
                }

                dest[y * width + x] = keep ? (byte)1 : (byte)0;
            }
        }

        return dest;
    }

    private static byte[] Dilate(byte[] mask, int width, int height, int kernel)
    {
        int r = kernel / 2;
        var dest = new byte[mask.Length];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool hit = false;
                for (int ky = -r; ky <= r && !hit; ky++)
                {
                    for (int kx = -r; kx <= r; kx++)
                    {
                        int nx = x + kx, ny = y + ky;
                        if ((uint)nx < (uint)width && (uint)ny < (uint)height && mask[ny * width + nx] != 0)
                        {
                            hit = true;
                            break;
                        }
                    }
                }

                dest[y * width + x] = hit ? (byte)1 : (byte)0;
            }
        }

        return dest;
    }

    private static List<VisionPoint> TraceOuterContour(HashSet<int> pixels, int width, int height, int startX, int startY)
    {
        int sx = startX, sy = startY;
        bool found = false;
        for (int y = 0; y < height && !found; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (pixels.Contains(y * width + x))
                {
                    sx = x;
                    sy = y;
                    found = true;
                    break;
                }
            }
        }

        int[] dx = [1, 1, 0, -1, -1, -1, 0, 1];
        int[] dy = [0, 1, 1, 1, 0, -1, -1, -1];
        var contour = new List<VisionPoint>();
        int xC = sx, yC = sy, dir = 0;
        int guard = 0;
        do
        {
            contour.Add(new VisionPoint(xC, yC));
            int startDir = (dir + 6) % 8;
            bool stepped = false;
            for (int i = 0; i < 8; i++)
            {
                int nd = (startDir + i) % 8;
                int nx = xC + dx[nd];
                int ny = yC + dy[nd];
                if ((uint)nx < (uint)width && (uint)ny < (uint)height && pixels.Contains(ny * width + nx))
                {
                    xC = nx;
                    yC = ny;
                    dir = nd;
                    stepped = true;
                    break;
                }
            }

            if (!stepped)
                break;
            guard++;
        } while ((xC != sx || yC != sy || contour.Count < 3) && guard < pixels.Count * 4 + 8);

        return Simplify(contour, 0.8);
    }

    private static List<VisionPoint> Simplify(List<VisionPoint> pts, double epsilon)
    {
        if (pts.Count < 3)
            return pts;
        var keep = new bool[pts.Count];
        keep[0] = keep[^1] = true;
        Douglas(pts, 0, pts.Count - 1, epsilon, keep);
        var result = new List<VisionPoint>();
        for (int i = 0; i < pts.Count; i++)
        {
            if (keep[i])
                result.Add(pts[i]);
        }

        return result.Count >= 3 ? result : pts;
    }

    private static void Douglas(List<VisionPoint> pts, int i0, int i1, double epsilon, bool[] keep)
    {
        double maxDist = 0;
        int index = -1;
        var a = pts[i0];
        var b = pts[i1];
        for (int i = i0 + 1; i < i1; i++)
        {
            double d = PointLineDistance(pts[i], a, b);
            if (d > maxDist)
            {
                maxDist = d;
                index = i;
            }
        }

        if (index >= 0 && maxDist > epsilon)
        {
            keep[index] = true;
            Douglas(pts, i0, index, epsilon, keep);
            Douglas(pts, index, i1, epsilon, keep);
        }
    }

    private static double PointLineDistance(VisionPoint p, VisionPoint a, VisionPoint b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-9)
            return Math.Sqrt((p.X - a.X) * (p.X - a.X) + (p.Y - a.Y) * (p.Y - a.Y));
        return Math.Abs(dy * p.X - dx * p.Y + b.X * a.Y - b.Y * a.X) / len;
    }

    private static void ComputeOrientedBox(List<int> pixels, int width, VisionRegion region)
    {
        double mx = region.CentroidX, my = region.CentroidY;
        double xx = 0, yy = 0, xy = 0;
        foreach (var i in pixels)
        {
            double dx = i % width - mx;
            double dy = i / width - my;
            xx += dx * dx;
            yy += dy * dy;
            xy += dx * dy;
        }

        double angle = 0.5 * Math.Atan2(2 * xy, xx - yy);
        region.AngleDeg = angle * 180.0 / Math.PI;
        double c = Math.Cos(angle), s = Math.Sin(angle);
        double minU = double.MaxValue, maxU = double.MinValue, minV = double.MaxValue, maxV = double.MinValue;
        foreach (var i in pixels)
        {
            double dx = i % width - mx;
            double dy = i / width - my;
            double u = dx * c + dy * s;
            double v = -dx * s + dy * c;
            minU = Math.Min(minU, u);
            maxU = Math.Max(maxU, u);
            minV = Math.Min(minV, v);
            maxV = Math.Max(maxV, v);
        }

        double sideU = maxU - minU + 1;
        double sideV = maxV - minV + 1;
        region.LongSide = Math.Max(sideU, sideV);
        region.ShortSide = Math.Min(sideU, sideV);
    }
}
