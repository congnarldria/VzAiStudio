using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Tooling;

/// <summary>無第三方影像函式庫的 24-bit BMP 讀寫，供預處理／標定快取使用。</summary>
public static class VisionBmpCodec
{
    public static void Write(string path, RgbImageBuffer image)
    {
        int stride = ((image.Width * 3 + 3) / 4) * 4;
        int pixelBytes = stride * image.Height;
        var header = new byte[54];
        header[0] = (byte)'B';
        header[1] = (byte)'M';
        WriteInt(header, 2, 54 + pixelBytes);
        WriteInt(header, 10, 54);
        WriteInt(header, 14, 40);
        WriteInt(header, 18, image.Width);
        WriteInt(header, 22, image.Height);
        header[26] = 1;
        header[28] = 24;
        WriteInt(header, 34, pixelBytes);

        var pixels = new byte[pixelBytes];
        for (int y = 0; y < image.Height; y++)
        {
            int destY = image.Height - 1 - y;
            for (int x = 0; x < image.Width; x++)
            {
                image.GetPixel(x, y, out var r, out var g, out var b);
                int i = destY * stride + x * 3;
                pixels[i] = b;
                pixels[i + 1] = g;
                pixels[i + 2] = r;
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var fs = File.Create(path);
        fs.Write(header);
        fs.Write(pixels);
    }

    public static RgbImageBuffer Read(string path)
    {
        var data = File.ReadAllBytes(path);
        if (data.Length < 54 || data[0] != (byte)'B' || data[1] != (byte)'M')
            throw new StudioException("不是有效的 BMP 快取。");
        int offset = BitConverter.ToInt32(data, 10);
        int width = BitConverter.ToInt32(data, 18);
        int height = Math.Abs(BitConverter.ToInt32(data, 22));
        int bpp = BitConverter.ToInt16(data, 28);
        if (bpp != 24 || width <= 0 || height <= 0)
            throw new StudioException("僅支援 24-bit BMP 快取。");
        int stride = ((width * 3 + 3) / 4) * 4;
        if (offset < 54 || (long)offset + (long)stride * height > data.Length)
            throw new StudioException("BMP 像素資料長度不足或檔頭位移無效（請確認 4-byte 列對齊格式）。");
        var rgb = new byte[checked(width * height * 3)];
        bool bottomUp = BitConverter.ToInt32(data, 22) > 0;
        for (int y = 0; y < height; y++)
        {
            int srcY = bottomUp ? height - 1 - y : y;
            for (int x = 0; x < width; x++)
            {
                int si = offset + srcY * stride + x * 3;
                int di = (y * width + x) * 3;
                rgb[di] = data[si + 2];
                rgb[di + 1] = data[si + 1];
                rgb[di + 2] = data[si];
            }
        }

        return new RgbImageBuffer(width, height, rgb);
    }

    private static void WriteInt(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
        buffer[offset + 2] = (byte)(value >> 16);
        buffer[offset + 3] = (byte)(value >> 24);
    }
}
