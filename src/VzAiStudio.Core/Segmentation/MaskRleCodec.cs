using System.IO.Compression;
using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 緊湊遮罩編解碼。先做 RLE，若仍偏大再 Deflate；隨機噪點則退回原始陣列，避免膨脹。
/// 不把 4K 遮罩存成 JSON 整數陣列。
/// </summary>
public static class MaskRleCodec
{
    private static readonly byte[] Magic = "VZMSK"u8.ToArray();
    private const byte Version = 1;
    private const byte KindByte = 0;
    private const byte KindUInt16 = 1;
    private const byte EncRaw = 0;
    private const byte EncRle = 1;
    private const byte EncRawDeflate = 2;
    private const byte EncRleDeflate = 3;

    public static byte[] EncodeBytes(int width, int height, byte[] data)
    {
        MaskLimits.EnsureSize(width, height);
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length < width * height)
            throw new StudioException("位元組遮罩長度不足，無法編碼。");
        return Encode(width, height, KindByte, ToUShort(data, width * height), bytesPerPixel: 1);
    }

    public static byte[] EncodeUInt16(int width, int height, ushort[] data)
    {
        MaskLimits.EnsureSize(width, height);
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length < width * height)
            throw new StudioException("16 位元遮罩長度不足，無法編碼。");
        return Encode(width, height, KindUInt16, data, bytesPerPixel: 2);
    }

    public static byte[] DecodeBytes(byte[] payload, out int width, out int height)
    {
        var values = Decode(payload, KindByte, out width, out height);
        var result = new byte[values.Length];
        for (int i = 0; i < values.Length; i++)
            result[i] = (byte)values[i];
        return result;
    }

    public static ushort[] DecodeUInt16(byte[] payload, out int width, out int height) =>
        Decode(payload, KindUInt16, out width, out height);

    private static byte[] Encode(int width, int height, byte kind, ushort[] data, int bytesPerPixel)
    {
        int count = width * height;
        var raw = new byte[count * bytesPerPixel];
        if (bytesPerPixel == 1)
        {
            for (int i = 0; i < count; i++)
                raw[i] = (byte)data[i];
        }
        else
        {
            Buffer.BlockCopy(data, 0, raw, 0, count * 2);
        }

        var rle = EncodeRle(data, count, bytesPerPixel);
        byte encoding;
        byte[] body;
        if (rle.Length < raw.Length)
        {
            var deflated = Deflate(rle);
            if (deflated.Length < rle.Length)
            {
                encoding = EncRleDeflate;
                body = deflated;
            }
            else
            {
                encoding = EncRle;
                body = rle;
            }
        }
        else
        {
            var deflated = Deflate(raw);
            if (deflated.Length < raw.Length)
            {
                encoding = EncRawDeflate;
                body = deflated;
            }
            else
            {
                encoding = EncRaw;
                body = raw;
            }
        }

        var output = new byte[20 + body.Length];
        Buffer.BlockCopy(Magic, 0, output, 0, 5);
        output[5] = Version;
        output[6] = kind;
        output[7] = encoding;
        WriteInt32(output, 8, width);
        WriteInt32(output, 12, height);
        WriteInt32(output, 16, body.Length);
        Buffer.BlockCopy(body, 0, output, 20, body.Length);
        return output;
    }

    private static ushort[] Decode(byte[] payload, byte expectedKind, out int width, out int height)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Length < 20)
            throw new StudioException("遮罩檔過短，已損毀。");
        for (int i = 0; i < 5; i++)
        {
            if (payload[i] != Magic[i])
                throw new StudioException("遮罩檔魔術數字不符。");
        }

        if (payload[5] != Version)
            throw new StudioException($"不支援的遮罩檔版本：{payload[5]}");
        if (payload[6] != expectedKind)
            throw new StudioException("遮罩檔像素種類與預期不符。");

        width = ReadInt32(payload, 8);
        height = ReadInt32(payload, 12);
        MaskLimits.EnsureSize(width, height);
        int bodyLength = ReadInt32(payload, 16);
        if (bodyLength < 0 || 20 + bodyLength > payload.Length)
            throw new StudioException("遮罩檔長度欄位無效。");

        var body = new byte[bodyLength];
        Buffer.BlockCopy(payload, 20, body, 0, bodyLength);
        int count = width * height;
        int bpp = expectedKind == KindByte ? 1 : 2;
        byte encoding = payload[7];
        byte[] raw;
        switch (encoding)
        {
            case EncRaw:
                raw = body;
                break;
            case EncRawDeflate:
                raw = Inflate(body, count * bpp);
                break;
            case EncRle:
                return DecodeRle(body, count, bpp);
            case EncRleDeflate:
                raw = Inflate(body, maxBytes: count * 6 + 16);
                return DecodeRle(raw, count, bpp);
            default:
                throw new StudioException($"未知的遮罩編碼：{encoding}");
        }

        if (raw.Length < count * bpp)
            throw new StudioException("遮罩原始資料長度不足。");
        var values = new ushort[count];
        if (bpp == 1)
        {
            for (int i = 0; i < count; i++)
                values[i] = raw[i];
        }
        else
        {
            Buffer.BlockCopy(raw, 0, values, 0, count * 2);
        }

        return values;
    }

    private static byte[] EncodeRle(ushort[] data, int count, int bytesPerPixel)
    {
        using var ms = new MemoryStream(Math.Min(count * (bytesPerPixel + 2), 1 << 20));
        int i = 0;
        while (i < count)
        {
            ushort value = data[i];
            int run = 1;
            while (i + run < count && data[i + run] == value && run < 0x7FFFFFFF)
                run++;
            WriteVarInt(ms, run);
            if (bytesPerPixel == 1)
                ms.WriteByte((byte)value);
            else
            {
                ms.WriteByte((byte)(value & 0xFF));
                ms.WriteByte((byte)(value >> 8));
            }

            i += run;
        }

        return ms.ToArray();
    }

    private static ushort[] DecodeRle(byte[] body, int count, int bytesPerPixel)
    {
        var values = new ushort[count];
        int offset = 0;
        int written = 0;
        while (written < count)
        {
            int run = ReadVarInt(body, ref offset);
            if (run <= 0)
                throw new StudioException("遮罩 RLE 行程長度無效。");
            if (offset + bytesPerPixel > body.Length)
                throw new StudioException("遮罩 RLE 資料被截斷。");
            ushort value = bytesPerPixel == 1
                ? body[offset]
                : (ushort)(body[offset] | (body[offset + 1] << 8));
            offset += bytesPerPixel;
            if (written + run > count)
                throw new StudioException("遮罩 RLE 行程超出影像尺寸。");
            for (int i = 0; i < run; i++)
                values[written++] = value;
        }

        return values;
    }

    private static void WriteVarInt(Stream stream, int value)
    {
        uint v = (uint)value;
        while (v >= 0x80)
        {
            stream.WriteByte((byte)(v | 0x80));
            v >>= 7;
        }

        stream.WriteByte((byte)v);
    }

    private static int ReadVarInt(byte[] data, ref int offset)
    {
        int result = 0;
        int shift = 0;
        while (true)
        {
            if (offset >= data.Length)
                throw new StudioException("遮罩 RLE 變長整數被截斷。");
            byte b = data[offset++];
            result |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return result;
            shift += 7;
            if (shift > 28)
                throw new StudioException("遮罩 RLE 變長整數過長。");
        }
    }

    private static byte[] Deflate(byte[] data)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true))
            deflate.Write(data, 0, data.Length);
        return output.ToArray();
    }

    private static byte[] Inflate(byte[] data, int maxBytes)
    {
        using var input = new MemoryStream(data);
        using var inflate = new DeflateStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        int total = 0;
        while ((read = inflate.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > Math.Max(maxBytes, 1024) * 2)
                throw new StudioException("遮罩解壓結果超過安全上限。");
            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    private static ushort[] ToUShort(byte[] data, int count)
    {
        var values = new ushort[count];
        for (int i = 0; i < count; i++)
            values[i] = data[i];
        return values;
    }

    private static void WriteInt32(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
        buffer[offset + 2] = (byte)(value >> 16);
        buffer[offset + 3] = (byte)(value >> 24);
    }

    private static int ReadInt32(byte[] buffer, int offset) =>
        buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16) | (buffer[offset + 3] << 24);
}
