using System.Windows.Media;
using System.Windows.Media.Imaging;
using VzAiStudio.Core.Gallery;

namespace VzAiStudio.App.Services;

/// <summary>把 Core 快取縮圖轉成已 Freeze 的 WPF BitmapSource。</summary>
public static class ThumbnailBitmapConverter
{
    public static BitmapSource ToBitmap(CachedThumbnail thumbnail)
    {
        ArgumentNullException.ThrowIfNull(thumbnail);
        var format = thumbnail.PixelFormat == CachedThumbnail.FormatGray8
            ? PixelFormats.Gray8
            : PixelFormats.Bgra32;
        var bmp = BitmapSource.Create(
            thumbnail.ThumbWidth,
            thumbnail.ThumbHeight,
            thumbnail.DpiX <= 0 ? 96 : thumbnail.DpiX,
            thumbnail.DpiY <= 0 ? 96 : thumbnail.DpiY,
            format,
            format == PixelFormats.Gray8 ? BitmapPalettes.Gray256 : null,
            thumbnail.Pixels,
            thumbnail.Stride);
        bmp.Freeze();
        return bmp;
    }

    public static CachedThumbnail FromBitmap(BitmapSource thumb, int originalWidth, int originalHeight, string formatName, int bpp, double dpiX, double dpiY)
    {
        ArgumentNullException.ThrowIfNull(thumb);
        BitmapSource source = thumb;
        byte pixelFormat;
        if (thumb.Format == PixelFormats.Gray8)
        {
            pixelFormat = CachedThumbnail.FormatGray8;
        }
        else
        {
            if (thumb.Format != PixelFormats.Bgra32)
            {
                var converted = new FormatConvertedBitmap(thumb, PixelFormats.Bgra32, null, 0);
                converted.Freeze();
                source = converted;
            }

            pixelFormat = CachedThumbnail.FormatBgra32;
        }

        int bytesPerPixel = pixelFormat == CachedThumbnail.FormatGray8 ? 1 : 4;
        int stride = source.PixelWidth * bytesPerPixel;
        var pixels = new byte[stride * source.PixelHeight];
        source.CopyPixels(pixels, stride, 0);

        return new CachedThumbnail
        {
            OriginalWidth = originalWidth,
            OriginalHeight = originalHeight,
            ThumbWidth = source.PixelWidth,
            ThumbHeight = source.PixelHeight,
            PixelFormat = pixelFormat,
            Pixels = pixels,
            PixelFormatName = formatName,
            BitsPerPixel = bpp,
            DpiX = dpiX,
            DpiY = dpiY
        };
    }
}
