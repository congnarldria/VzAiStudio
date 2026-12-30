using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.ExternalLabeling;

/// <summary>把 LabelMe／X-AnyLabeling 各種形狀轉成多邊形點或柵格遮罩。</summary>
public static class ShapeRasterizer
{
    /// <summary>把任意支援的形狀轉成可填充的多邊形頂點。點與線會膨脹成小區域，避免匯入後消失。</summary>
    public static List<(double X, double Y)> ToPolygonPoints(LabelmeShapeRecord shape)
    {
        var type = (shape.ShapeType ?? "polygon").Trim().ToLowerInvariant();
        var pts = shape.Points;
        return type switch
        {
            "rectangle" => RectanglePoints(pts),
            "rotation" or "oriented_rectangle" or "quadrilateral" => pts.Count >= 4 ? pts.Take(4).ToList() : RectanglePoints(pts),
            "circle" => CirclePoints(pts),
            "point" => PointSquare(pts),
            "line" or "linestrip" => StripToPolygon(pts, 1.0),
            _ => pts.Count >= 3 ? [.. pts] : pts.Count == 2 ? RectanglePoints(pts) : PointSquare(pts)
        };
    }

    /// <summary>把形狀畫進缺陷遮罩。</summary>
    public static void FillShape(MaskCanvas canvas, LabelmeShapeRecord shape, ushort classId, bool clear)
    {
        var polygon = ToPolygonPoints(shape);
        if (polygon.Count == 0)
            return;
        if (polygon.Count < 3)
        {
            if (polygon.Count == 1)
                SetPixel(canvas, polygon[0], classId, clear);
            return;
        }

        FillPolygon(canvas, polygon, classId, clear);
    }

    /// <summary>掃描線填充。與既有 LabelMe 匯入相同：左緣 ceil、右緣 floor（含）。</summary>
    public static void FillPolygon(MaskCanvas canvas, List<(double X, double Y)> points, ushort classId, bool clear)
    {
        if (points.Count < 3)
            return;
        int minY = Math.Clamp((int)Math.Floor(points.Min(p => p.Y)), 0, canvas.Height - 1);
        int maxY = Math.Clamp((int)Math.Ceiling(points.Max(p => p.Y)), 0, canvas.Height - 1);
        for (int y = minY; y <= maxY; y++)
        {
            var xs = new List<double>();
            for (int i = 0, j = points.Count - 1; i < points.Count; j = i++)
            {
                var pi = points[i];
                var pj = points[j];
                if ((pi.Y > y) == (pj.Y > y))
                    continue;
                double x = (pj.X - pi.X) * (y - pi.Y) / ((pj.Y - pi.Y) == 0 ? 1e-9 : (pj.Y - pi.Y)) + pi.X;
                xs.Add(x);
            }

            xs.Sort();
            for (int k = 0; k + 1 < xs.Count; k += 2)
            {
                int x0 = Math.Clamp((int)Math.Ceiling(xs[k]), 0, canvas.Width);
                int x1 = Math.Clamp((int)Math.Floor(xs[k + 1]), 0, canvas.Width - 1);
                for (int x = x0; x <= x1; x++)
                {
                    int idx = canvas.Index(x, y);
                    if (clear)
                    {
                        if (canvas.Defect[idx] == classId)
                            canvas.Defect[idx] = 0;
                    }
                    else
                    {
                        canvas.Defect[idx] = classId;
                    }
                }
            }
        }
    }

    /// <summary>形狀的外接矩形，供檢測框使用。</summary>
    public static DetectionBox ToBox(LabelmeShapeRecord shape, byte classId, int width, int height)
    {
        var pts = ToPolygonPoints(shape);
        if (pts.Count == 0 && shape.Points.Count > 0)
            pts = [.. shape.Points];
        if (pts.Count == 0)
            return new DetectionBox { ClassId = classId, Width = 1, Height = 1 };

        double minX = pts.Min(p => p.X), minY = pts.Min(p => p.Y);
        double maxX = pts.Max(p => p.X), maxY = pts.Max(p => p.Y);
        var box = new DetectionBox
        {
            ClassId = classId,
            X = minX,
            Y = minY,
            Width = Math.Max(1, maxX - minX),
            Height = Math.Max(1, maxY - minY)
        };
        if (width > 0 && height > 0)
            box.ClampTo(width, height);
        return box;
    }

