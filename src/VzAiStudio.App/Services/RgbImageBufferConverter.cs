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

        return new RgbImageBuffer(width, height, rgb);
    }

    public static WriteableBitmap BuildOverlay(
        MaskCanvas canvas,
        LabelPalette palette,
        double defectOpacity,
        byte[]? smartPreview)
    {
        var bmp = new WriteableBitmap(canvas.Width, canvas.Height, 96, 96, PixelFormats.Bgra32, null);
        var pixels = new byte[canvas.Width * canvas.Height * 4];
        byte alpha = (byte)Math.Clamp((int)Math.Round(defectOpacity * 255), 20, 220);
        var colorById = palette.Classes.ToDictionary(c => c.Id, c => Parse(c.Color, c.Visible));

        for (int i = 0; i < canvas.PixelCount; i++)
        {
            int p = i * 4;
            ushort id = canvas.Defect[i];
            if (id != 0 && colorById.TryGetValue((byte)id, out var color) && color.Visible)
            {
                pixels[p] = color.B;
                pixels[p + 1] = color.G;
                pixels[p + 2] = color.R;
                pixels[p + 3] = alpha;
            }

            if (canvas.Focus[i] != 0)
            {
                pixels[p] = 0;
                pixels[p + 1] = 196;
                pixels[p + 2] = 241;
                pixels[p + 3] = 110;
            }

            if (canvas.Ignore[i] != 0)
            {
                // 不學習區用斜線感的交錯半透明灰，與缺陷色區隔。
                int x = i % canvas.Width;
                int y = i / canvas.Width;
                bool hatch = ((x + y) & 3) == 0;
                pixels[p] = 120;
                pixels[p + 1] = 120;
                pixels[p + 2] = 130;
                pixels[p + 3] = hatch ? (byte)150 : (byte)70;
            }

            if (smartPreview is not null && i < smartPreview.Length && smartPreview[i] != 0)
            {
                pixels[p] = 255;
                pixels[p + 1] = 180;
                pixels[p + 2] = 40;
                pixels[p + 3] = 140;
            }
        }

        bmp.WritePixels(new Int32Rect(0, 0, canvas.Width, canvas.Height), pixels, canvas.Width * 4, 0);
        bmp.Freeze();
        return bmp;
    }

    private static (byte R, byte G, byte B, bool Visible) Parse(string hex, bool visible)
    {
        hex = LabelPaletteService.NormalizeColor(hex);
        byte r = Convert.ToByte(hex.Substring(1, 2), 16);
        byte g = Convert.ToByte(hex.Substring(3, 2), 16);
        byte b = Convert.ToByte(hex.Substring(5, 2), 16);
        return (r, g, b, visible);
    }
}
