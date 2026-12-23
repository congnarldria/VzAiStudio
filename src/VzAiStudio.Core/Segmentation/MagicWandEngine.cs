namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 魔術棒：依顏色相似度泛洪選取相鄰區域。可限制 ROI 避免溢流整圖，並可填補選取區內部封閉孔洞。
/// </summary>
public static class MagicWandEngine
{
    public static byte[] Select(
        RgbImageBuffer image,
        int seedX,
        int seedY,
        double tolerance,
        MaskRect? roi,
        bool fillHoles)
    {
        ArgumentNullException.ThrowIfNull(image);
        var selected = new byte[image.Width * image.Height];
        if ((uint)seedX >= (uint)image.Width || (uint)seedY >= (uint)image.Height)
            return selected;

        var bounds = roi is { } r
            ? MaskRect.ClampTo(r.X, r.Y, r.Width, r.Height, image.Width, image.Height)
            : new MaskRect(0, 0, image.Width, image.Height);
        if (!bounds.Contains(seedX, seedY) || bounds.Width <= 0 || bounds.Height <= 0)
            return selected;

        tolerance = Math.Clamp(tolerance, 0, 512);
        image.GetPixel(seedX, seedY, out var sr, out var sg, out var sb);
        var visited = new bool[selected.Length];
        var queue = new Queue<int>();
        int seedIndex = seedY * image.Width + seedX;
        queue.Enqueue(seedIndex);
        visited[seedIndex] = true;

        int[] dx = [1, -1, 0, 0];
        int[] dy = [0, 0, 1, -1];
        while (queue.Count > 0)
        {
            int i = queue.Dequeue();
            int x = i % image.Width;
            int y = i / image.Width;
            if (image.ColorDistance(x, y, sr, sg, sb) > tolerance)
                continue;
            selected[i] = 1;
            for (int k = 0; k < 4; k++)
            {
                int nx = x + dx[k];
                int ny = y + dy[k];
                if (!bounds.Contains(nx, ny))
                    continue;
                int ni = ny * image.Width + nx;
                if (visited[ni])
                    continue;
                visited[ni] = true;
                queue.Enqueue(ni);
            }
        }

        if (fillHoles)
            FillHoles(selected, image.Width, image.Height, bounds);
        return selected;
    }

    public static MaskRect ApplyToCanvas(
        MaskCanvas canvas,
        AnnotationLayerType layer,
        byte[] selected,
        ushort paintValue,
        MaskClip clip)
    {
        var dirty = new MaskRect(0, 0, 0, 0);
        int n = Math.Min(selected.Length, canvas.PixelCount);
        for (int i = 0; i < n; i++)
        {
            if (selected[i] == 0)
                continue;
            int x = i % canvas.Width;
            int y = i / canvas.Width;
            if (!clip.Allows(x, y))
                continue;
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

            dirty = dirty.Union(new MaskRect(x, y, 1, 1));
        }

        return dirty;
    }

    /// <summary>把選取區內部、無法從 ROI 邊界走到的背景孔洞填滿。</summary>
    public static void FillHoles(byte[] selected, int width, int height, MaskRect bounds)
    {
        var reachable = new bool[selected.Length];
        var queue = new Queue<int>();

        void TryEnqueue(int x, int y)
        {
            if (!bounds.Contains(x, y))
                return;
            int i = y * width + x;
            if (reachable[i] || selected[i] != 0)
                return;
            reachable[i] = true;
            queue.Enqueue(i);
        }

        for (int x = bounds.X; x < bounds.Right; x++)
        {
            TryEnqueue(x, bounds.Y);
            TryEnqueue(x, bounds.Bottom - 1);
        }

        for (int y = bounds.Y; y < bounds.Bottom; y++)
        {
            TryEnqueue(bounds.X, y);
            TryEnqueue(bounds.Right - 1, y);
        }

        int[] dx = [1, -1, 0, 0];
        int[] dy = [0, 0, 1, -1];
        while (queue.Count > 0)
        {
            int i = queue.Dequeue();
            int x = i % width;
            int y = i / width;
            for (int k = 0; k < 4; k++)
                TryEnqueue(x + dx[k], y + dy[k]);
        }

        for (int y = bounds.Y; y < bounds.Bottom; y++)
        {
            for (int x = bounds.X; x < bounds.Right; x++)
            {
                int i = y * width + x;
                if (selected[i] == 0 && !reachable[i])
                    selected[i] = 1;
            }
        }
    }
}
