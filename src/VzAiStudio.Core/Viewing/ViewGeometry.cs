using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.Viewing;

/// <summary>平面點。座標單位由呼叫端決定，幾何運算本身不換算。</summary>
public readonly record struct ViewPoint(double X, double Y);

/// <summary>軸對齊外接矩形。</summary>
public readonly record struct AxisAlignedBox(double MinX, double MinY, double MaxX, double MaxY)
{
    public double Width => MaxX - MinX;
    public double Height => MaxY - MinY;
    public double Area => Math.Max(0, Width) * Math.Max(0, Height);
    public double Cx => (MinX + MaxX) / 2.0;
    public double Cy => (MinY + MaxY) / 2.0;
}

/// <summary>
/// 旋轉矩形幾何：四角頂點、外接矩形、命中測試、控制點與拖曳、IoU。
/// 角度以度為單位，逆時針為正，旋轉中心為視圖中心。
/// </summary>
public static class ViewGeometry
{
    public const double MinViewSize = 1.0;
    public const double Epsilon = 1e-9;

    public static void EnsureFinite(double value, string roleName)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            throw new StudioException($"{roleName}不是有效數值。");
    }

    public static double DegToRad(double angleDeg) => angleDeg * Math.PI / 180.0;

    public static double NormalizeAngleDeg(double angleDeg)
    {
        EnsureFinite(angleDeg, "旋轉角");
        var wrapped = angleDeg % 360.0;
        if (wrapped > 180.0)
            wrapped -= 360.0;
        if (wrapped <= -180.0)
            wrapped += 360.0;
        return wrapped;
    }

    public static double AngleDeltaDeg(double a, double b)
    {
        var delta = Math.Abs(NormalizeAngleDeg(a) - NormalizeAngleDeg(b));
        return delta > 180.0 ? 360.0 - delta : delta;
    }

    /// <summary>依中心、寬高、角度計算四角頂點，順序為左上、右上、右下、左下（未旋轉時）。</summary>
    public static ViewPoint[] GetCorners(double cx, double cy, double width, double height, double angleDeg)
    {
        EnsureFinite(cx, "中心 X");
        EnsureFinite(cy, "中心 Y");
        EnsureFinite(width, "寬");
        EnsureFinite(height, "高");
        EnsureFinite(angleDeg, "旋轉角");

        var hw = width / 2.0;
        var hh = height / 2.0;
        var rad = DegToRad(angleDeg);
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        ViewPoint Rotate(double lx, double ly) => new(cx + lx * cos - ly * sin, cy + lx * sin + ly * cos);
        return
        [
            Rotate(-hw, -hh),
            Rotate(hw, -hh),
            Rotate(hw, hh),
            Rotate(-hw, hh)
        ];
    }

    public static ViewPoint[] GetCorners(ViewItem view, double extraErodeDilatePx = 0)
    {
        var (w, h) = EffectiveSize(view, extraErodeDilatePx);
        return GetCorners(view.Cx, view.Cy, w, h, view.AngleDeg);
    }

    /// <summary>套用腐蝕膨脹後的有效寬高。正值外擴、負值內縮。</summary>
    public static (double Width, double Height) EffectiveSize(ViewItem view, double extraErodeDilatePx = 0)
    {
        ArgumentNullException.ThrowIfNull(view);
        var amount = view.ErodeDilate + extraErodeDilatePx;
        EnsureFinite(amount, "腐蝕膨脹");
        var width = view.Width + 2.0 * amount;
        var height = view.Height + 2.0 * amount;
        return (width, height);
    }

    public static AxisAlignedBox GetAxisAlignedBounds(double cx, double cy, double width, double height, double angleDeg)
    {
        var corners = GetCorners(cx, cy, width, height, angleDeg);
        return BoundsOf(corners);
    }

    public static AxisAlignedBox GetAxisAlignedBounds(ViewItem view)
    {
        var (w, h) = EffectiveSize(view);
        if (w <= 0 || h <= 0)
            return new AxisAlignedBox(view.Cx, view.Cy, view.Cx, view.Cy);
        return GetAxisAlignedBounds(view.Cx, view.Cy, w, h, view.AngleDeg);
    }

    public static AxisAlignedBox BoundsOf(IReadOnlyList<ViewPoint> points)
    {
        if (points.Count == 0)
            throw new StudioException("無法由空點集合計算外接矩形。");

        double minX = points[0].X, minY = points[0].Y, maxX = points[0].X, maxY = points[0].Y;
        for (int i = 1; i < points.Count; i++)
        {
            minX = Math.Min(minX, points[i].X);
            minY = Math.Min(minY, points[i].Y);
            maxX = Math.Max(maxX, points[i].X);
            maxY = Math.Max(maxY, points[i].Y);
        }

        return new AxisAlignedBox(minX, minY, maxX, maxY);
    }

    /// <summary>把影像座標轉到視圖局部座標（原點在中心，軸與未旋轉邊對齊）。</summary>
    public static ViewPoint ToLocal(double px, double py, double cx, double cy, double angleDeg)
    {
        var rad = DegToRad(angleDeg);
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        var dx = px - cx;
        var dy = py - cy;
        return new ViewPoint(dx * cos + dy * sin, -dx * sin + dy * cos);
    }

    public static bool ContainsPoint(ViewItem view, double px, double py)
    {
        ArgumentNullException.ThrowIfNull(view);
        var (w, h) = EffectiveSize(view);
        if (w <= 0 || h <= 0)
            return false;
        var local = ToLocal(px, py, view.Cx, view.Cy, view.AngleDeg);
        return Math.Abs(local.X) <= w / 2.0 + Epsilon && Math.Abs(local.Y) <= h / 2.0 + Epsilon;
    }

    /// <summary>控制點座標：四角、四邊中點，以及沿局部 -Y 外推的旋轉把手。</summary>
    public static IReadOnlyDictionary<ViewHandleKind, ViewPoint> GetHandles(ViewItem view, double rotateHandleOffset = 18)
    {
        ArgumentNullException.ThrowIfNull(view);
        var (w, h) = EffectiveSize(view);
        var hw = Math.Max(w, MinViewSize) / 2.0;
        var hh = Math.Max(h, MinViewSize) / 2.0;
        var rad = DegToRad(view.AngleDeg);
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        ViewPoint World(double lx, double ly) => new(view.Cx + lx * cos - ly * sin, view.Cy + lx * sin + ly * cos);

        return new Dictionary<ViewHandleKind, ViewPoint>
        {
            [ViewHandleKind.CornerNw] = World(-hw, -hh),
            [ViewHandleKind.CornerNe] = World(hw, -hh),
            [ViewHandleKind.CornerSe] = World(hw, hh),
            [ViewHandleKind.CornerSw] = World(-hw, hh),
            [ViewHandleKind.EdgeN] = World(0, -hh),
            [ViewHandleKind.EdgeE] = World(hw, 0),
            [ViewHandleKind.EdgeS] = World(0, hh),
            [ViewHandleKind.EdgeW] = World(-hw, 0),
            [ViewHandleKind.Rotate] = World(0, -hh - rotateHandleOffset)
        };
    }

    public static ViewHandleKind HitHandle(ViewItem view, double px, double py, double radius = 8)
    {
        foreach (var pair in GetHandles(view))
        {
            var dx = pair.Value.X - px;
            var dy = pair.Value.Y - py;
            if (dx * dx + dy * dy <= radius * radius)
                return pair.Key;
        }

        return ContainsPoint(view, px, py) ? ViewHandleKind.Move : ViewHandleKind.None;
    }

    /// <summary>
    /// 依控制點拖曳更新視圖。縮放時對邊或對角保持不動；旋轉時以中心為軸。
    /// </summary>
    public static void ApplyHandleDrag(ViewItem view, ViewHandleKind handle, double startX, double startY, double currentX, double currentY)
    {
        ArgumentNullException.ThrowIfNull(view);
        EnsureFinite(currentX, "拖曳 X");
        EnsureFinite(currentY, "拖曳 Y");

        if (handle == ViewHandleKind.Move)
        {
            view.Cx += currentX - startX;
            view.Cy += currentY - startY;
            return;
        }

        if (handle == ViewHandleKind.Rotate)
        {
            var a0 = Math.Atan2(startY - view.Cy, startX - view.Cx);
            var a1 = Math.Atan2(currentY - view.Cy, currentX - view.Cx);
            view.AngleDeg = NormalizeAngleDeg(view.AngleDeg + (a1 - a0) * 180.0 / Math.PI);
            return;
        }

        var local = ToLocal(currentX, currentY, view.Cx, view.Cy, view.AngleDeg);
        var (ew, eh) = EffectiveSize(view);
        var hw = ew / 2.0;
        var hh = eh / 2.0;
        double newHw = hw, newHh = hh;
        double shiftLocalX = 0, shiftLocalY = 0;

        switch (handle)
        {
            case ViewHandleKind.CornerSe:
                newHw = Math.Max(MinViewSize / 2.0, (local.X + hw) / 2.0);
                newHh = Math.Max(MinViewSize / 2.0, (local.Y + hh) / 2.0);
                shiftLocalX = newHw - hw;
                shiftLocalY = newHh - hh;
                break;
            case ViewHandleKind.CornerNw:
                newHw = Math.Max(MinViewSize / 2.0, (hw - local.X) / 2.0);
                newHh = Math.Max(MinViewSize / 2.0, (hh - local.Y) / 2.0);
                shiftLocalX = hw - newHw;
                shiftLocalY = hh - newHh;
                break;
            case ViewHandleKind.CornerNe:
                newHw = Math.Max(MinViewSize / 2.0, (local.X + hw) / 2.0);
                newHh = Math.Max(MinViewSize / 2.0, (hh - local.Y) / 2.0);
                shiftLocalX = newHw - hw;
                shiftLocalY = hh - newHh;
                break;
            case ViewHandleKind.CornerSw:
                newHw = Math.Max(MinViewSize / 2.0, (hw - local.X) / 2.0);
                newHh = Math.Max(MinViewSize / 2.0, (local.Y + hh) / 2.0);
                shiftLocalX = hw - newHw;
                shiftLocalY = newHh - hh;
                break;
            case ViewHandleKind.EdgeE:
                newHw = Math.Max(MinViewSize / 2.0, (local.X + hw) / 2.0);
                shiftLocalX = newHw - hw;
                break;
            case ViewHandleKind.EdgeW:
                newHw = Math.Max(MinViewSize / 2.0, (hw - local.X) / 2.0);
                shiftLocalX = hw - newHw;
                break;
            case ViewHandleKind.EdgeS:
                newHh = Math.Max(MinViewSize / 2.0, (local.Y + hh) / 2.0);
                shiftLocalY = newHh - hh;
                break;
            case ViewHandleKind.EdgeN:
                newHh = Math.Max(MinViewSize / 2.0, (hh - local.Y) / 2.0);
                shiftLocalY = hh - newHh;
                break;
            default:
                return;
        }

        var rad = DegToRad(view.AngleDeg);
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        view.Cx += shiftLocalX * cos - shiftLocalY * sin;
        view.Cy += shiftLocalX * sin + shiftLocalY * cos;

        // 有效尺寸含腐蝕膨脹，寫回時扣回 2 * ErodeDilate，避免重複放大。
        view.Width = Math.Max(MinViewSize, newHw * 2.0 - 2.0 * view.ErodeDilate);
        view.Height = Math.Max(MinViewSize, newHh * 2.0 - 2.0 * view.ErodeDilate);
    }

    /// <summary>以多邊形鞋帶公式計算面積。</summary>
    public static double PolygonArea(IReadOnlyList<ViewPoint> points)
    {
        if (points.Count < 3)
            return 0;
        double sum = 0;
        for (int i = 0; i < points.Count; i++)
        {
            var a = points[i];
            var b = points[(i + 1) % points.Count];
            sum += a.X * b.Y - b.X * a.Y;
        }

        return Math.Abs(sum) / 2.0;
    }

    public static bool PointInPolygon(IReadOnlyList<ViewPoint> polygon, double x, double y)
    {
        if (polygon.Count < 3)
            return false;

        bool inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            var pi = polygon[i];
            var pj = polygon[j];
            bool intersect = ((pi.Y > y) != (pj.Y > y)) &&
                             (x < (pj.X - pi.X) * (y - pi.Y) / ((pj.Y - pi.Y) == 0 ? Epsilon : (pj.Y - pi.Y)) + pi.X);
            if (intersect)
                inside = !inside;
        }

        return inside;
    }

    /// <summary>
    /// 旋轉矩形面積 IoU。先用 Sutherland–Hodgman 求交集多邊形，再除以聯集面積。
    /// </summary>
    public static double RotatedRectIoU(ViewItem a, ViewItem b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        var (aw, ah) = EffectiveSize(a);
        var (bw, bh) = EffectiveSize(b);
        if (aw <= 0 || ah <= 0 || bw <= 0 || bh <= 0)
            return 0;

        var polyA = GetCorners(a.Cx, a.Cy, aw, ah, a.AngleDeg);
        var polyB = GetCorners(b.Cx, b.Cy, bw, bh, b.AngleDeg);
        var inter = ClipPolygon(polyA, polyB);
        var interArea = PolygonArea(inter);
        var union = aw * ah + bw * bh - interArea;
        if (union <= Epsilon)
            return 0;
        return Math.Clamp(interArea / union, 0, 1);
    }

    public static double AxisAlignedIoU(AxisAlignedBox a, AxisAlignedBox b)
    {
        var ix1 = Math.Max(a.MinX, b.MinX);
        var iy1 = Math.Max(a.MinY, b.MinY);
        var ix2 = Math.Min(a.MaxX, b.MaxX);
        var iy2 = Math.Min(a.MaxY, b.MaxY);
        var iw = Math.Max(0, ix2 - ix1);
        var ih = Math.Max(0, iy2 - iy1);
        var inter = iw * ih;
        var union = a.Area + b.Area - inter;
        if (union <= Epsilon)
            return 0;
        return inter / union;
    }

    /// <summary>軸對齊矩形是否完全落在另一矩形內。</summary>
    public static bool ContainsBox(AxisAlignedBox outer, AxisAlignedBox inner) =>
        inner.MinX >= outer.MinX - Epsilon &&
        inner.MinY >= outer.MinY - Epsilon &&
        inner.MaxX <= outer.MaxX + Epsilon &&
        inner.MaxY <= outer.MaxY + Epsilon;

    private static List<ViewPoint> ClipPolygon(IReadOnlyList<ViewPoint> subject, IReadOnlyList<ViewPoint> clip)
    {
        var output = subject.ToList();
        for (int i = 0; i < clip.Count; i++)
        {
            if (output.Count == 0)
                break;
            var a = clip[i];
            var b = clip[(i + 1) % clip.Count];
            var input = output;
            output = new List<ViewPoint>();
            for (int j = 0; j < input.Count; j++)
            {
                var p = input[j];
                var q = input[(j + 1) % input.Count];
                bool pin = IsInsideEdge(p, a, b);
                bool qin = IsInsideEdge(q, a, b);
                if (pin && qin)
                {
                    output.Add(q);
                }
                else if (pin && !qin)
                {
                    output.Add(Intersect(p, q, a, b));
                }
                else if (!pin && qin)
                {
                    output.Add(Intersect(p, q, a, b));
                    output.Add(q);
                }
            }
        }

        return output;
    }

    private static bool IsInsideEdge(ViewPoint p, ViewPoint a, ViewPoint b) =>
        (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X) >= -Epsilon;

    private static ViewPoint Intersect(ViewPoint p, ViewPoint q, ViewPoint a, ViewPoint b)
    {
        var rX = q.X - p.X;
        var rY = q.Y - p.Y;
        var sX = b.X - a.X;
        var sY = b.Y - a.Y;
        var denom = rX * sY - rY * sX;
        if (Math.Abs(denom) < Epsilon)
            return q;
        var t = ((a.X - p.X) * sY - (a.Y - p.Y) * sX) / denom;
        return new ViewPoint(p.X + t * rX, p.Y + t * rY);
    }
}
