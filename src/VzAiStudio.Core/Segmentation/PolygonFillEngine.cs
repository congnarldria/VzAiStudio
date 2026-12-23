namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 掃描線多邊形填充。使用奇偶規則，可處理凹多邊形、L 型與自交輪廓，不因自交而崩潰。
/// </summary>
public static class PolygonFillEngine
{
    public static MaskRect Fill(
        MaskCanvas canvas,
        AnnotationLayerType layer,
        IReadOnlyList<MaskPoint> points,
        ushort paintValue,
        MaskClip clip)
    {
        var dirty = new MaskRect(0, 0, 0, 0);
        if (points is null || points.Count < 3)
            return dirty;

        var ring = CloseRing(points);
        int minY = ring.Min(p => p.Y);
        int maxY = ring.Max(p => p.Y);
        minY = Math.Clamp(minY, 0, canvas.Height - 1);
        maxY = Math.Clamp(maxY, 0, canvas.Height - 1);

        var nodes = new List<int>(ring.Count);
        for (int y = minY; y <= maxY; y++)
        {
            nodes.Clear();
            for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
            {
                int yi = ring[i].Y;
                int yj = ring[j].Y;
                if (yi == yj)
                    continue;
                // 半開區間 [min, max)，避免頂點被重複計算。
                if ((yi <= y && yj > y) || (yj <= y && yi > y))
                {
                    double x = ring[i].X + (double)(y - yi) / (yj - yi) * (ring[j].X - ring[i].X);
                    nodes.Add((int)Math.Round(x));
                }
            }

            nodes.Sort();
            for (int n = 0; n + 1 < nodes.Count; n += 2)
            {
                int xStart = Math.Clamp(nodes[n], 0, canvas.Width - 1);
                int xEnd = Math.Clamp(nodes[n + 1], 0, canvas.Width - 1);
                if (xEnd < xStart)
                    (xStart, xEnd) = (xEnd, xStart);
                for (int x = xStart; x <= xEnd; x++)
                {
                    if (!clip.Allows(x, y))
                        continue;
                    Paint(canvas, layer, x, y, paintValue);
                    dirty = dirty.Union(new MaskRect(x, y, 1, 1));
                }
            }
        }

        // 補上輪廓本身，避免掃描線漏邊。
        for (int i = 0; i < ring.Count - 1; i++)
        {
            foreach (var p in BrushStampEngine.Bresenham(ring[i].X, ring[i].Y, ring[i + 1].X, ring[i + 1].Y))
            {
                if (!clip.Allows(p.X, p.Y))
                    continue;
                Paint(canvas, layer, p.X, p.Y, paintValue);
                dirty = dirty.Union(new MaskRect(p.X, p.Y, 1, 1));
            }
        }

        return dirty;
    }

    public static MaskRect FillCircle(
        MaskCanvas canvas,
        AnnotationLayerType layer,
        int cx,
        int cy,
        double radius,
        ushort paintValue,
        MaskClip clip)
    {
        var dirty = new MaskRect(0, 0, 0, 0);
        if (radius < 0 || double.IsNaN(radius) || double.IsInfinity(radius))
            return dirty;
        int r = (int)Math.Ceiling(radius);
        double rSq = radius * radius + 1e-6;
        for (int y = cy - r; y <= cy + r; y++)
        {
            for (int x = cx - r; x <= cx + r; x++)
            {
                if (!clip.Allows(x, y))
                    continue;
                int dx = x - cx;
                int dy = y - cy;
                if (dx * dx + dy * dy <= rSq)
                {
                    Paint(canvas, layer, x, y, paintValue);
                    dirty = dirty.Union(new MaskRect(x, y, 1, 1));
                }
            }
        }

        return dirty;
    }

    private static List<MaskPoint> CloseRing(IReadOnlyList<MaskPoint> points)
    {
        var ring = new List<MaskPoint>(points.Count + 1);
        foreach (var p in points)
        {
            if (ring.Count == 0 || ring[^1] != p)
                ring.Add(p);
        }

        if (ring.Count >= 2 && ring[0] != ring[^1])
            ring.Add(ring[0]);
        return ring;
    }

    private static void Paint(MaskCanvas canvas, AnnotationLayerType layer, int x, int y, ushort paintValue)
    {
        int i = canvas.Index(x, y);
        switch (layer)
        {
            case AnnotationLayerType.Defect:
                canvas.Defect[i] = paintValue;
                break;
            case AnnotationLayerType.FocusLearning:
                canvas.Focus[i] = 1;
                break;
            case AnnotationLayerType.Ignore:
                canvas.Ignore[i] = 1;
                break;
        }
    }
}
