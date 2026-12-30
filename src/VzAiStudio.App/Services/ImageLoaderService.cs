using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VzAiStudio.Core.Imaging;

namespace VzAiStudio.App.Services;

/// <summary>
/// 影像載入與像素數值讀取服務（不鎖定來源檔案）。副檔名判斷改由 Core 共用。
/// </summary>
public sealed class ImageLoaderService
{
    public static readonly string[] SupportedExtensions = SupportedImageFormats.Extensions;

    public const string OpenFileDialogFilter = SupportedImageFormats.OpenFileDialogFilter;

    public static bool IsSupportedFile(string path) => SupportedImageFormats.IsSupportedFile(path);

    /// <summary>
    /// 同步載入完整解析度影像並 Freeze，確保不鎖定原始檔案且可跨執行緒使用。
    /// </summary>
    public BitmapSource LoadFullImage(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("找不到指定的影像檔案。", filePath);

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var decoder = BitmapDecoder.Create(
            stream,
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);

        if (decoder.Frames.Count == 0)
            throw new InvalidDataException("影像檔案不包含任何有效影格。");

        var frame = decoder.Frames[0];
        // 解碼器屬於建立它的執行緒。背景載入後若只 Freeze 影格，UI 執行緒再做格式轉換仍會碰到原解碼器。
        // 因此在解碼執行緒上依原格式複製像素並凍結，之後任何執行緒都能讀取，灰階圖也不會被改成彩色。
        int width = frame.PixelWidth;
        int height = frame.PixelHeight;
        var format = frame.Format;
        int stride = (width * format.BitsPerPixel + 7) / 8;
        var pixels = new byte[checked(stride * height)];
        frame.CopyPixels(pixels, stride, 0);
        var copy = BitmapSource.Create(
            width,
            height,
            frame.DpiX > 0 ? frame.DpiX : 96,
            frame.DpiY > 0 ? frame.DpiY : 96,
            format,
            frame.Palette,
            pixels,
            stride);
        copy.Freeze();
        return copy;
    }

    /// <summary>
    /// 讀取指定像素座標的灰階或色彩數值字串。
    /// </summary>
    public static string ReadPixelValueText(BitmapSource bitmap, int x, int y, byte[] scratchBuffer)
    {
        if (x < 0 || y < 0 || x >= bitmap.PixelWidth || y >= bitmap.PixelHeight)
            return "--";

        var fmt = bitmap.Format;
        int bytesPerPixel = (fmt.BitsPerPixel + 7) / 8;
        if (bytesPerPixel <= 0 || bytesPerPixel > scratchBuffer.Length)
            return fmt.ToString();

        try
        {
            bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), scratchBuffer, bytesPerPixel, 0);

            if (fmt == PixelFormats.Gray8)
                return $"Gray:{scratchBuffer[0]}";

            if (fmt == PixelFormats.Gray16)
            {
                ushort g16 = (ushort)(scratchBuffer[0] | (scratchBuffer[1] << 8));
                return $"Gray16:{g16}";
            }

            if (fmt == PixelFormats.Bgr24 || fmt == PixelFormats.Bgr32)
                return $"R:{scratchBuffer[2]} G:{scratchBuffer[1]} B:{scratchBuffer[0]}";

            if (fmt == PixelFormats.Bgra32 || fmt == PixelFormats.Pbgra32)
                return $"R:{scratchBuffer[2]} G:{scratchBuffer[1]} B:{scratchBuffer[0]} A:{scratchBuffer[3]}";

            if (fmt == PixelFormats.Rgb24)
                return $"R:{scratchBuffer[0]} G:{scratchBuffer[1]} B:{scratchBuffer[2]}";

            if (fmt == PixelFormats.Indexed8 && bitmap.Palette is { Colors.Count: > 0 })
            {
                int idx = scratchBuffer[0];
                if (idx < bitmap.Palette.Colors.Count)
                {
                    var c = bitmap.Palette.Colors[idx];
                    return $"Idx:{idx} (R:{c.R} G:{c.G} B:{c.B})";
                }
            }

            return $"{fmt} [{scratchBuffer[0]}]";
        }
        catch
        {
            return "--";
        }
    }
}
