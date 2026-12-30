namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 連通區域萃取。缺陷依類別分開計算 8 連通；並估算外接旋轉框角度、位置、寬高與像素面積。
/// </summary>
public static class ConnectedComponentEngine
{
    public static List<AnnotationComponentInfo> Extract(
        MaskCanvas canvas,
        string imageId,
        string viewId,
        LabelPalette palette,
        bool includeFocus = true,
        bool includeIgnore = true)
    {
        var result = new List<AnnotationComponentInfo>();
        var classIds = new HashSet<byte>();
        for (int i = 0; i < canvas.Defect.Length; i++)
        {
            if (canvas.Defect[i] != 0)
                classIds.Add((byte)canvas.Defect[i]);
        }

        foreach (var classId in classIds.OrderBy(v => v))
        {
            var label = palette.Classes.FirstOrDefault(c => c.Id == classId);
            ExtractBinary(
                canvas,
                imageId,
                viewId,
                AnnotationLayerType.Defect,
                classId,
                label?.Name ?? $"類別{classId}",
                label?.Color ?? LabelPaletteService.DefaultDefectColor,
                i => canvas.Defect[i] == classId,
                result,
                LabelClassAttributes.NormalizeClassAttribute(label?.Attribute));
        }

        if (includeFocus)
        {
            ExtractBinary(canvas, imageId, viewId, AnnotationLayerType.FocusLearning, 0, "重點學習區", "#F1C40F",
                i => canvas.Focus[i] != 0, result, LabelClassAttributes.FocusLearning);
        }

        if (includeIgnore)
        {
            ExtractBinary(canvas, imageId, viewId, AnnotationLayerType.Ignore, 0, "不學習區", "#7D8798",
                i => canvas.Ignore[i] != 0, result, LabelClassAttributes.Ignore);
        }

        return result;
    }

    private static void ExtractBinary(
        MaskCanvas canvas,
        string imageId,
        string viewId,
        AnnotationLayerType layer,
        byte classId,
        string className,
        string classColor,
        Func<int, bool> predicate,
        List<AnnotationComponentInfo> output,
        string classAttribute)
    {
        var visited = new bool[canvas.PixelCount];
        int[] dx = [1, -1, 0, 0, 1, 1, -1, -1];
        int[] dy = [0, 0, 1, -1, 1, -1, 1, -1];
        int serial = 0;
        var queue = new Queue<int>();
        var pixels = new List<MaskPoint>();

        for (int y = 0; y < canvas.Height; y++)
        {
            for (int x = 0; x < canvas.Width; x++)
            {
                int start = canvas.Index(x, y);
                if (visited[start] || !predicate(start))
                    continue;

                pixels.Clear();
                queue.Enqueue(start);
                visited[start] = true;
                int minX = x, minY = y, maxX = x, maxY = y;
                while (queue.Count > 0)
                {
                    int i = queue.Dequeue();
                    int cx = i % canvas.Width;
                    int cy = i / canvas.Width;
                    pixels.Add(new MaskPoint(cx, cy));
                    if (cx < minX) minX = cx;
                    if (cy < minY) minY = cy;
                    if (cx > maxX) maxX = cx;
                    if (cy > maxY) maxY = cy;
                    for (int k = 0; k < 8; k++)
                    {
                        int nx = cx + dx[k];
                        int ny = cy + dy[k];
                        if (!canvas.InBounds(nx, ny))
                            continue;
                        int ni = canvas.Index(nx, ny);
                        if (visited[ni] || !predicate(ni))
                            continue;
                        visited[ni] = true;
                        queue.Enqueue(ni);
                    }
                }

                serial++;
                var (angle, boxW, boxH) = EstimateOrientedBox(pixels);
                double cxMean = pixels.Average(p => p.X);
                double cyMean = pixels.Average(p => p.Y);
                output.Add(new AnnotationComponentInfo
                {
                    ComponentId = $"{imageId}:{viewId}:{layer}:{classId}:{serial}",
                    ImageId = imageId,
                    ViewId = viewId,
                    Layer = layer,
                    ClassId = classId,
                    ClassName = className,
                    ClassColor = classColor,
                    X = minX,
                    Y = minY,
                    Width = maxX - minX + 1,
                    Height = maxY - minY + 1,
                    AngleDeg = angle,
                    Area = pixels.Count,
                    CenterX = cxMean,
                    CenterY = cyMean,
                    ClassAttribute = classAttribute
                });
                _ = boxW;
                _ = boxH;
            }
        }
    }

    /// <summary>以主軸角度近似外接旋轉框。點數過少時角度為 0。</summary>
    public static (double AngleDeg, double Width, double Height) EstimateOrientedBox(IReadOnlyList<MaskPoint> pixels)
    {
        if (pixels.Count == 0)
            return (0, 0, 0);
        if (pixels.Count == 1)
            return (0, 1, 1);

        double mx = pixels.Average(p => p.X);
        double my = pixels.Average(p => p.Y);
        double xx = 0, yy = 0, xy = 0;
        foreach (var p in pixels)
        {
            double dx = p.X - mx;
            double dy = p.Y - my;
            xx += dx * dx;
            yy += dy * dy;
            xy += dx * dy;
        }

        double angle = 0.5 * Math.Atan2(2 * xy, xx - yy);
        double angleDeg = angle * 180.0 / Math.PI;
        double cos = Math.Cos(angle);
        double sin = Math.Sin(angle);
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (var p in pixels)
        {
            double dx = p.X - mx;
            double dy = p.Y - my;
            double rx = dx * cos + dy * sin;
            double ry = -dx * sin + dy * cos;
            if (rx < minX) minX = rx;
            if (ry < minY) minY = ry;
            if (rx > maxX) maxX = rx;
            if (ry > maxY) maxY = ry;
        }

        return (angleDeg, maxX - minX + 1, maxY - minY + 1);
    }
}
