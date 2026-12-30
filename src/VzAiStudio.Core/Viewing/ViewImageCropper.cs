using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Viewing;

/// <summary>
/// 依視圖轉換器的旋轉矩形（中心、寬高、旋轉角、腐蝕膨脹）從原圖裁切出視圖影像。
/// App 畫布顯示、五模組訓練取樣、推論與 SDK 流程管線皆共用此裁切器，確保座標系完全一致。
/// </summary>
public static class ViewImageCropper
{
    /// <summary>防呆尺寸上限，避免異常視圖幾何配置過大記憶體。</summary>
    public const int MaxOutputSide = 8192;

    /// <summary>
    /// 依視圖裁切 RGB 影像緩衝區。view 為 null 時代表整張圖，直接回傳原緩衝區。
    /// </summary>
    public static RgbImageBuffer Crop(RgbImageBuffer source, ViewItem? view)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (view is null)
            return source;

        // 灰階圖三通道相同，只裁 1ch 再展開，結果與逐通道雙線性一致。
        if (source.IsGrayscale)
        {
            var gray = source.ToGrayscaleBytes();
            var (cropped, gw, gh) = CropRgb(gray, source.Width, source.Height, 1, view);
            var rgbGray = new byte[checked(gw * gh * 3)];
            for (int i = 0; i < cropped.Length; i++)
            {
                byte v = cropped[i];
                int p = i * 3;
                rgbGray[p] = v;
                rgbGray[p + 1] = v;
                rgbGray[p + 2] = v;
            }
            return new RgbImageBuffer(gw, gh, rgbGray, true);
        }

        var (rgb, outW, outH) = CropRgb(source.Rgb, source.Width, source.Height, 3, view);
        return new RgbImageBuffer(outW, outH, rgb, source.IsGrayscale);
    }

    /// <summary>
    /// 依視圖裁切多通道影像（支援 1 或 3 通道）。
    /// 像素座標定義與 ViewGeometry.GetCorners 一致：
    /// 視圖本地座標 (lx, ly) 經 AngleDeg（逆時針為正）旋轉後加上 (Cx, Cy) 對應至原圖像素中心。
    /// 超出原圖範圍的像素補 0（黑色）。
    /// </summary>
    public static (byte[] Rgb, int Width, int Height) CropRgb(
        byte[] source,
        int srcWidth,
        int srcHeight,
        int channels,
        ViewItem? view)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (view is null)
            return (source, srcWidth, srcHeight);
        if (srcWidth <= 0 || srcHeight <= 0 || channels <= 0)
            throw new ArgumentOutOfRangeException(nameof(srcWidth), "來源影像尺寸與通道數必須大於 0。");

        var (effW, effH) = ViewGeometry.EffectiveSize(view);
        int outW = Math.Clamp((int)Math.Round(effW), 1, MaxOutputSide);
        int outH = Math.Clamp((int)Math.Round(effH), 1, MaxOutputSide);
        // 動態裁切視圖直接使用與產線 SDK 相同的取樣。
        if (view.Source == ViewSourceKind.DynamicCrop && channels is 1 or 3)
            return (DynamicCropResolver.Extract(source, srcWidth, srcHeight, channels, view), outW, outH);

        var dst = new byte[outW * outH * channels];

        double rad = ViewGeometry.DegToRad(view.AngleDeg);
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        double halfW = outW * 0.5;
        double halfH = outH * 0.5;

        for (int y = 0; y < outH; y++)
        {
            double ly = (y + 0.5) - halfH;
            double rowBaseX = view.Cx - ly * sin;
            double rowBaseY = view.Cy + ly * cos;
            int dstRow = y * outW * channels;

            for (int x = 0; x < outW; x++)
            {
                double lx = (x + 0.5) - halfW;
                double sx = rowBaseX + lx * cos - 0.5;
                double sy = rowBaseY + lx * sin - 0.5;

                // 嚴格落在原圖範圍外時保持 0（黑色）
                if (sx < -0.5 || sy < -0.5 || sx > srcWidth - 0.5 || sy > srcHeight - 0.5)
                    continue;

                double clampedX = Math.Clamp(sx, 0, srcWidth - 1);
                double clampedY = Math.Clamp(sy, 0, srcHeight - 1);
                int x0 = (int)Math.Floor(clampedX);
                int y0 = (int)Math.Floor(clampedY);
                int x1 = Math.Min(x0 + 1, srcWidth - 1);
                int y1 = Math.Min(y0 + 1, srcHeight - 1);
                double fx = clampedX - x0;
                double fy = clampedY - y0;

                int idx00 = (y0 * srcWidth + x0) * channels;
                int idx10 = (y0 * srcWidth + x1) * channels;
                int idx01 = (y1 * srcWidth + x0) * channels;
                int idx11 = (y1 * srcWidth + x1) * channels;
                int dstIdx = dstRow + x * channels;

                double w00 = (1.0 - fx) * (1.0 - fy);
                double w10 = fx * (1.0 - fy);
                double w01 = (1.0 - fx) * fy;
                double w11 = fx * fy;

                if (channels == 1)
                {
                    double val = source[idx00] * w00
                               + source[idx10] * w10
                               + source[idx01] * w01
                               + source[idx11] * w11;
                    dst[dstIdx] = (byte)Math.Clamp((int)Math.Round(val), 0, 255);
                }
                else
                {
                    for (int c = 0; c < channels; c++)
                    {
                        double val = source[idx00 + c] * w00
                                   + source[idx10 + c] * w10
                                   + source[idx01 + c] * w01
                                   + source[idx11 + c] * w11;
                        dst[dstIdx + c] = (byte)Math.Clamp((int)Math.Round(val), 0, 255);
                    }
                }
            }
        }

        return (dst, outW, outH);
    }

    /// <summary>取得此視圖裁切後的整數寬高。</summary>
    public static (int Width, int Height) GetOutputSize(ViewItem view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var (effW, effH) = ViewGeometry.EffectiveSize(view);
        return (Math.Clamp((int)Math.Round(effW), 1, MaxOutputSide), Math.Clamp((int)Math.Round(effH), 1, MaxOutputSide));
    }

    /// <summary>把視圖座標系的點映回原圖座標系。</summary>
    public static ViewPoint MapPointToOriginal(ViewItem? view, double vx, double vy)
    {
        if (view is null)
            return new ViewPoint(vx, vy);

        var (outW, outH) = GetOutputSize(view);
        double lx = vx - outW * 0.5;
        double ly = vy - outH * 0.5;
        double rad = ViewGeometry.DegToRad(view.AngleDeg);
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        return new ViewPoint(
            view.Cx + lx * cos - ly * sin,
            view.Cy + lx * sin + ly * cos);
    }

    /// <summary>把視圖座標系的軸對齊框映回原圖座標系的外接矩形。</summary>
    public static (double X, double Y, double Width, double Height) MapBoxToOriginal(
        ViewItem? view,
        double x,
        double y,
        double width,
        double height)
    {
        if (view is null)
            return (x, y, width, height);

        var corners = new[]
        {
            MapPointToOriginal(view, x, y),
            MapPointToOriginal(view, x + width, y),
            MapPointToOriginal(view, x + width, y + height),
            MapPointToOriginal(view, x, y + height)
        };
        var box = ViewGeometry.BoundsOf(corners);
        return (box.MinX, box.MinY, Math.Max(0, box.Width), Math.Max(0, box.Height));
    }
}
