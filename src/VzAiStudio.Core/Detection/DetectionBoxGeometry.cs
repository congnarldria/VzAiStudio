using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Detection;

/// <summary>
/// 檢測框與幾何增強同步變換。翻轉、旋轉、平移、縮放、扭曲都會改寫框座標。
/// </summary>
public static class DetectionBoxGeometry
{
    public static DetectionBox FromDrag(double x0, double y0, double x1, double y1, byte classId)
    {
        var box = new DetectionBox
        {
            ClassId = classId,
            X = Math.Min(x0, x1),
            Y = Math.Min(y0, y1),
            Width = Math.Abs(x1 - x0),
            Height = Math.Abs(y1 - y0)
        };
        box.Normalize();
        if (box.Width < 1) box.Width = 1;
        if (box.Height < 1) box.Height = 1;
        return box;
    }

    public static DetectionBox PlaceStandard(double cx, double cy, double width, double height, byte classId)
    {
        width = Math.Max(2, width);
        height = Math.Max(2, height);
        return new DetectionBox
        {
            ClassId = classId,
            X = cx - width * 0.5,
            Y = cy - height * 0.5,
            Width = width,
            Height = height
        };
    }

    public static double IoU(DetectionBox a, DetectionBox b)
    {
        double x1 = Math.Max(a.X, b.X);
        double y1 = Math.Max(a.Y, b.Y);
        double x2 = Math.Min(a.Right, b.Right);
        double y2 = Math.Min(a.Bottom, b.Bottom);
        double iw = Math.Max(0, x2 - x1);
        double ih = Math.Max(0, y2 - y1);
        double inter = iw * ih;
        double uni = a.Area + b.Area - inter;
        return uni <= 1e-9 ? 0 : inter / uni;
    }

    public static DetectionBox FlipHorizontal(DetectionBox box, int width)
    {
        var t = box.Clone();
        t.X = width - box.X - box.Width;
        return t;
    }

    public static DetectionBox FlipVertical(DetectionBox box, int height)
    {
        var t = box.Clone();
        t.Y = height - box.Y - box.Height;
        return t;
    }

    public static DetectionBox Rotate180(DetectionBox box, int width, int height)
    {
        var t = FlipHorizontal(box, width);
        return FlipVertical(t, height);
    }

    /// <summary>順時針 90 度：新寬＝舊高、新高＝舊寬。</summary>
    public static DetectionBox Rotate90Cw(DetectionBox box, int width, int height)
    {
        _ = width;
        return new DetectionBox
        {
            Id = box.Id,
            ClassId = box.ClassId,
            Score = box.Score,
            Visible = box.Visible,
            X = height - box.Y - box.Height,
            Y = box.X,
            Width = box.Height,
            Height = box.Width
        };
    }

    public static DetectionBox Translate(DetectionBox box, double dx, double dy)
    {
        var t = box.Clone();
        t.X += dx;
        t.Y += dy;
        return t;
    }

    public static DetectionBox ScaleAroundCenter(DetectionBox box, int width, int height, double scale)
    {
        double cx = (width - 1) * 0.5;
        double cy = (height - 1) * 0.5;
        double ncx = cx + (box.CenterX - cx) * scale;
        double ncy = cy + (box.CenterY - cy) * scale;
        return new DetectionBox
        {
            Id = box.Id,
            ClassId = box.ClassId,
            Score = box.Score,
            Visible = box.Visible,
            X = ncx - box.Width * scale * 0.5,
            Y = ncy - box.Height * scale * 0.5,
            Width = box.Width * scale,
            Height = box.Height * scale
        };
    }

    public static DetectionBox RotateAroundCenter(DetectionBox box, int width, int height, double angleDeg)
    {
        double rad = angleDeg * Math.PI / 180.0;
        double cs = Math.Cos(rad);
        double sn = Math.Sin(rad);
        double cx = (width - 1) * 0.5;
        double cy = (height - 1) * 0.5;
        var corners = Corners(box);
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var (x, y) in corners)
        {
            double dx = x - cx;
            double dy = y - cy;
            double nx = cx + dx * cs - dy * sn;
            double ny = cy + dx * sn + dy * cs;
            minX = Math.Min(minX, nx);
            minY = Math.Min(minY, ny);
            maxX = Math.Max(maxX, nx);
            maxY = Math.Max(maxY, ny);
        }

