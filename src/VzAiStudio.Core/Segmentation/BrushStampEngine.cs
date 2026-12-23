namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 圓形／方形畫筆蓋印，以及 Bresenham 連續線筆／方形線筆。線段沿路徑逐點蓋印，避免斷點。
/// </summary>
public static class BrushStampEngine
{
    public static MaskRect Stamp(
        MaskCanvas canvas,
        AnnotationLayerType layer,
        int cx,
        int cy,
        int brushSize,
        BrushShape shape,
        ushort paintValue,
        MaskClip clip,
        bool erase,
        byte? eraseOnlyClass)
    {
        int size = MaskLimits.ClampBrush(brushSize);
        GetSquareBounds(size, out int halfLow, out int halfHigh);
        double radius = size / 2.0;
        double radiusSq = radius * radius + 1e-6;
        int minX = cx - halfLow;
        int maxX = cx + halfHigh;
        int minY = cy - halfLow;
        int maxY = cy + halfHigh;
        var dirty = new MaskRect(0, 0, 0, 0);

        for (int y = minY; y <= maxY; y++)
        {
            for (int x = minX; x <= maxX; x++)
            {
                if (!clip.Allows(x, y))
                    continue;
                int dx = x - cx;
                int dy = y - cy;
                bool hit = shape == BrushShape.Square
                    ? true
                    : dx * dx + dy * dy <= radiusSq;
                if (!hit)
                    continue;
                if (ApplyPixel(canvas, layer, x, y, paintValue, erase, eraseOnlyClass))
                    dirty = dirty.Union(new MaskRect(x, y, 1, 1));
            }
        }

        return dirty;
    }

    public static MaskRect StampLine(
        MaskCanvas canvas,
        AnnotationLayerType layer,
        int x0,
        int y0,
        int x1,
        int y1,
        int brushSize,
        BrushShape shape,
        ushort paintValue,
        MaskClip clip,
        bool erase,
        byte? eraseOnlyClass)
    {
        var dirty = new MaskRect(0, 0, 0, 0);
        foreach (var p in Bresenham(x0, y0, x1, y1))
        {
            dirty = dirty.Union(Stamp(canvas, layer, p.X, p.Y, brushSize, shape, paintValue, clip, erase, eraseOnlyClass));
        }

        return dirty;
    }

    public static MaskRect StampPolyline(
        MaskCanvas canvas,
        AnnotationLayerType layer,
        IReadOnlyList<MaskPoint> points,
        int brushSize,
        BrushShape shape,
        ushort paintValue,
        MaskClip clip,
        bool erase,
        byte? eraseOnlyClass)
    {
        var dirty = new MaskRect(0, 0, 0, 0);
        if (points.Count == 0)
            return dirty;
        dirty = Stamp(canvas, layer, points[0].X, points[0].Y, brushSize, shape, paintValue, clip, erase, eraseOnlyClass);
        for (int i = 1; i < points.Count; i++)
        {
            dirty = dirty.Union(StampLine(canvas, layer, points[i - 1].X, points[i - 1].Y, points[i].X, points[i].Y,
                brushSize, shape, paintValue, clip, erase, eraseOnlyClass));
        }

        return dirty;
    }

    public static IEnumerable<MaskPoint> Bresenham(int x0, int y0, int x1, int y1)
    {
        int dx = Math.Abs(x1 - x0);
        int dy = Math.Abs(y1 - y0);
        int sx = x0 < x1 ? 1 : -1;
        int sy = y0 < y1 ? 1 : -1;
        int err = dx - dy;
        int x = x0, y = y0;
        while (true)
        {
            yield return new MaskPoint(x, y);
            if (x == x1 && y == y1)
                yield break;
            int e2 = 2 * err;
            if (e2 > -dy)
            {
                err -= dy;
                x += sx;
            }

            if (e2 < dx)
            {
                err += dx;
                y += sy;
            }
        }
    }

    public static void GetSquareBounds(int size, out int halfLow, out int halfHigh)
    {
        size = MaskLimits.ClampBrush(size);
        halfLow = (size - 1) / 2;
        halfHigh = size / 2;
    }

    private static bool ApplyPixel(
        MaskCanvas canvas,
        AnnotationLayerType layer,
        int x,
        int y,
        ushort paintValue,
        bool erase,
        byte? eraseOnlyClass)
    {
        int i = canvas.Index(x, y);
        switch (layer)
        {
            case AnnotationLayerType.Defect:
                if (erase)
                {
                    if (canvas.Defect[i] == 0)
                        return false;
                    if (eraseOnlyClass is not null && canvas.Defect[i] != eraseOnlyClass.Value)
                        return false;
                    canvas.Defect[i] = 0;
                    return true;
                }

                if (canvas.Defect[i] == paintValue)
                    return false;
                canvas.Defect[i] = paintValue;
                return true;

            case AnnotationLayerType.FocusLearning:
                return WriteBinary(canvas.Focus, i, erase);
            case AnnotationLayerType.Ignore:
                return WriteBinary(canvas.Ignore, i, erase);
            default:
                return false;
        }
    }

    private static bool WriteBinary(byte[] mask, int i, bool erase)
    {
        byte next = erase ? (byte)0 : (byte)1;
        if (mask[i] == next)
            return false;
        mask[i] = next;
        return true;
    }
}
