namespace VzAiStudio.Core.Imaging;

/// <summary>
/// 8 位元灰階 BMP 讀寫。列寬依 BMP 規格對齊到 4 位元組，並支援由下而上與由上而下兩種排列。
/// 測試用假圖也由這裡產生，不必把影像提交進 git。
/// </summary>
public static class GrayBmpCodec
{
    public static int Stride(int width) => (width + 3) & ~3;

    public static void Write(string path, int width, int height, ReadOnlySpan<byte> grayTopDown)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "BMP 寬高必須大於 0。");
        if (grayTopDown.Length < width * height)
            throw new ArgumentException("灰階像素數量不足。", nameof(grayTopDown));

        int stride = Stride(width);
        int paletteBytes = 256 * 4;
        int pixelBytes = stride * height;
        int offset = 14 + 40 + paletteBytes;
        int fileSize = offset + pixelBytes;

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(stream);

        writer.Write((byte)'B');
        writer.Write((byte)'M');
        writer.Write(fileSize);
        writer.Write(0);
        writer.Write(offset);

        writer.Write(40);
        writer.Write(width);
        writer.Write(height); // 正值代表由下而上
        writer.Write((short)1);
        writer.Write((short)8);
        writer.Write(0);
        writer.Write(pixelBytes);
        writer.Write(2835);
        writer.Write(2835);
        writer.Write(256);
        writer.Write(256);

        for (int i = 0; i < 256; i++)
        {
            writer.Write((byte)i);
            writer.Write((byte)i);
            writer.Write((byte)i);
            writer.Write((byte)0);
        }

        var row = new byte[stride];
        for (int y = height - 1; y >= 0; y--)
        {
            grayTopDown.Slice(y * width, width).CopyTo(row);
            if (stride > width)
                Array.Clear(row, width, stride - width);
            writer.Write(row);
        }
    }

    public static GrayBmpImage Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Read(stream);
    }

    public static GrayBmpImage Read(Stream stream)
    {
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        if (reader.ReadByte() != (byte)'B' || reader.ReadByte() != (byte)'M')
            throw new InvalidDataException("不是 BMP 檔。");

        reader.ReadInt32();
        reader.ReadInt32();
        int offset = reader.ReadInt32();
        int headerSize = reader.ReadInt32();
        if (headerSize < 40)
            throw new InvalidDataException("不支援的 BMP 檔頭。");

        int width = reader.ReadInt32();
        int heightRaw = reader.ReadInt32();
        bool topDown = heightRaw < 0;
        int height = Math.Abs(heightRaw);
        short planes = reader.ReadInt16();
        short bpp = reader.ReadInt16();
        int compression = reader.ReadInt32();
        if (planes != 1 || bpp != 8 || compression != 0)
            throw new InvalidDataException("只支援未壓縮的 8 位元灰階 BMP。");
        if (width <= 0 || height <= 0)
            throw new InvalidDataException("BMP 寬高無效。");

        stream.Position = offset;
        int stride = Stride(width);
        var pixels = new byte[width * height];
        var row = new byte[stride];
        for (int i = 0; i < height; i++)
        {
            int read = stream.Read(row, 0, stride);
            if (read < stride)
                throw new InvalidDataException("BMP 像素資料不完整。");
            int destY = topDown ? i : height - 1 - i;
            Buffer.BlockCopy(row, 0, pixels, destY * width, width);
        }

        return new GrayBmpImage(width, height, pixels);
    }

    /// <summary>產生測試用灰階圖：以索引改變亮度，方便確認縮圖不是空白。</summary>
    public static byte[] CreatePattern(int width, int height, int seed)
    {
        var pixels = new byte[width * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
                pixels[y * width + x] = (byte)((x * 3 + y * 5 + seed * 17) & 0xFF);
        }

        return pixels;
    }
}

public sealed record GrayBmpImage(int Width, int Height, byte[] Pixels);
