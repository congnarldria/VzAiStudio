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
    /// 載入快取用影像。灰階維持 Gray8，彩色維持 Bgr24，只有原圖帶 alpha 才用 4 位元組。
    /// 成功時像素放在唯讀共用區段；任何一步失敗就回退成普通磁碟讀取，並寫入 studio.log。
    /// </summary>
    public CachedFullImage LoadForCache(string filePath)
    {
        try
        {
            return LoadShared(filePath);
        }
        catch (Exception ex)
        {
            try
            {
                VzAiStudio.Core.Services.StudioLogService.Default.Warn(
                    "⚠ 共用記憶體載入失敗，改從磁碟讀取：" + filePath + "。" + ex.Message);
            }
            catch
            {
                // 日誌失敗不可擋住回退載入。
            }

            var fallback = LoadFullImage(filePath);
            return CachedFullImage.FromFallback(filePath, NormalizeForCache(fallback));
        }
    }

    private CachedFullImage LoadShared(string filePath)
    {
        var decoded = LoadFullImage(filePath);
        var normalized = NormalizeForCache(decoded);
        int channels = Math.Max(1, (normalized.Format.BitsPerPixel + 7) / 8);
        int stride = normalized.PixelWidth * channels;
        var pixels = new byte[checked(stride * normalized.PixelHeight)];
        normalized.CopyPixels(pixels, stride, 0);
        var section = SharedPixelSection.Create(
            normalized.PixelWidth,
            normalized.PixelHeight,
            normalized.Format,
            stride,
            pixels,
            normalized.DpiX,
            normalized.DpiY);
        return CachedFullImage.FromSection(filePath, section);
    }

    /// <summary>
    /// 只在格式不是快取允許的存放格式時才轉換。灰階不會被改成彩色，彩色也不會被改成灰階。
    /// </summary>
    internal static BitmapSource NormalizeForCache(BitmapSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var target = ChooseCacheFormat(source);
        if (source.Format == target && source.IsFrozen)
            return source;

        BitmapSource converted = source;
        if (source.Format != target)
        {
            var formatConverted = new FormatConvertedBitmap(source, target, null, 0);
            formatConverted.Freeze();
            converted = formatConverted;
        }

        int channels = Math.Max(1, (converted.Format.BitsPerPixel + 7) / 8);
        int stride = converted.PixelWidth * channels;
        var pixels = new byte[checked(stride * converted.PixelHeight)];
        converted.CopyPixels(pixels, stride, 0);
        var copy = BitmapSource.Create(
            converted.PixelWidth,
            converted.PixelHeight,
            converted.DpiX > 0 ? converted.DpiX : 96,
            converted.DpiY > 0 ? converted.DpiY : 96,
            target,
            target == PixelFormats.Gray8 ? BitmapPalettes.Gray256 : null,
            pixels,
            stride);
        copy.Freeze();
        return copy;
    }

    private static PixelFormat ChooseCacheFormat(BitmapSource source)
    {
        var format = source.Format;
        if (format == PixelFormats.Gray8 || IsGrayscaleSource(source))
            return PixelFormats.Gray8;
        if (format == PixelFormats.Gray16)
            return PixelFormats.Gray16;
        if (HasAlpha(format))
            return PixelFormats.Bgra32;
        return PixelFormats.Bgr24;
    }

    private static bool HasAlpha(PixelFormat format) =>
        format == PixelFormats.Bgra32 ||
        format == PixelFormats.Pbgra32 ||
        format == PixelFormats.Prgba64 ||
        format == PixelFormats.Rgba64 ||
        format.Masks.Count >= 4;

    private static bool IsGrayscaleSource(BitmapSource source)
    {
        var format = source.Format;
        if (format == PixelFormats.Gray8 || format == PixelFormats.Gray2 || format == PixelFormats.Gray4 ||
            format == PixelFormats.BlackWhite)
            return true;

        if ((format == PixelFormats.Indexed8 || format == PixelFormats.Indexed4 ||
             format == PixelFormats.Indexed2 || format == PixelFormats.Indexed1) &&
            source.Palette?.Colors is { Count: > 0 } colors)
        {
            foreach (var color in colors)
            {
                if (color.R != color.G || color.G != color.B)
                    return false;
            }
            return true;
        }

        return false;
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
