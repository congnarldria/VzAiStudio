using System.IO.Compression;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.AutoLabeling;

/// <summary>送往雲端的影像：緊密排列、可選縮圖，灰階以 1 通道 PNG 編碼。</summary>
public sealed class CloudVisionPreparedImage
{
    public required byte[] Png { get; init; }
    public int SentWidth { get; init; }
    public int SentHeight { get; init; }
    public int OriginalWidth { get; init; }
    public int OriginalHeight { get; init; }
    public bool Grayscale { get; init; }
    public string DataUrl => "data:image/png;base64," + Convert.ToBase64String(Png);
}

/// <summary>
/// 雲端預標用的 PNG 編碼與座標映射。
/// 不使用 BMP 的 4-byte stride；寬度 781／782 這類非 4 倍數寬度仍以實際像素寬編碼。
/// </summary>
public static class CloudVisionImageEncoder
{
    public const int DefaultMaxSide = 1280;

    public static CloudVisionPreparedImage Prepare(RgbImageBuffer image, int maxSide = DefaultMaxSide)
    {
        ArgumentNullException.ThrowIfNull(image);
        int origW = image.Width;
        int origH = image.Height;
        int sentW = origW;
        int sentH = origH;
        int limit = maxSide <= 0 ? DefaultMaxSide : maxSide;
        int longest = Math.Max(origW, origH);
        if (longest > limit)
        {
            double scale = (double)limit / longest;
            sentW = Math.Max(1, (int)Math.Round(origW * scale));
            sentH = Math.Max(1, (int)Math.Round(origH * scale));
        }

        byte[] png = image.IsGrayscale
            ? EncodeGray(ResizeGray(image.ToGrayscaleBytes(), origW, origH, sentW, sentH), sentW, sentH)
            : EncodeRgb(ResizeRgb(image.Rgb, origW, origH, sentW, sentH), sentW, sentH);

        return new CloudVisionPreparedImage
        {
            Png = png,
            SentWidth = sentW,
            SentHeight = sentH,
            OriginalWidth = origW,
            OriginalHeight = origH,
            Grayscale = image.IsGrayscale
        };
    }

    /// <summary>
    /// 把模型在「實際送出影像」上的框映射回原圖。
    /// 若四個數都落在 0～1，視為正規化座標。完全落在圖外的框回傳 false。
    /// </summary>
    public static bool TryMapBox(
        double x,
        double y,
        double w,
        double h,
        CloudVisionPreparedImage prepared,
        out int mappedX,
        out int mappedY,
        out int mappedW,
        out int mappedH)
    {
        mappedX = mappedY = mappedW = mappedH = 0;
        ArgumentNullException.ThrowIfNull(prepared);
        if (w <= 0 || h <= 0)
            return false;

        double sx = x, sy = y, sw = w, sh = h;
        bool normalized = x >= 0 && y >= 0 && w > 0 && h > 0
            && x <= 1.0001 && y <= 1.0001 && w <= 1.0001 && h <= 1.0001
            && prepared.SentWidth > 2 && prepared.SentHeight > 2;
        if (normalized)
        {
            sx = x * prepared.SentWidth;
            sy = y * prepared.SentHeight;
            sw = w * prepared.SentWidth;
            sh = h * prepared.SentHeight;
        }

        double scaleX = (double)prepared.OriginalWidth / prepared.SentWidth;
        double scaleY = (double)prepared.OriginalHeight / prepared.SentHeight;
        int x0 = (int)Math.Round(sx * scaleX);
        int y0 = (int)Math.Round(sy * scaleY);
        int x1 = (int)Math.Round((sx + sw) * scaleX);
        int y1 = (int)Math.Round((sy + sh) * scaleY);

        if (x1 <= 0 || y1 <= 0 || x0 >= prepared.OriginalWidth || y0 >= prepared.OriginalHeight)
            return false;

        x0 = Math.Clamp(x0, 0, prepared.OriginalWidth - 1);
        y0 = Math.Clamp(y0, 0, prepared.OriginalHeight - 1);
        x1 = Math.Clamp(x1, x0 + 1, prepared.OriginalWidth);
        y1 = Math.Clamp(y1, y0 + 1, prepared.OriginalHeight);
        mappedX = x0;
        mappedY = y0;
        mappedW = x1 - x0;
        mappedH = y1 - y0;
        return mappedW > 0 && mappedH > 0;
    }

