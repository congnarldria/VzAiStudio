namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 指定類別的腐蝕／膨脹。正值膨脹、負值腐蝕。膨脹只寫入背景，不覆蓋其他類別；腐蝕只清除該類別。
/// 邊界外視為背景，不會越界寫入。
/// </summary>
public static class MorphologyEngine
{
    public static MaskRect ApplyToClass(
        MaskCanvas canvas,
        AnnotationLayerType layer,
        byte classId,
        int radius,
        StructuringElementShape shape,
        MaskClip clip)
    {
        if (radius == 0)
            return new MaskRect(0, 0, 0, 0);
        int r = Math.Abs(radius);
        r = Math.Min(r, MaskLimits.MaxBrushSize);
        var source = ExtractBinary(canvas, layer, classId);
        var result = radius > 0
            ? Dilate(source, canvas.Width, canvas.Height, r, shape)
            : Erode(source, canvas.Width, canvas.Height, r, shape);

        var dirty = new MaskRect(0, 0, 0, 0);
        for (int y = 0; y < canvas.Height; y++)
        {
            for (int x = 0; x < canvas.Width; x++)
            {
                if (!clip.Allows(x, y))
                    continue;
                int i = canvas.Index(x, y);
                bool next = result[i];
                bool prev = source[i];
                if (next == prev)
                    continue;
                WriteBinary(canvas, layer, classId, i, next);
                dirty = dirty.Union(new MaskRect(x, y, 1, 1));
            }
        }

        return dirty;
    }

    public static bool[] Dilate(bool[] source, int width, int height, int radius, StructuringElementShape shape)
    {
        var dest = new bool[source.Length];
        double rSq = radius * radius + 1e-6;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (!source[y * width + x])
                    continue;
                for (int dy = -radius; dy <= radius; dy++)
                {
                    int ny = y + dy;
                    if ((uint)ny >= (uint)height)
                        continue;
                    for (int dx = -radius; dx <= radius; dx++)
                    {
                        int nx = x + dx;
                        if ((uint)nx >= (uint)width)
                            continue;
                        if (shape == StructuringElementShape.Circle && dx * dx + dy * dy > rSq)
                            continue;
                        dest[ny * width + nx] = true;
                    }
                }
            }
        }

        return dest;
    }

    public static bool[] Erode(bool[] source, int width, int height, int radius, StructuringElementShape shape)
    {
        var dest = new bool[source.Length];
        double rSq = radius * radius + 1e-6;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (!source[y * width + x])
                    continue;
                bool keep = true;
                for (int dy = -radius; dy <= radius && keep; dy++)
                {
                    int ny = y + dy;
                    for (int dx = -radius; dx <= radius; dx++)
                    {
                        if (shape == StructuringElementShape.Circle && dx * dx + dy * dy > rSq)
                            continue;
                        int nx = x + dx;
                        if ((uint)nx >= (uint)width || (uint)ny >= (uint)height || !source[ny * width + nx])
                        {
                            keep = false;
                            break;
                        }
                    }
                }

                dest[y * width + x] = keep;
            }
        }

        return dest;
    }

    public static void Invert(
        MaskCanvas canvas,
        AnnotationLayerType layer,
        byte paintClassId,
        MaskClip clip)
    {
        for (int y = 0; y < canvas.Height; y++)
        {
            for (int x = 0; x < canvas.Width; x++)
            {
                if (!clip.Allows(x, y))
                    continue;
                int i = canvas.Index(x, y);
                switch (layer)
                {
                    case AnnotationLayerType.Defect:
                        canvas.Defect[i] = canvas.Defect[i] == 0 ? paintClassId : (ushort)0;
                        break;
                    case AnnotationLayerType.FocusLearning:
                        canvas.Focus[i] = canvas.Focus[i] == 0 ? (byte)1 : (byte)0;
                        break;
                    case AnnotationLayerType.Ignore:
                        canvas.Ignore[i] = canvas.Ignore[i] == 0 ? (byte)1 : (byte)0;
                        break;
                }
            }
        }
    }

    private static bool[] ExtractBinary(MaskCanvas canvas, AnnotationLayerType layer, byte classId)
    {
        var bits = new bool[canvas.PixelCount];
        switch (layer)
        {
            case AnnotationLayerType.Defect:
                for (int i = 0; i < bits.Length; i++)
                    bits[i] = canvas.Defect[i] == classId;
                break;
            case AnnotationLayerType.FocusLearning:
                for (int i = 0; i < bits.Length; i++)
                    bits[i] = canvas.Focus[i] != 0;
                break;
            case AnnotationLayerType.Ignore:
                for (int i = 0; i < bits.Length; i++)
                    bits[i] = canvas.Ignore[i] != 0;
                break;
        }

        return bits;
    }

    private static void WriteBinary(MaskCanvas canvas, AnnotationLayerType layer, byte classId, int i, bool on)
    {
        switch (layer)
        {
            case AnnotationLayerType.Defect:
                if (on)
                {
                    // 膨脹只填背景，避免誤傷其他類別。
                    if (canvas.Defect[i] == 0)
                        canvas.Defect[i] = classId;
                }
                else if (canvas.Defect[i] == classId)
                {
                    canvas.Defect[i] = 0;
                }

                break;
            case AnnotationLayerType.FocusLearning:
                canvas.Focus[i] = on ? (byte)1 : (byte)0;
                break;
            case AnnotationLayerType.Ignore:
                canvas.Ignore[i] = on ? (byte)1 : (byte)0;
                break;
        }
    }
}
