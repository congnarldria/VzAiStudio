using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.App.Services;

/// <summary>
/// 主畫布與綜合判定之間的影像轉換、結果疊圖。
/// </summary>
public static class JudgmentBitmapHelper
{
    public static JudgmentImage ToJudgmentImage(BitmapSource source)
    {
        var rgb = RgbImageBufferConverter.FromBitmap(source);
        return JudgmentImage.FromRgb(rgb);
    }

    public static RgbImageBuffer ToRgb(BitmapSource source) => RgbImageBufferConverter.FromBitmap(source);

    /// <summary>
    /// 把相連模組結果畫回原圖。overlayIndex=0 表示全部疊圖，其餘為單一模組。
    /// </summary>
    public static BitmapSource ComposeOverlay(BitmapSource source, JudgmentSample sample, int overlayIndex,
        IReadOnlyList<JudgmentInstance>? instances = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(sample);

        var converted = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        int width = converted.PixelWidth;
        int height = converted.PixelHeight;
        int stride = width * 4;
        var pixels = new byte[stride * height];
        converted.CopyPixels(pixels, stride, 0);

        var nodes = sample.Nodes.Values
            .GroupBy(n => n.NodeId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Where(n => n.Regions.Count > 0 || n.Locations.Count > 0 || n.OcrChars.Count > 0)
            .ToList();

        IEnumerable<JudgmentNodeResult> visible = overlayIndex <= 0
            ? nodes
            : nodes.Skip(Math.Clamp(overlayIndex - 1, 0, Math.Max(0, nodes.Count - 1))).Take(1);

        int colorIndex = 0;
        foreach (var node in visible)
        {
            var color = Palette(colorIndex++);
            foreach (var region in node.Regions)
                DrawRect(pixels, width, height, stride, region.X, region.Y, region.Width, region.Height, color);
            foreach (var loc in node.Locations)
                DrawRect(pixels, width, height, stride, loc.X - Math.Max(2, loc.Width) * 0.5, loc.Y - Math.Max(2, loc.Height) * 0.5,
                    Math.Max(4, loc.Width), Math.Max(4, loc.Height), color);
            foreach (var ch in node.OcrChars)
                DrawRect(pixels, width, height, stride, ch.X, ch.Y, ch.Width, ch.Height, color);
        }

        // 個體框：合格為藍、不合格為紅，線條比缺陷框粗。
        if (instances is not null)
        {
            int thick = Math.Clamp(Math.Max(width, height) / 400, 2, 6);
            foreach (var inst in instances)
            {
                var color = inst.IsOk ? Color.FromRgb(64, 160, 255) : Color.FromRgb(255, 50, 50);
                for (int k = 1; k <= thick; k++)
                    DrawRect(pixels, width, height, stride, inst.X - k, inst.Y - k, inst.Width + 2 * k - 1, inst.Height + 2 * k - 1, color);
            }
        }

        var bmp = new WriteableBitmap(width, height, source.DpiX, source.DpiY, PixelFormats.Bgra32, null);
        bmp.WritePixels(new Int32Rect(0, 0, width, height), pixels, stride, 0);
        bmp.Freeze();
        return bmp;
    }

    public static IReadOnlyList<JudgmentNodeResult> OverlayNodes(JudgmentSample sample) =>
        sample.Nodes.Values
            .GroupBy(n => n.NodeId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Where(n => n.Regions.Count > 0 || n.Locations.Count > 0 || n.OcrChars.Count > 0)
            .ToList();

    private static void DrawRect(byte[] pixels, int width, int height, int stride, double x, double y, double w, double h, Color color)
    {
        int x0 = Math.Clamp((int)Math.Floor(x), 0, width - 1);
        int y0 = Math.Clamp((int)Math.Floor(y), 0, height - 1);
        int x1 = Math.Clamp((int)Math.Ceiling(x + Math.Max(1, w)), 0, width - 1);
        int y1 = Math.Clamp((int)Math.Ceiling(y + Math.Max(1, h)), 0, height - 1);
        for (int xx = x0; xx <= x1; xx++)
        {
            Plot(pixels, stride, xx, y0, color);
            Plot(pixels, stride, xx, y1, color);
        }

        for (int yy = y0; yy <= y1; yy++)
        {
            Plot(pixels, stride, x0, yy, color);
            Plot(pixels, stride, x1, yy, color);
        }
    }

    private static void Plot(byte[] pixels, int stride, int x, int y, Color color)
    {
        int i = y * stride + x * 4;
        pixels[i] = color.B;
        pixels[i + 1] = color.G;
        pixels[i + 2] = color.R;
        pixels[i + 3] = 255;
    }

    private static Color Palette(int index)
    {
        Color[] colors =
        [
            Color.FromRgb(231, 76, 60),
            Color.FromRgb(46, 204, 113),
            Color.FromRgb(52, 152, 219),
            Color.FromRgb(241, 196, 15),
            Color.FromRgb(155, 89, 182),
            Color.FromRgb(26, 188, 156)
        ];
        return colors[index % colors.Length];
    }
}