    /// <summary>讀回本編碼器產生的 PNG，供測試核對寬度、通道與像素，避免 stride 錯位。</summary>
    public static bool TryReadPng(byte[] png, out int width, out int height, out int channels, out byte[] pixels)
    {
        width = height = channels = 0;
        pixels = [];
        if (png is null || png.Length < 24)
            return false;
        if (png[0] != 137 || png[1] != 80 || png[2] != 78 || png[3] != 71)
            return false;

        int offset = 8;
        byte[]? idat = null;
        int colorType = -1;
        while (offset + 8 <= png.Length)
        {
            int len = ReadInt(png, offset);
            if (len < 0 || offset + 12 + len > png.Length)
                return false;
            string type = System.Text.Encoding.ASCII.GetString(png, offset + 4, 4);
            if (type == "IHDR" && len >= 13)
            {
                width = ReadInt(png, offset + 8);
                height = ReadInt(png, offset + 12);
                int bitDepth = png[offset + 16];
                colorType = png[offset + 17];
                if (bitDepth != 8 || width <= 0 || height <= 0)
                    return false;
            }
            else if (type == "IDAT")
            {
                var chunk = new byte[len];
                Buffer.BlockCopy(png, offset + 8, chunk, 0, len);
                idat = idat is null ? chunk : Concat(idat, chunk);
            }
            else if (type == "IEND")
            {
                break;
            }

            offset += 12 + len;
        }

        if (idat is null || width <= 0 || height <= 0)
            return false;
        channels = colorType == 0 ? 1 : colorType == 2 ? 3 : 0;
        if (channels == 0)
            return false;

        byte[] raw;
        using (var input = new MemoryStream(idat))
        using (var zlib = new ZLibStream(input, CompressionMode.Decompress))
        using (var output = new MemoryStream())
        {
            zlib.CopyTo(output);
            raw = output.ToArray();
        }

        int rowBytes = width * channels;
        if (raw.Length < (rowBytes + 1) * height)
            return false;
        pixels = new byte[rowBytes * height];
        for (int y = 0; y < height; y++)
        {
            int src = y * (rowBytes + 1);
            if (raw[src] != 0)
                return false;
            Buffer.BlockCopy(raw, src + 1, pixels, y * rowBytes, rowBytes);
        }

        return true;
    }

    private static byte[] ResizeGray(byte[] src, int srcW, int srcH, int dstW, int dstH)
    {
        if (srcW == dstW && srcH == dstH)
            return src;
        var dst = new byte[dstW * dstH];
        for (int y = 0; y < dstH; y++)
        {
            int sy = Math.Min(srcH - 1, y * srcH / dstH);
            for (int x = 0; x < dstW; x++)
            {
                int sx = Math.Min(srcW - 1, x * srcW / dstW);
                dst[y * dstW + x] = src[sy * srcW + sx];
            }
        }

        return dst;
    }

    private static byte[] ResizeRgb(byte[] src, int srcW, int srcH, int dstW, int dstH)
    {
        if (srcW == dstW && srcH == dstH)
            return src;
        var dst = new byte[dstW * dstH * 3];
        for (int y = 0; y < dstH; y++)
        {
            int sy = Math.Min(srcH - 1, y * srcH / dstH);
            for (int x = 0; x < dstW; x++)
            {
                int sx = Math.Min(srcW - 1, x * srcW / dstW);
                int si = (sy * srcW + sx) * 3;
                int di = (y * dstW + x) * 3;
                dst[di] = src[si];
                dst[di + 1] = src[si + 1];
                dst[di + 2] = src[si + 2];
            }
        }

        return dst;
    }

    private static byte[] EncodeGray(byte[] gray, int w, int h) => Encode(gray, w, h, channels: 1, colorType: 0);

    private static byte[] EncodeRgb(byte[] rgb, int w, int h) => Encode(rgb, w, h, channels: 3, colorType: 2);

    private static byte[] Encode(byte[] pixels, int w, int h, int channels, byte colorType)
    {
        int row = w * channels;
        var raw = new byte[(row + 1) * h];
        for (int y = 0; y < h; y++)
        {
            int dest = y * (row + 1);
            raw[dest] = 0;
            Buffer.BlockCopy(pixels, y * row, raw, dest + 1, row);
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(raw, 0, raw.Length);

        using var ms = new MemoryStream();
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var ihdr = new byte[13];
        WriteInt(ihdr, 0, w);
        WriteInt(ihdr, 4, h);
        ihdr[8] = 8;
        ihdr[9] = colorType;
        WriteChunk(ms, "IHDR", ihdr);
        WriteChunk(ms, "IDAT", compressed.ToArray());
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        var len = new byte[4];
        WriteInt(len, 0, data.Length);
        stream.Write(len);
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        stream.Write(typeBytes);
        stream.Write(data);
        uint crc = Crc32(typeBytes, data);
        var crcBytes = new byte[4];
        WriteInt(crcBytes, 0, unchecked((int)crc));
        stream.Write(crcBytes);
    }

    private static void WriteInt(byte[] dest, int offset, int value)
    {
        dest[offset] = (byte)((value >> 24) & 0xFF);
        dest[offset + 1] = (byte)((value >> 16) & 0xFF);
        dest[offset + 2] = (byte)((value >> 8) & 0xFF);
        dest[offset + 3] = (byte)(value & 0xFF);
    }

    private static int ReadInt(byte[] src, int offset) =>
        (src[offset] << 24) | (src[offset + 1] << 16) | (src[offset + 2] << 8) | src[offset + 3];

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var c = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, c, 0, a.Length);
        Buffer.BlockCopy(b, 0, c, a.Length, b.Length);
        return c;
    }

    private static uint Crc32(byte[] type, byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var b in type)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (var b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFF;
    }

    private static readonly uint[] CrcTable = CreateCrcTable();

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }

        return table;
    }
}