        return new DetectionBox
        {
            Id = box.Id,
            ClassId = box.ClassId,
            Score = box.Score,
            Visible = box.Visible,
            X = minX,
            Y = minY,
            Width = Math.Max(1, maxX - minX),
            Height = Math.Max(1, maxY - minY)
        };
    }

    public static DetectionBox DistortShear(DetectionBox box, int height, double shear)
    {
        var corners = Corners(box);
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var (x, y) in corners)
        {
            double nx = x + shear * (y - height * 0.5);
            minX = Math.Min(minX, nx);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, nx);
            maxY = Math.Max(maxY, y);
        }

        return new DetectionBox
        {
            Id = box.Id,
            ClassId = box.ClassId,
            Score = box.Score,
            Visible = box.Visible,
            X = minX,
            Y = minY,
            Width = Math.Max(1, maxX - minX),
            Height = Math.Max(1, maxY - minY)
        };
    }

    /// <summary>
    /// 依幾何增強設定變換框。回傳新影像寬高（90 度旋轉會對調）。
    /// 預處理增強不改座標。
    /// </summary>
    public static (List<DetectionBox> Boxes, int Width, int Height) ApplyGeometry(
        IReadOnlyList<DetectionBox> boxes,
        int width,
        int height,
        GeometryAugmentConfig geometry,
        GeometryAugmentSample sample)
    {
        ArgumentNullException.ThrowIfNull(boxes);
        geometry ??= new GeometryAugmentConfig();
        sample ??= new GeometryAugmentSample();
        var current = boxes.Select(b => b.Clone()).ToList();
        int w = width;
        int h = height;

        if (geometry.FlipHorizontal && sample.FlipHorizontal)
            current = current.Select(b => FlipHorizontal(b, w)).ToList();
        if (geometry.FlipVertical && sample.FlipVertical)
            current = current.Select(b => FlipVertical(b, h)).ToList();
        if (geometry.Rotate180 && sample.Rotate180)
            current = current.Select(b => Rotate180(b, w, h)).ToList();
        if (geometry.Rotate90 && sample.Rotate90)
        {
            current = current.Select(b => Rotate90Cw(b, w, h)).ToList();
            (w, h) = (h, w);
        }

        if (geometry.ShiftHorizontal || geometry.ShiftVertical)
        {
            double dx = geometry.ShiftHorizontal ? sample.ShiftX : 0;
            double dy = geometry.ShiftVertical ? sample.ShiftY : 0;
            current = current.Select(b => Translate(b, dx, dy)).ToList();
        }

        if (geometry.CropOverflow && (Math.Abs(sample.CropX) > 1e-9 || Math.Abs(sample.CropY) > 1e-9))
            current = current.Select(b => Translate(b, -sample.CropX, -sample.CropY)).ToList();

        if (geometry.SlightRotate && Math.Abs(sample.RotateDeg) > 1e-9)
            current = current.Select(b => RotateAroundCenter(b, w, h, sample.RotateDeg)).ToList();

        if (geometry.Scale && Math.Abs(sample.Scale - 1) > 1e-9)
            current = current.Select(b => ScaleAroundCenter(b, w, h, sample.Scale)).ToList();

        if (geometry.Distort && Math.Abs(sample.Shear) > 1e-9)
            current = current.Select(b => DistortShear(b, h, sample.Shear)).ToList();

        foreach (var box in current)
            box.ClampTo(w, h);

        current = current.Where(b => b.Width >= 1 && b.Height >= 1).ToList();
        return (current, w, h);
    }

    /// <summary>框中心是否落在不學習區，或與不學習區外接矩形 IoU 重疊。</summary>
    public static bool OverlapsIgnore(DetectionBox box, byte[]? ignore, int width, int height, double iouThreshold = 0.1)
    {
        if (ignore is null || ignore.Length < width * height)
            return false;
        int cx = (int)Math.Round(box.CenterX);
        int cy = (int)Math.Round(box.CenterY);
        if ((uint)cx < (uint)width && (uint)cy < (uint)height && ignore[cy * width + cx] != 0)
            return true;

        int minX = width, minY = height, maxX = -1, maxY = -1;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (ignore[y * width + x] == 0)
                    continue;
                minX = Math.Min(minX, x);
                minY = Math.Min(minY, y);
                maxX = Math.Max(maxX, x);
                maxY = Math.Max(maxY, y);
            }
        }

        if (maxX < 0)
            return false;
        var ignoreBox = new DetectionBox
        {
            X = minX,
            Y = minY,
            Width = maxX - minX + 1,
            Height = maxY - minY + 1
        };
        return IoU(box, ignoreBox) >= iouThreshold;
    }

    private static (double X, double Y)[] Corners(DetectionBox box) =>
    [
        (box.X, box.Y),
        (box.Right, box.Y),
        (box.X, box.Bottom),
        (box.Right, box.Bottom)
    ];
}

/// <summary>一次幾何增強的抽樣結果，方便測試重現。</summary>
public sealed class GeometryAugmentSample
{
    public bool FlipHorizontal { get; set; }
    public bool FlipVertical { get; set; }
    public bool Rotate90 { get; set; }
    public bool Rotate180 { get; set; }
    public double ShiftX { get; set; }
    public double ShiftY { get; set; }
    public double CropX { get; set; }
    public double CropY { get; set; }
    public double RotateDeg { get; set; }
    public double Scale { get; set; } = 1;
    public double Shear { get; set; }
}
