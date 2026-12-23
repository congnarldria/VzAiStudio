using System.IO.Compression;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.VlmDetection;

/// <summary>無第三方套件的 RGB PNG 編碼，供 OpenAI-compatible 端點以 data URL 傳送影像。</summary>
public static class VlmPngEncoder
{
    public static byte[] EncodeRgb(RgbImageBuffer image)
    {
        ArgumentNullException.ThrowIfNull(image);
        int w = image.Width, h = image.Height;
        var raw = new byte[(w * 3 + 1) * h];
        for (int y = 0; y < h; y++)
        {
            int dest = y * (w * 3 + 1);
            raw[dest] = 0;
            Buffer.BlockCopy(image.Rgb, y * w * 3, raw, dest + 1, w * 3);
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(raw, 0, raw.Length);
        var idat = compressed.ToArray();

        using var ms = new MemoryStream();
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        WriteChunk(ms, "IHDR", BuildIhdr(w, h));
        WriteChunk(ms, "IDAT", idat);
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    public static string ToDataUrl(RgbImageBuffer image) =>
        "data:image/png;base64," + Convert.ToBase64String(EncodeRgb(image));

    private static byte[] BuildIhdr(int w, int h)
    {
        var b = new byte[13];
        WriteInt(b, 0, w);
        WriteInt(b, 4, h);
        b[8] = 8;
        b[9] = 2;
        return b;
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
