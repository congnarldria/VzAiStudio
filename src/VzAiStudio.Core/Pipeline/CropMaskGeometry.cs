using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.Pipeline;

/// <summary>
/// 裁切檢視所需的遮罩幾何：8 連通區萃取、凸包、旋轉卡尺最小面積外接矩形。
/// 全部以純 C# 實作，不依賴原生 DLL。
/// </summary>
public static class CropMaskGeometry
{
    /// <summary>從類別遮罩萃取符合條件的 8 連通區。</summary>
    public static List<MaskComponent> ExtractComponents(
        byte[] mask,
        int width,
        int height,
        Func<int, bool> classPredicate,
        Func<int, string> classNameOf,
        int minArea)
    {
        ArgumentNullException.ThrowIfNull(mask);
        ArgumentNullException.ThrowIfNull(classPredicate);
        ArgumentNullException.ThrowIfNull(classNameOf);
        if (width <= 0 || height <= 0)
            throw new StudioException("遮罩寬高必須大於 0。");
        if (mask.Length < width * height)
            throw new StudioException("遮罩緩衝長度不足。");

        var visited = new bool[width * height];
        int[] dx = [1, -1, 0, 0, 1, 1, -1, -1];
        int[] dy = [0, 0, 1, -1, 1, -1, 1, -1];
        var result = new List<MaskComponent>();
        var queue = new Queue<int>();
        int serial = 0;

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int start = y * width + x;
                int classId = mask[start];
                if (visited[start] || classId == 0 || !classPredicate(classId))
                    continue;

                var pixels = new List<CropPoint>();
                queue.Enqueue(start);
                visited[start] = true;
                int minX = x, minY = y, maxX = x, maxY = y;
                while (queue.Count > 0)
                {
                    int i = queue.Dequeue();
                    int cx = i % width;
                    int cy = i / width;
                    pixels.Add(new CropPoint(cx, cy));
                    if (cx < minX) minX = cx;
                    if (cy < minY) minY = cy;
                    if (cx > maxX) maxX = cx;
                    if (cy > maxY) maxY = cy;
                    for (int k = 0; k < 8; k++)
                    {
                        int nx = cx + dx[k];
                        int ny = cy + dy[k];
                        if ((uint)nx >= (uint)width || (uint)ny >= (uint)height)
                            continue;
                        int ni = ny * width + nx;
                        if (visited[ni] || mask[ni] != classId)
                            continue;
                        visited[ni] = true;
                        queue.Enqueue(ni);
                    }
                }

                if (pixels.Count < Math.Max(1, minArea))
                    continue;

                serial++;
                result.Add(new MaskComponent
                {
                    ClassId = classId,
                    ClassName = classNameOf(classId),
                    Index = serial,
                    Area = pixels.Count,
                    MinX = minX,
                    MinY = minY,
                    MaxX = maxX,
                    MaxY = maxY,
                    Pixels = pixels
                });
            }
        }

        return result;
    }

    /// <summary>Andrew 單調鏈凸包。點數不足時原樣回傳。</summary>
    public static List<CropPoint> ConvexHull(IReadOnlyList<CropPoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        var pts = points
            .Distinct()
            .OrderBy(p => p.X)
            .ThenBy(p => p.Y)
            .ToList();
        if (pts.Count <= 2)
            return pts;

        static double Cross(CropPoint o, CropPoint a, CropPoint b) =>
            (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

        var lower = new List<CropPoint>();
        foreach (var p in pts)
        {
            while (lower.Count >= 2 && Cross(lower[^2], lower[^1], p) <= 0)
                lower.RemoveAt(lower.Count - 1);
            lower.Add(p);
        }

        var upper = new List<CropPoint>();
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

    /// <summary>
    /// 以旋轉卡尺計算最小面積外接矩形。
    /// 回傳中心、寬、高與角度（度，逆時針為正）。寬高已含像素本身的 1 像素厚度。
    /// </summary>
    public static OrientedRect MinAreaRect(IReadOnlyList<CropPoint> pixels)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        if (pixels.Count == 0)
            throw new StudioException("無法對空連通區計算最小外接矩形。");
        if (pixels.Count == 1)
        {
            return new OrientedRect(pixels[0].X + 0.5, pixels[0].Y + 0.5, 1, 1, 0);
        }

        var hull = ConvexHull(pixels);
        if (hull.Count == 1)
            return new OrientedRect(hull[0].X + 0.5, hull[0].Y + 0.5, 1, 1, 0);
        if (hull.Count == 2)
        {
            double cx = (hull[0].X + hull[1].X) / 2.0 + 0.5;
            double cy = (hull[0].Y + hull[1].Y) / 2.0 + 0.5;
            double dx = hull[1].X - hull[0].X;
            double dy = hull[1].Y - hull[0].Y;
            double len = Math.Sqrt(dx * dx + dy * dy) + 1.0;
            double angle = Math.Atan2(dy, dx) * 180.0 / Math.PI;
            return NormalizeRect(new OrientedRect(cx, cy, len, 1, angle));
        }

        double bestArea = double.PositiveInfinity;
        OrientedRect best = default;
        for (int i = 0; i < hull.Count; i++)
        {
            var a = hull[i];
            var b = hull[(i + 1) % hull.Count];
            double edgeX = b.X - a.X;
            double edgeY = b.Y - a.Y;
            double edgeLen = Math.Sqrt(edgeX * edgeX + edgeY * edgeY);
            if (edgeLen < 1e-12)
                continue;

            double ux = edgeX / edgeLen;
            double uy = edgeY / edgeLen;
            double vx = -uy;
            double vy = ux;

            double minU = double.PositiveInfinity, maxU = double.NegativeInfinity;
            double minV = double.PositiveInfinity, maxV = double.NegativeInfinity;
            foreach (var p in hull)
            {
                double pu = p.X * ux + p.Y * uy;
                double pv = p.X * vx + p.Y * vy;
                if (pu < minU) minU = pu;
                if (pu > maxU) maxU = pu;
                if (pv < minV) minV = pv;
                if (pv > maxV) maxV = pv;
            }

            double width = maxU - minU + 1.0;
            double height = maxV - minV + 1.0;
            double area = width * height;
            if (area + 1e-9 >= bestArea)
                continue;

            double cu = (minU + maxU) / 2.0;
            double cv = (minV + maxV) / 2.0;
            double cx = cu * ux + cv * vx + 0.5;
            double cy = cu * uy + cv * vy + 0.5;
            double angle = Math.Atan2(uy, ux) * 180.0 / Math.PI;
            bestArea = area;
            best = new OrientedRect(cx, cy, width, height, angle);
        }

        if (double.IsPositiveInfinity(bestArea))
            throw new StudioException("旋轉卡尺未能算出有效的最小外接矩形。");
        return NormalizeRect(best);
    }

    /// <summary>把矩形正規化成寬為長邊、角度落在 (-90, 90]。</summary>
    public static OrientedRect NormalizeRect(OrientedRect rect)
    {
        double width = rect.Width;
        double height = rect.Height;
        double angle = rect.AngleDeg;
        if (width < height)
        {
            (width, height) = (height, width);
            angle += 90.0;
        }

        angle %= 180.0;
        if (angle > 90.0)
            angle -= 180.0;
        if (angle <= -90.0)
            angle += 180.0;
        return new OrientedRect(rect.CenterX, rect.CenterY, width, height, angle);
    }
}

/// <summary>帶角度的外接矩形。</summary>
public readonly record struct OrientedRect(double CenterX, double CenterY, double Width, double Height, double AngleDeg);
