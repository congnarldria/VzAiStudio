using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.App.Services;

/// <summary>
/// 把 WPF BitmapSource 轉成 Core 的 RgbImageBuffer，供魔術棒與智能標注在無畫面依賴下運算。
/// </summary>
public static class RgbImageBufferConverter
{
    public static RgbImageBuffer FromBitmap(BitmapSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        // 未凍結且屬於其他執行緒的點陣圖，必須回到擁有者執行緒再讀像素。
        if (!source.IsFrozen && source.Dispatcher is not null && !source.Dispatcher.CheckAccess())
        {
            RgbImageBuffer? marshaled = null;
            source.Dispatcher.Invoke(() => marshaled = FromBitmap(source));
            return marshaled!;
        }

        bool isGrayscale = IsGrayscaleSource(source);
        BitmapSource bitmap = source;
        if (bitmap.Format != PixelFormats.Bgra32 && bitmap.Format != PixelFormats.Pbgra32 && bitmap.Format != PixelFormats.Bgr32)
        {
            var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
            converted.Freeze();
            bitmap = converted;
        }

        int width = bitmap.PixelWidth;
        int height = bitmap.PixelHeight;
        int stride = width * 4;
        var bgra = new byte[stride * height];
        bitmap.CopyPixels(bgra, stride, 0);
        var rgb = new byte[width * height * 3];
        for (int i = 0, p = 0; i < width * height; i++, p += 4)
        {
            rgb[i * 3] = bgra[p + 2];
            rgb[i * 3 + 1] = bgra[p + 1];
            rgb[i * 3 + 2] = bgra[p];
        }

        return new RgbImageBuffer(width, height, rgb, isGrayscale);
    }

    private static bool IsGrayscaleSource(BitmapSource source)
    {
        var fmt = source.Format;
        if (fmt == PixelFormats.Gray8 || fmt == PixelFormats.Gray16 ||
            fmt == PixelFormats.Gray2 || fmt == PixelFormats.Gray4 ||
            fmt == PixelFormats.Gray32Float || fmt == PixelFormats.BlackWhite)
            return true;

        if ((fmt == PixelFormats.Indexed8 || fmt == PixelFormats.Indexed4 || fmt == PixelFormats.Indexed2 || fmt == PixelFormats.Indexed1)
            && source.Palette?.Colors is { Count: > 0 } colors)
        {
            foreach (var c in colors)
            {
                if (c.R != c.G || c.G != c.B)
                    return false;
            }
            return true;
        }

        return false;
    }

    /// <summary>把 Core 的 RgbImageBuffer 轉成凍結的 WPF BitmapSource，供畫布顯示裁切後的視圖影像。</summary>
    public static BitmapSource ToBitmap(RgbImageBuffer buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        int width = Math.Max(1, buffer.Width);
        int height = Math.Max(1, buffer.Height);
        var bmp = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        var bgra = new byte[width * height * 4];
        for (int i = 0, p = 0; i < width * height; i++, p += 4)
        {
            int src = i * 3;
            bgra[p] = buffer.Rgb[src + 2];
            bgra[p + 1] = buffer.Rgb[src + 1];
            bgra[p + 2] = buffer.Rgb[src];
            bgra[p + 3] = 255;
        }

        bmp.WritePixels(new Int32Rect(0, 0, width, height), bgra, width * 4, 0);
        bmp.Freeze();
        return bmp;
    }

    public static WriteableBitmap BuildOverlay(
        MaskCanvas canvas,
        LabelPalette palette,
        double defectOpacity,
        byte[]? smartPreview,
        OverlayVisibilityOptions? visibility = null,
        byte[]? predictionMask = null,
        byte? previewClassId = null)
    {
        var bmp = new WriteableBitmap(canvas.Width, canvas.Height, 96, 96, PixelFormats.Bgra32, null);
        // 透明度、類別顏色、圖層開關、推論預測遮罩與 0% 純外框輪廓統一由 Core 的 AnnotationOverlayComposer 計算。
        var pixels = AnnotationOverlayComposer.ComposeBgra(canvas, palette, defectOpacity, smartPreview, visibility, predictionMask, previewClassId);
        bmp.WritePixels(new Int32Rect(0, 0, canvas.Width, canvas.Height), pixels, canvas.Width * 4, 0);
        bmp.Freeze();
        return bmp;
    }
}
