namespace VzAiStudio.Core.Judgment;

/// <summary>
/// 綜合判定幾何輔助：面積、長短邊、圓度、點在多邊形內、兩點圓聚集度、線段與多邊形兩交點寬度。
/// </summary>
public static class JudgmentGeometry
{
    public static double Area(IReadOnlyList<JudgmentPoint> polygon)
    {
        if (polygon is null || polygon.Count < 3)
            return 0;
        double sum = 0;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
            sum += polygon[j].X * polygon[i].Y - polygon[i].X * polygon[j].Y;
        return Math.Abs(sum) * 0.5;
    }

    public static double Perimeter(IReadOnlyList<JudgmentPoint> polygon)
    {
        if (polygon is null || polygon.Count < 2)
            return 0;
        double sum = 0;
        for (int i = 0; i < polygon.Count; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % polygon.Count];
            double dx = a.X - b.X;
            double dy = a.Y - b.Y;
            sum += Math.Sqrt(dx * dx + dy * dy);
        }

        return sum;
    }

    /// <summary>圓度 = 4π × 面積 / 周長²。周長為 0 時回傳 0。</summary>
    public static double Roundness(double area, double perimeter)
    {
        if (perimeter <= 1e-9 || area <= 0)
            return 0;
        return 4.0 * Math.PI * area / (perimeter * perimeter);
    }

    public static double Roundness(IReadOnlyList<JudgmentPoint> polygon) =>
        Roundness(Area(polygon), Perimeter(polygon));

    public static (double LongSide, double ShortSide) SideLengths(double width, double height)
    {
        double w = Math.Abs(width);
        double h = Math.Abs(height);
        return (Math.Max(w, h), Math.Min(w, h));
    }

    public static bool PointInPolygon(double x, double y, IReadOnlyList<JudgmentPoint> polygon)
    {
        if (polygon is null || polygon.Count < 3)
            return false;

        bool inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            double yi = polygon[i].Y;
            double yj = polygon[j].Y;
            double xi = polygon[i].X;
            double xj = polygon[j].X;
            bool intersect = ((yi > y) != (yj > y)) &&
                             (x < (xj - xi) * (y - yi) / ((yj - yi) == 0 ? 1e-12 : (yj - yi)) + xi);
            if (intersect)
                inside = !inside;
        }

        return inside;
    }

    public static bool PointInCircle(double x, double y, double cx, double cy, double radius) =>
        (x - cx) * (x - cx) + (y - cy) * (y - cy) <= radius * radius + 1e-9;

    /// <summary>兩點圓：第一點為圓心，第二點決定半徑。</summary>
    public static (double Cx, double Cy, double Radius) TwoPointCircle(double x1, double y1, double x2, double y2)
    {
        double dx = x2 - x1;
        double dy = y2 - y1;
        return (x1, y1, Math.Sqrt(dx * dx + dy * dy));
    }

    public static int CountInsideRadius(IEnumerable<(double X, double Y)> points, double cx, double cy, double radius)
    {
        int count = 0;
        foreach (var p in points)
        {
            if (PointInCircle(p.X, p.Y, cx, cy, radius))
                count++;
        }

        return count;
    }

    public static bool BoxesOverlap(double ax, double ay, double aw, double ah, double bx, double by, double bw, double bh)
    {
        return ax < bx + bw && ax + aw > bx && ay < by + bh && ay + ah > by;
    }

    public static (double MinX, double MinY, double MaxX, double MaxY) Bounds(IReadOnlyList<JudgmentPoint> points)
    {
        if (points is null || points.Count == 0)
            return (0, 0, 0, 0);
        double minX = points[0].X, minY = points[0].Y, maxX = points[0].X, maxY = points[0].Y;
        for (int i = 1; i < points.Count; i++)
        {
            minX = Math.Min(minX, points[i].X);
            minY = Math.Min(minY, points[i].Y);
            maxX = Math.Max(maxX, points[i].X);
            maxY = Math.Max(maxY, points[i].Y);
        }

        return (minX, minY, maxX, maxY);
    }

    /// <summary>
    /// 線段與多邊形求交，取最遠兩交點距離作為寬度。不足兩個交點時回傳 0。
    /// </summary>
    public static double MeasureWidth(
        double x1, double y1, double x2, double y2,
        IReadOnlyList<JudgmentPoint> polygon)
    {
        if (polygon is null || polygon.Count < 2)
            return 0;

        var hits = new List<JudgmentPoint>();
        for (int i = 0; i < polygon.Count; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % polygon.Count];
            if (TrySegmentIntersection(x1, y1, x2, y2, a.X, a.Y, b.X, b.Y, out var hit))
            {
                if (!hits.Any(h => Math.Abs(h.X - hit.X) < 1e-6 && Math.Abs(h.Y - hit.Y) < 1e-6))
                    hits.Add(hit);
            }
        }

        if (hits.Count < 2)
            return 0;

        double max = 0;
        for (int i = 0; i < hits.Count; i++)
        {
            for (int j = i + 1; j < hits.Count; j++)
            {
                double dx = hits[i].X - hits[j].X;
                double dy = hits[i].Y - hits[j].Y;
                max = Math.Max(max, Math.Sqrt(dx * dx + dy * dy));
            }
        }

        return max;
    }

    public static bool RegionContainsOrOverlaps(
        JudgmentRegion region,
        JudgmentRegionShape shape,
        JudgmentPositionMode mode)
    {
        var polygon = ShapePolygon(shape);
        if (polygon.Count == 0)
            return false;

        if (shape.IsTwoPointCircle)
        {
            var circle = TwoPointCircle(shape.CircleX1, shape.CircleY1, shape.CircleX2, shape.CircleY2);
            if (mode == JudgmentPositionMode.Inside)
                return PointInCircle(region.CenterX, region.CenterY, circle.Cx, circle.Cy, circle.Radius);

            return PointInCircle(region.CenterX, region.CenterY, circle.Cx, circle.Cy, circle.Radius) ||
                   BoxesOverlap(region.X, region.Y, region.Width, region.Height,
                       circle.Cx - circle.Radius, circle.Cy - circle.Radius, circle.Radius * 2, circle.Radius * 2);
        }

        if (mode == JudgmentPositionMode.Inside)
            return PointInPolygon(region.CenterX, region.CenterY, polygon);

        if (PointInPolygon(region.CenterX, region.CenterY, polygon))
            return true;

        var bounds = Bounds(polygon);
        return BoxesOverlap(region.X, region.Y, Math.Max(1, region.Width), Math.Max(1, region.Height),
            bounds.MinX, bounds.MinY, Math.Max(1, bounds.MaxX - bounds.MinX), Math.Max(1, bounds.MaxY - bounds.MinY));
    }

    public static List<JudgmentPoint> ShapePolygon(JudgmentRegionShape shape)
    {
        if (shape.IsTwoPointCircle)
        {
            var circle = TwoPointCircle(shape.CircleX1, shape.CircleY1, shape.CircleX2, shape.CircleY2);
            var pts = new List<JudgmentPoint>(24);
            for (int i = 0; i < 24; i++)
            {
                double a = i * Math.PI * 2 / 24.0;
                pts.Add(new JudgmentPoint(circle.Cx + Math.Cos(a) * circle.Radius, circle.Cy + Math.Sin(a) * circle.Radius));
            }

            return pts;
        }

        return shape.Points.ToList();
    }

    public static bool Compare(double value, JudgmentNumericRange range)
    {
        if (!range.Enabled)
            return true;

        return range.Op switch
        {
            JudgmentCompareOp.GreaterThan => value > range.Min,
            JudgmentCompareOp.GreaterOrEqual => value >= range.Min,
            JudgmentCompareOp.LessThan => value < range.Min,
            JudgmentCompareOp.LessOrEqual => value <= range.Min,
            JudgmentCompareOp.Equal => Math.Abs(value - range.Min) < 1e-6,
            JudgmentCompareOp.Between => value >= Math.Min(range.Min, range.Max) && value <= Math.Max(range.Min, range.Max),
            JudgmentCompareOp.Outside => value < Math.Min(range.Min, range.Max) || value > Math.Max(range.Min, range.Max),
            _ => true
        };
    }

    private static bool TrySegmentIntersection(
        double ax, double ay, double bx, double by,
        double cx, double cy, double dx, double dy,
        out JudgmentPoint hit)
    {
        hit = default;
        double rX = bx - ax;
        double rY = by - ay;
        double sX = dx - cx;
        double sY = dy - cy;
        double denom = rX * sY - rY * sX;
        if (Math.Abs(denom) < 1e-12)
            return false;

        double t = ((cx - ax) * sY - (cy - ay) * sX) / denom;
        double u = ((cx - ax) * rY - (cy - ay) * rX) / denom;
        if (t < -1e-9 || t > 1 + 1e-9 || u < -1e-9 || u > 1 + 1e-9)
            return false;

        hit = new JudgmentPoint(ax + t * rX, ay + t * rY);
        return true;
    }
}
