using System.IO.Compression;

namespace VzAiStudio.Core.Imaging;

/// <summary>
/// 無 WPF、無 System.Drawing 的 8-bit 灰階 PNG 編解碼。
/// 供分割 Mask PNG 批量匯出／匯入使用，像素值即類別編號。
/// </summary>
public static class GrayPngCodec
{
    private static readonly byte[] Signature = [137, 80, 78, 71, 13, 10, 26, 10];

    /// <summary>把緊密排列的灰階像素寫成 PNG 檔。</summary>
    public static void Write(string path, int width, int height, byte[] gray)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        File.WriteAllBytes(path, Encode(width, height, gray));
    }

    /// <summary>編碼 8-bit 灰階 PNG 位元組。</summary>
    public static byte[] Encode(int width, int height, byte[] gray)
    {
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException("PNG 寬高必須大於 0。");
        ArgumentNullException.ThrowIfNull(gray);
        if (gray.Length < width * height)
            throw new InvalidOperationException("灰階像素長度不足。");

        using var ms = new MemoryStream();
        ms.Write(Signature);

        var ihdr = new byte[13];
        WriteBigEndianInt32(ihdr, 0, width);
        WriteBigEndianInt32(ihdr, 4, height);
        ihdr[8] = 8;
        ihdr[9] = 0;
        WriteChunk(ms, "IHDR"u8, ihdr);

        var raw = new byte[(width + 1) * height];
        for (int y = 0; y < height; y++)
        {
            int dst = y * (width + 1);
            raw[dst] = 0;
            Buffer.BlockCopy(gray, y * width, raw, dst + 1, width);
        }

        WriteChunk(ms, "IDAT"u8, ZlibCompress(raw));
        WriteChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    /// <summary>解碼 8-bit 灰階或可轉灰階的 PNG。</summary>
    public static (int Width, int Height, byte[] Gray) Decode(byte[] png)
    {
        var decoded = StudioImageCodec.DecodeBytes(png, "mask.png");
        var gray = decoded.Buffer.ToGrayscaleBytes();
        return (decoded.Width, decoded.Height, gray);
    }

    private static byte[] ZlibCompress(byte[] raw)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(0x78);
        ms.WriteByte(0x01);
        using (var deflate = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            deflate.Write(raw, 0, raw.Length);

        uint adler = Adler32(raw);
        ms.WriteByte((byte)(adler >> 24));
        ms.WriteByte((byte)(adler >> 16));
        ms.WriteByte((byte)(adler >> 8));
        ms.WriteByte((byte)adler);
        return ms.ToArray();
    }

    private static uint Adler32(byte[] data)
    {
        uint a = 1, b = 0;
        foreach (byte v in data)
        {
            a = (a + v) % 65521;
            b = (b + a) % 65521;
        }

        return (b << 16) | a;
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        WriteBigEndianInt32(len, 0, data.Length);
        stream.Write(len);
        stream.Write(type);
        stream.Write(data);
        uint crc = Crc32(type, data);
        Span<byte> crcBytes = stackalloc byte[4];
        WriteBigEndianInt32(crcBytes, 0, (int)crc);
        stream.Write(crcBytes);
    }

    private static void WriteBigEndianInt32(Span<byte> dest, int offset, int value)
    {
        dest[offset] = (byte)(value >> 24);
        dest[offset + 1] = (byte)(value >> 16);
        dest[offset + 2] = (byte)(value >> 8);
        dest[offset + 3] = (byte)value;
    }

    private static void WriteBigEndianInt32(byte[] dest, int offset, int value) =>
        WriteBigEndianInt32(dest.AsSpan(), offset, value);

    private static uint Crc32(ReadOnlySpan<byte> type, byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte v in type)
            crc = Crc32Step(crc, v);
        foreach (byte v in data)
            crc = Crc32Step(crc, v);
        return crc ^ 0xFFFFFFFF;
    }

    private static uint Crc32Step(uint crc, byte value)
    {
        crc ^= value;
        for (int i = 0; i < 8; i++)
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        return crc;
    }
}
