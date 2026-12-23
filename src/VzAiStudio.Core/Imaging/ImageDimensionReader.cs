namespace VzAiStudio.Core.Imaging;

/// <summary>
/// 只讀影像檔頭取得寬高，不依賴 WPF。無法辨識時回傳 false，呼叫端維持 0。
/// </summary>
public static class ImageDimensionReader
{
    public static bool TryRead(string path, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return TryRead(stream, out width, out height);
        }
        catch
        {
            return false;
        }
    }

    public static bool TryRead(Stream stream, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (stream is null || !stream.CanRead)
            return false;

        Span<byte> header = stackalloc byte[32];
        int read = stream.Read(header);
        if (read < 10)
            return false;

        if (IsPng(header, read) && TryReadPng(stream, header, read, out width, out height))
            return IsValidSize(width, height);
        if (IsGif(header, read) && TryReadGif(header, read, out width, out height))
            return IsValidSize(width, height);
        if (IsBmp(header, read) && TryReadBmp(header, read, out width, out height))
            return IsValidSize(width, height);
        if (IsJpeg(header, read) && TryReadJpeg(stream, out width, out height))
            return IsValidSize(width, height);

        width = 0;
        height = 0;
        return false;
    }

    private static bool IsValidSize(int width, int height) => width > 0 && height > 0 && width < 1_000_000 && height < 1_000_000;

    private static bool IsPng(ReadOnlySpan<byte> header, int read) =>
        read >= 8 &&
        header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47 &&
        header[4] == 0x0D && header[5] == 0x0A && header[6] == 0x1A && header[7] == 0x0A;

    private static bool TryReadPng(Stream stream, ReadOnlySpan<byte> header, int read, out int width, out int height)
    {
        width = 0;
        height = 0;
        Span<byte> ihdr = stackalloc byte[24];
        header[..Math.Min(read, 24)].CopyTo(ihdr);
        if (read < 24)
        {
            int extra = stream.Read(ihdr[read..24]);
            if (read + extra < 24)
                return false;
        }

        // PNG：8 位元組簽章 + 4 長度 + 4 "IHDR" + 寬 + 高
        if (ihdr[12] != (byte)'I' || ihdr[13] != (byte)'H' || ihdr[14] != (byte)'D' || ihdr[15] != (byte)'R')
            return false;

        width = ReadInt32BigEndian(ihdr[16..20]);
        height = ReadInt32BigEndian(ihdr[20..24]);
        return true;
    }

    private static bool IsGif(ReadOnlySpan<byte> header, int read) =>
        read >= 10 &&
        header[0] == (byte)'G' && header[1] == (byte)'I' && header[2] == (byte)'F' &&
        header[3] == (byte)'8' && (header[4] == (byte)'7' || header[4] == (byte)'9') && header[5] == (byte)'a';

    private static bool TryReadGif(ReadOnlySpan<byte> header, int read, out int width, out int height)
    {
        width = header[6] | (header[7] << 8);
        height = header[8] | (header[9] << 8);
        return read >= 10;
    }

    private static bool IsBmp(ReadOnlySpan<byte> header, int read) =>
        read >= 26 && header[0] == (byte)'B' && header[1] == (byte)'M';

    private static bool TryReadBmp(ReadOnlySpan<byte> header, int read, out int width, out int height)
    {
        width = ReadInt32LittleEndian(header[18..22]);
        height = Math.Abs(ReadInt32LittleEndian(header[22..26]));
        return read >= 26;
    }

    private static bool IsJpeg(ReadOnlySpan<byte> header, int read) =>
        read >= 2 && header[0] == 0xFF && header[1] == 0xD8;

    private static bool TryReadJpeg(Stream stream, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (!stream.CanSeek)
            return false;

        stream.Position = 2;
        Span<byte> marker = stackalloc byte[4];
        while (stream.Position < stream.Length)
        {
            int b = stream.ReadByte();
            if (b < 0)
                return false;
            if (b != 0xFF)
                continue;

            int type;
            do
            {
                type = stream.ReadByte();
            } while (type == 0xFF);

            if (type < 0)
                return false;

            // SOF0 / SOF1 / SOF2：基準、延伸循序、漸進
            if (type is 0xC0 or 0xC1 or 0xC2)
            {
                if (stream.Read(marker) < 4)
                    return false;
                int remaining = stream.ReadByte();
                int precision = remaining;
                if (precision < 0)
                    return false;
                Span<byte> size = stackalloc byte[4];
                if (stream.Read(size) < 4)
                    return false;
                height = (size[0] << 8) | size[1];
                width = (size[2] << 8) | size[3];
                return true;
            }

            if (type is 0xD8 or 0xD9 or (>= 0xD0 and <= 0xD7))
                continue;

            if (stream.Read(marker[..2]) < 2)
                return false;
            int length = (marker[0] << 8) | marker[1];
            if (length < 2)
                return false;
            stream.Position += length - 2;
        }

        return false;
    }

    private static int ReadInt32BigEndian(ReadOnlySpan<byte> bytes) =>
        (bytes[0] << 24) | (bytes[1] << 16) | (bytes[2] << 8) | bytes[3];

    private static int ReadInt32LittleEndian(ReadOnlySpan<byte> bytes) =>
        bytes[0] | (bytes[1] << 8) | (bytes[2] << 16) | (bytes[3] << 24);
}
