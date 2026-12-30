using VzAiStudio.Core.Gallery;

namespace VzAiStudio.Core.Imaging;

/// <summary>把 8 位元灰階 BMP 縮成指定寬度的 Gray8 縮圖，不依賴 WPF。</summary>
public static class GrayBmpThumbnail
{
    public static CachedThumbnail Create(string path, int decodePixelWidth, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var image = GrayBmpCodec.Read(path);
        return Create(image, decodePixelWidth, cancellationToken);
    }

    public static CachedThumbnail Create(GrayBmpImage image, int decodePixelWidth, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int thumbW = Math.Min(decodePixelWidth, image.Width);
        int thumbH = Math.Max(1, (int)Math.Round(image.Height * (thumbW / (double)image.Width)));
        var pixels = new byte[thumbW * thumbH];

        for (int y = 0; y < thumbH; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int srcY0 = y * image.Height / thumbH;
            int srcY1 = Math.Max(srcY0 + 1, (y + 1) * image.Height / thumbH);
            for (int x = 0; x < thumbW; x++)
            {
                int srcX0 = x * image.Width / thumbW;
                int srcX1 = Math.Max(srcX0 + 1, (x + 1) * image.Width / thumbW);
                int sum = 0;
                int count = 0;
                for (int sy = srcY0; sy < srcY1 && sy < image.Height; sy++)
                {
                    int row = sy * image.Width;
                    for (int sx = srcX0; sx < srcX1 && sx < image.Width; sx++)
                    {
                        sum += image.Pixels[row + sx];
                        count++;
                    }
                }

                pixels[y * thumbW + x] = (byte)(count == 0 ? 0 : sum / count);
            }
        }

        return new CachedThumbnail
        {
            OriginalWidth = image.Width,
            OriginalHeight = image.Height,
            ThumbWidth = thumbW,
            ThumbHeight = thumbH,
            PixelFormat = CachedThumbnail.FormatGray8,
            Pixels = pixels,
            PixelFormatName = "Gray8",
            BitsPerPixel = 8,
            DpiX = 96,
            DpiY = 96
        };
    }
}