    /// <summary>多邊形面積（鞋帶公式，取絕對值）。</summary>
    public static double PolygonArea(IReadOnlyList<(double X, double Y)> points)
    {
        if (points.Count < 3)
            return 0;
        double sum = 0;
        for (int i = 0, j = points.Count - 1; i < points.Count; j = i++)
            sum += (points[j].X * points[i].Y) - (points[i].X * points[j].Y);
        return Math.Abs(sum) * 0.5;
    }

    /// <summary>計算兩張缺陷遮罩的 IoU（只看是否為缺陷，類別需相同才算交集）。</summary>
    public static double MaskIoU(MaskCanvas a, MaskCanvas b)
    {
        if (a.Width != b.Width || a.Height != b.Height)
            return 0;
        int inter = 0, union = 0;
        for (int i = 0; i < a.Defect.Length; i++)
        {
            bool aa = a.Defect[i] != 0;
            bool bb = b.Defect[i] != 0;
            if (aa && bb && a.Defect[i] == b.Defect[i])
                inter++;
            if (aa || bb)
                union++;
        }

        return union == 0 ? 1 : inter / (double)union;
    }

    private static List<(double X, double Y)> RectanglePoints(List<(double X, double Y)> pts)
    {
        if (pts.Count >= 4)
            return pts.Take(4).ToList();
        if (pts.Count < 2)
            return [];
        double minX = Math.Min(pts[0].X, pts[1].X);
        double minY = Math.Min(pts[0].Y, pts[1].Y);
        double maxX = Math.Max(pts[0].X, pts[1].X);
        double maxY = Math.Max(pts[0].Y, pts[1].Y);
        // 與既有 LabelMe 匯出相同：右下角落在像素外框，填充時右緣 floor 才不會少一排。
        return [(minX, minY), (maxX, minY), (maxX, maxY), (minX, maxY)];
    }

    private static List<(double X, double Y)> CirclePoints(List<(double X, double Y)> pts)
    {
        if (pts.Count < 2)
            return PointSquare(pts);
        double cx = pts[0].X, cy = pts[0].Y;
        double dx = pts[1].X - cx, dy = pts[1].Y - cy;
        double r = Math.Sqrt(dx * dx + dy * dy);
        if (r < 0.5)
            return PointSquare(pts);
        int n = Math.Max(16, (int)Math.Ceiling(r * 2));
        var poly = new List<(double X, double Y)>(n);
        for (int i = 0; i < n; i++)
        {
            double a = i * (Math.PI * 2 / n);
            poly.Add((cx + r * Math.Cos(a), cy + r * Math.Sin(a)));
        }

        return poly;
    }

    private static List<(double X, double Y)> PointSquare(List<(double X, double Y)> pts)
    {
        if (pts.Count == 0)
            return [];
        double x = pts[0].X, y = pts[0].Y;
        return [(x, y), (x + 1, y), (x + 1, y + 1), (x, y + 1)];
    }

    private static List<(double X, double Y)> StripToPolygon(List<(double X, double Y)> pts, double halfWidth)
    {
        if (pts.Count == 0)
            return [];
        if (pts.Count == 1)
            return PointSquare(pts);

        var left = new List<(double X, double Y)>();
        var right = new List<(double X, double Y)>();
        for (int i = 0; i < pts.Count; i++)
        {
            var prev = pts[Math.Max(0, i - 1)];
            var next = pts[Math.Min(pts.Count - 1, i + 1)];
            double dx = next.X - prev.X, dy = next.Y - prev.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-9)
            {
                dx = 1;
                dy = 0;
                len = 1;
            }

            double nx = -dy / len * halfWidth;
            double ny = dx / len * halfWidth;
            left.Add((pts[i].X + nx, pts[i].Y + ny));
            right.Add((pts[i].X - nx, pts[i].Y - ny));
        }

        right.Reverse();
        left.AddRange(right);
        return left;
    }

    private static void SetPixel(MaskCanvas canvas, (double X, double Y) p, ushort classId, bool clear)
    {
        int x = Math.Clamp((int)Math.Floor(p.X), 0, canvas.Width - 1);
        int y = Math.Clamp((int)Math.Floor(p.Y), 0, canvas.Height - 1);
        int idx = canvas.Index(x, y);
        if (clear)
        {
            if (canvas.Defect[idx] == classId)
                canvas.Defect[idx] = 0;
        }
        else
        {
            canvas.Defect[idx] = classId;
        }
    }
}
