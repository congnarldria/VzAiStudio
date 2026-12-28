using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Pipeline;

/// <summary>
/// 上游分割遮罩 → 裁切檢視小圖。對標兩段分割之間的視圖轉換：
/// 預設不旋轉，以軸對齊外接矩形直接裁切；可選旋轉轉正後再交給下游分割。
/// 並提供完整座標反算，把小圖上的缺陷遮罩、輪廓、外接框與中心點映回原圖。
/// </summary>
public sealed class SegmentationCropViewService
{
    /// <summary>防呆尺寸上限。</summary>
    public const int MaxOutputSide = 8192;

    /// <summary>
    /// 依上游類別遮罩計算裁切檢視。mask 為單通道類別圖，0 代表背景。
    /// </summary>
    public IReadOnlyList<CropView> BuildCropViews(
        RgbImageBuffer image,
        byte[] classMask,
        SegmentationCropOptions options)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(classMask);
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);
        if (classMask.Length < image.Width * image.Height)
            throw new StudioException("上游分割遮罩尺寸與原圖不一致。");

        bool Match(int classId)
        {
            if (options.ClassId is int id && classId != id)
                return false;
            if (!string.IsNullOrWhiteSpace(options.ClassName))
            {
                string name = ResolveClassName(classId, options);
                if (!string.Equals(name, options.ClassName, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            return options.ClassId is not null || !string.IsNullOrWhiteSpace(options.ClassName);
        }

        var components = CropMaskGeometry.ExtractComponents(
            classMask,
            image.Width,
            image.Height,
            Match,
            id => ResolveClassName(id, options),
            options.MinComponentArea);

        if (components.Count == 0)
            return [];

        if (options.ComponentMode == CropComponentMode.LargestComponent)
            components = [components.OrderByDescending(c => c.Area).ThenBy(c => c.Index).First()];

        var views = new List<CropView>(components.Count);
        foreach (var component in components)
            views.Add(BuildOne(image, component, options));
        return views;
    }

    /// <summary>把小圖上的缺陷反算回原圖座標系。</summary>
    public MappedDefect MapDefectToOriginal(CropView view, CropDefectSample defect)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(defect);
        ArgumentNullException.ThrowIfNull(view.Transform);

        var mappedContour = defect.Contour.Select(p => view.Transform.MapCropToOriginal(p.X, p.Y)).ToList();
        var mappedCenter = view.Transform.MapCropToOriginal(defect.Center.X, defect.Center.Y);
        var mappedBox = MapBox(view.Transform, defect.Box);
        byte[]? originalMask = null;
        double area = Math.Max(0, defect.Box.Width) * Math.Max(0, defect.Box.Height);
        if (defect.Mask is not null)
        {
            int mw = defect.MaskWidth > 0 ? defect.MaskWidth : view.Width;
            int mh = defect.MaskHeight > 0 ? defect.MaskHeight : view.Height;
            originalMask = MapMaskToOriginal(view, defect.Mask, mw, mh);
            area = originalMask.Count(v => v != 0);
        }
        else if (mappedContour.Count >= 3)
        {
            area = Math.Abs(PolygonArea(mappedContour));
        }

        return new MappedDefect
        {
            Id = defect.Id,
            CropViewId = view.Id,
            ClassId = defect.ClassId,
            ClassName = defect.ClassName,
            Score = defect.Score,
            Area = area,
            Box = mappedBox,
            Center = mappedCenter,
            Contour = mappedContour,
            OriginalMask = originalMask
        };
    }

    /// <summary>把小圖遮罩以最近鄰反投影回原圖尺寸。不在小圖內的原圖像素維持 0。</summary>
    public byte[] MapMaskToOriginal(CropView view, byte[] cropMask, int maskWidth, int maskHeight)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(cropMask);
        if (maskWidth <= 0 || maskHeight <= 0)
            throw new StudioException("小圖遮罩寬高必須大於 0。");
        if (cropMask.Length < maskWidth * maskHeight)
            throw new StudioException("小圖遮罩緩衝長度不足。");

        int ow = view.Transform.OriginalWidth;
        int oh = view.Transform.OriginalHeight;
        var dest = new byte[ow * oh];

        // 先以原圖像素拉樣：旋轉後最近鄰可能漏掉單像素，因此後面再補推一次。
        for (int oy = 0; oy < oh; oy++)
        {
            for (int ox = 0; ox < ow; ox++)
            {
                var crop = view.Transform.MapOriginalToCrop(ox, oy);
                int sx = (int)Math.Round(crop.X);
                int sy = (int)Math.Round(crop.Y);
                if ((uint)sx >= (uint)maskWidth || (uint)sy >= (uint)maskHeight)
                    continue;
                dest[oy * ow + ox] = cropMask[sy * maskWidth + sx];
            }
        }

        // 再把小圖非零像素推回原圖，避免旋轉網格錯位造成缺陷消失。
        for (int cy = 0; cy < maskHeight; cy++)
        {
            for (int cx = 0; cx < maskWidth; cx++)
            {
                byte label = cropMask[cy * maskWidth + cx];
                if (label == 0)
                    continue;
                var orig = view.Transform.MapCropToOriginal(cx, cy);
                StampOriginalNeighborhood(dest, ow, oh, orig.X, orig.Y, label);
            }
        }

        return dest;
    }

    /// <summary>把小圖輪廓逐點反算回原圖。</summary>
    public List<CropPoint> MapPolygonToOriginal(CropView view, IReadOnlyList<CropPoint> polygon)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(polygon);
        return polygon.Select(p => view.Transform.MapCropToOriginal(p.X, p.Y)).ToList();
    }

    private static CropView BuildOne(RgbImageBuffer image, MaskComponent component, SegmentationCropOptions options)
    {
        int padding = Math.Max(0, options.Padding);
        if (!options.EnableRotationDeskew)
        {
            int x0 = component.MinX - padding;
            int y0 = component.MinY - padding;
            int x1 = component.MaxX + padding;
            int y1 = component.MaxY + padding;
            int cropW = Math.Clamp(x1 - x0 + 1, 1, MaxOutputSide);
            int cropH = Math.Clamp(y1 - y0 + 1, 1, MaxOutputSide);
            var cropped = CropAxisAligned(image, x0, y0, cropW, cropH);
            return new CropView
            {
                ClassId = component.ClassId,
                ClassName = component.ClassName,
                ComponentIndex = component.Index,
                ComponentArea = component.Area,
                RotationDeskewApplied = false,
                Image = cropped,
                Transform = new CropViewTransform
                {
                    AxisAligned = true,
                    OriginX = x0,
                    OriginY = y0,
                    CropWidth = cropW,
                    CropHeight = cropH,
                    OriginalWidth = image.Width,
                    OriginalHeight = image.Height,
                    CenterX = x0 + cropW / 2.0,
                    CenterY = y0 + cropH / 2.0,
                    RectWidth = cropW,
                    RectHeight = cropH,
                    AngleDeg = 0
                }
            };
        }

        var rect = CropMaskGeometry.MinAreaRect(component.Pixels);
        double rectW = Math.Max(1.0, rect.Width + padding * 2.0);
        double rectH = Math.Max(1.0, rect.Height + padding * 2.0);
        int outW = Math.Clamp((int)Math.Round(rectW), 1, MaxOutputSide);
        int outH = Math.Clamp((int)Math.Round(rectH), 1, MaxOutputSide);
        var deskewed = CropRotatedBilinear(image, rect.CenterX, rect.CenterY, outW, outH, rect.AngleDeg);
        return new CropView
        {
            ClassId = component.ClassId,
            ClassName = component.ClassName,
            ComponentIndex = component.Index,
            ComponentArea = component.Area,
            RotationDeskewApplied = true,
            Image = deskewed,
            Transform = new CropViewTransform
            {
                AxisAligned = false,
                OriginX = 0,
                OriginY = 0,
                CropWidth = outW,
                CropHeight = outH,
                OriginalWidth = image.Width,
                OriginalHeight = image.Height,
                CenterX = rect.CenterX,
                CenterY = rect.CenterY,
                RectWidth = outW,
                RectHeight = outH,
                AngleDeg = rect.AngleDeg
            }
        };
    }

    /// <summary>軸對齊整數裁切，超出原圖的像素補 0，不做任何插值。</summary>
    public static RgbImageBuffer CropAxisAligned(RgbImageBuffer source, int originX, int originY, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (width <= 0 || height <= 0)
            throw new StudioException("裁切寬高必須大於 0。");

        var rgb = new byte[checked(width * height * 3)];
        for (int y = 0; y < height; y++)
        {
            int sy = originY + y;
            for (int x = 0; x < width; x++)
            {
                int sx = originX + x;
                if ((uint)sx >= (uint)source.Width || (uint)sy >= (uint)source.Height)
                    continue;
                int si = source.Index(sx, sy);
                int di = (y * width + x) * 3;
                rgb[di] = source.Rgb[si];
                rgb[di + 1] = source.Rgb[si + 1];
                rgb[di + 2] = source.Rgb[si + 2];
            }
        }

        return new RgbImageBuffer(width, height, rgb, source.IsGrayscale);
    }

    /// <summary>依旋轉矩形做雙線性插值裁切，把歪斜工件拉成水平。</summary>
    public static RgbImageBuffer CropRotatedBilinear(
        RgbImageBuffer source,
        double centerX,
        double centerY,
        int width,
        int height,
        double angleDeg)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (width <= 0 || height <= 0)
            throw new StudioException("旋轉裁切寬高必須大於 0。");

        var rgb = new byte[checked(width * height * 3)];
        double rad = angleDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        double halfW = width * 0.5;
        double halfH = height * 0.5;

        for (int y = 0; y < height; y++)
        {
            double ly = (y + 0.5) - halfH;
            for (int x = 0; x < width; x++)
            {
                double lx = (x + 0.5) - halfW;
                double sx = centerX + lx * cos - ly * sin - 0.5;
                double sy = centerY + lx * sin + ly * cos - 0.5;
                SampleBilinear(source, sx, sy, out byte r, out byte g, out byte b);
                int di = (y * width + x) * 3;
                rgb[di] = r;
                rgb[di + 1] = g;
                rgb[di + 2] = b;
            }
        }

        return new RgbImageBuffer(width, height, rgb, source.IsGrayscale);
    }

    private static void StampOriginalNeighborhood(byte[] dest, int width, int height, double x, double y, byte label)
    {
        int x0 = (int)Math.Floor(x);
        int y0 = (int)Math.Floor(y);
        for (int oy = y0; oy <= y0 + 1; oy++)
        {
            for (int ox = x0; ox <= x0 + 1; ox++)
            {
                if ((uint)ox >= (uint)width || (uint)oy >= (uint)height)
                    continue;
                int i = oy * width + ox;
                if (dest[i] == 0)
                    dest[i] = label;
            }
        }

        int nx = (int)Math.Round(x);
        int ny = (int)Math.Round(y);
        if ((uint)nx < (uint)width && (uint)ny < (uint)height)
            dest[ny * width + nx] = label;
    }

    private static CropBox MapBox(CropViewTransform transform, CropBox box)
    {
        var corners = new[]
        {
            transform.MapCropToOriginal(box.X, box.Y),
            transform.MapCropToOriginal(box.X + box.Width, box.Y),
            transform.MapCropToOriginal(box.X + box.Width, box.Y + box.Height),
            transform.MapCropToOriginal(box.X, box.Y + box.Height)
        };
        double minX = corners.Min(p => p.X);
        double minY = corners.Min(p => p.Y);
        double maxX = corners.Max(p => p.X);
        double maxY = corners.Max(p => p.Y);
        return new CropBox(minX, minY, Math.Max(0, maxX - minX), Math.Max(0, maxY - minY));
    }

    private static void SampleBilinear(RgbImageBuffer source, double x, double y, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (x < -0.5 || y < -0.5 || x > source.Width - 0.5 || y > source.Height - 0.5)
            return;

        double cx = Math.Clamp(x, 0, source.Width - 1);
        double cy = Math.Clamp(y, 0, source.Height - 1);
        int x0 = (int)Math.Floor(cx);
        int y0 = (int)Math.Floor(cy);
        int x1 = Math.Min(x0 + 1, source.Width - 1);
        int y1 = Math.Min(y0 + 1, source.Height - 1);
        double fx = cx - x0;
        double fy = cy - y0;
        source.GetPixel(x0, y0, out byte r00, out byte g00, out byte b00);
        source.GetPixel(x1, y0, out byte r10, out byte g10, out byte b10);
        source.GetPixel(x0, y1, out byte r01, out byte g01, out byte b01);
        source.GetPixel(x1, y1, out byte r11, out byte g11, out byte b11);
        r = Lerp(r00, r10, r01, r11, fx, fy);
        g = Lerp(g00, g10, g01, g11, fx, fy);
        b = Lerp(b00, b10, b01, b11, fx, fy);
    }

    private static byte Lerp(byte v00, byte v10, byte v01, byte v11, double fx, double fy)
    {
        double v0 = v00 + (v10 - v00) * fx;
        double v1 = v01 + (v11 - v01) * fx;
        return (byte)Math.Clamp((int)Math.Round(v0 + (v1 - v0) * fy), 0, 255);
    }

    private static double PolygonArea(IReadOnlyList<CropPoint> points)
    {
        double sum = 0;
        for (int i = 0; i < points.Count; i++)
        {
            var a = points[i];
            var b = points[(i + 1) % points.Count];
            sum += a.X * b.Y - b.X * a.Y;
        }

        return sum / 2.0;
    }

    private static void ValidateOptions(SegmentationCropOptions options)
    {
        if (options.ClassId is null && string.IsNullOrWhiteSpace(options.ClassName))
            throw new StudioException("裁切檢視必須指定類別名稱或類別編號。");
        if (options.Padding < 0)
            throw new StudioException("裁切 padding 不可為負數。");
        if (options.MinComponentArea < 1)
            throw new StudioException("最小連通區面積必須至少為 1。");
    }

    private static string ResolveClassName(int classId, SegmentationCropOptions options)
    {
        if (options.ClassNames.TryGetValue(classId, out var name) && !string.IsNullOrWhiteSpace(name))
            return name;
        if (options.ClassId == classId && !string.IsNullOrWhiteSpace(options.ClassName))
            return options.ClassName!;
        return $"類別{classId}";
    }
}
