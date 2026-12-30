namespace VzAiStudio.Core.Imaging;

/// <summary>
/// 只讀檔頭判斷寬高、是否灰階、是否帶 alpha。不把整張圖解碼進記憶體。
/// 灰階預計以 Gray8（或 16 位元灰階）存放，彩色無 alpha 以 Bgr24，有 alpha 以每像素 4 位元組。
/// </summary>
public static class ImageHeaderReader
{
    public static bool TryRead(string path, out ImageHeaderInfo info)
    {
        info = new ImageHeaderInfo(0, 0, 0, false, "");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return TryRead(stream, out info);
        }
        catch
        {
            return false;
        }
    }

    public static bool TryRead(Stream stream, out ImageHeaderInfo info)
    {
        info = new ImageHeaderInfo(0, 0, 0, false, "");
        if (stream is null || !stream.CanRead)
            return false;

        if (!ImageDimensionReader.TryRead(stream, out int width, out int height))
            return false;

        try
        {
            if (stream.CanSeek)
                stream.Position = 0;
            if (TryReadFormat(stream, out int channels, out bool alpha, out string formatName))
            {
                info = new ImageHeaderInfo(width, height, channels, alpha, formatName);
                return true;
            }
        }
        catch
        {
            // 尺寸已讀到，格式讀失敗時仍回傳尺寸，呼叫端用保守估算。
        }

        info = new ImageHeaderInfo(width, height, 0, false, "");
        return true;
    }

    private static bool TryReadFormat(Stream stream, out int channels, out bool alpha, out string formatName)
    {
        channels = 0;
        alpha = false;
        formatName = "";
        Span<byte> header = stackalloc byte[64];
        int read = stream.Read(header);
        if (read < 2)
            return false;

        if (read >= 8 && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47)
            return TryReadPngFormat(stream, header, read, out channels, out alpha, out formatName);
        if (header[0] == (byte)'B' && header[1] == (byte)'M')
            return TryReadBmpFormat(stream, header, read, out channels, out alpha, out formatName);
        if (header[0] == 0xFF && header[1] == 0xD8)
            return TryReadJpegFormat(stream, out channels, out alpha, out formatName);
        if (read >= 6 && header[0] == (byte)'G' && header[1] == (byte)'I' && header[2] == (byte)'F')
        {
            // GIF 畫面以彩色存放；透明色在解碼後才知道，估算先不加 alpha。
            channels = 3;
            formatName = "Bgr24";
            return true;
        }

        if (read >= 4 && ((header[0] == (byte)'I' && header[1] == (byte)'I') || (header[0] == (byte)'M' && header[1] == (byte)'M')))
            return TryReadTiffFormat(stream, header, read, out channels, out alpha, out formatName);

        return false;
    }

    private static bool TryReadPngFormat(Stream stream, ReadOnlySpan<byte> header, int read, out int channels, out bool alpha, out string formatName)
    {
        channels = 0;
        alpha = false;
        formatName = "";
        Span<byte> ihdr = stackalloc byte[26];
        header[..Math.Min(read, 26)].CopyTo(ihdr);
        if (read < 26)
        {
            if (!stream.CanSeek)
                return false;
            stream.Position = read;
            int extra = stream.Read(ihdr[read..26]);
            if (read + extra < 26)
                return false;
        }

        if (ihdr[12] != (byte)'I' || ihdr[13] != (byte)'H' || ihdr[14] != (byte)'D' || ihdr[15] != (byte)'R')
            return false;

        int bitDepth = ihdr[24];
        int colorType = ihdr[25];
        switch (colorType)
        {
            case 0:
                channels = bitDepth > 8 ? 2 : 1;
                formatName = bitDepth > 8 ? "Gray16" : "Gray8";
                return true;
            case 2:
                channels = 3;
                formatName = "Bgr24";
                return true;
            case 3:
                // 索引色要看調色盤才能判斷灰階。讀不到時以彩色估算，避免低估。
                if (TryPngPaletteIsGray(stream, out bool gray) && gray)
                {
                    channels = 1;
                    formatName = "Gray8";
                }
                else
                {
                    channels = 3;
                    formatName = "Bgr24";
                }
                return true;
            case 4:
                channels = 4;
                alpha = true;
                formatName = "Bgra32";
                return true;
            case 6:
                channels = 4;
                alpha = true;
                formatName = "Bgra32";
                return true;
            default:
                return false;
        }
    }

    private static bool TryPngPaletteIsGray(Stream stream, out bool gray)
    {
        gray = false;
        if (!stream.CanSeek)
            return false;

        stream.Position = 8;
        Span<byte> chunk = stackalloc byte[8];
        while (stream.Position + 8 <= stream.Length)
        {
            if (stream.Read(chunk) < 8)
                return false;
            int length = (chunk[0] << 24) | (chunk[1] << 16) | (chunk[2] << 8) | chunk[3];
            if (length < 0 || length > 1_000_000)
                return false;
            bool isPlte = chunk[4] == (byte)'P' && chunk[5] == (byte)'L' && chunk[6] == (byte)'T' && chunk[7] == (byte)'E';
            if (isPlte)
            {
                if (length < 3 || length % 3 != 0)
                    return false;
                var palette = new byte[length];
                if (stream.Read(palette) < length)
                    return false;
                gray = true;
                for (int i = 0; i < palette.Length; i += 3)
                {
                    if (palette[i] != palette[i + 1] || palette[i + 1] != palette[i + 2])
                    {
                        gray = false;
                        break;
                    }
                }
                return true;
            }

            stream.Position += length + 4;
        }

        return false;
    }

    private static bool TryReadBmpFormat(Stream stream, ReadOnlySpan<byte> header, int read, out int channels, out bool alpha, out string formatName)
    {
        channels = 0;
        alpha = false;
        formatName = "";
        Span<byte> info = stackalloc byte[54];
        header[..Math.Min(read, 54)].CopyTo(info);
        if (read < 30)
        {
            if (!stream.CanSeek)
                return false;
            stream.Position = read;
            int extra = stream.Read(info[read..Math.Min(54, info.Length)]);
            read += extra;
        }

        if (read < 30)
            return false;

        int bits = info[28] | (info[29] << 8);
        if (bits == 32)
        {
            channels = 4;
            alpha = true;
            formatName = "Bgra32";
            return true;
        }

        if (bits == 24)
        {
            channels = 3;
            formatName = "Bgr24";
            return true;
        }

        if (bits == 8)
        {
            if (TryBmpPaletteIsGray(stream, info, out bool gray) && gray)
            {
                channels = 1;
                formatName = "Gray8";
            }
            else
            {
                // 調色盤不是灰階，或讀不到時，以彩色估算。
                channels = 3;
                formatName = "Bgr24";
            }
            return true;
        }

        if (bits is 1 or 4 or 16)
        {
            channels = 3;
            formatName = "Bgr24";
            return true;
        }

        return false;
    }

    private static bool TryBmpPaletteIsGray(Stream stream, ReadOnlySpan<byte> info, out bool gray)
    {
        gray = false;
        if (!stream.CanSeek || info.Length < 54)
            return false;

        int dibSize = info[14] | (info[15] << 8) | (info[16] << 16) | (info[17] << 24);
        int paletteOffset = 14 + Math.Max(40, dibSize);
        if (paletteOffset < 54 || paletteOffset + 256 * 4 > stream.Length)
            return false;

        stream.Position = paletteOffset;
        Span<byte> entry = stackalloc byte[4];
        gray = true;
        for (int i = 0; i < 256; i++)
        {
            if (stream.Read(entry) < 4)
                return false;
            if (entry[0] != entry[1] || entry[1] != entry[2])
            {
                gray = false;
                return true;
            }
        }

        return true;
    }

    private static bool TryReadJpegFormat(Stream stream, out int channels, out bool alpha, out string formatName)
    {
        channels = 0;
        alpha = false;
        formatName = "";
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
            do { type = stream.ReadByte(); } while (type == 0xFF);
            if (type < 0)
                return false;

            if (type is 0xC0 or 0xC1 or 0xC2)
            {
                if (stream.Read(marker) < 4)
                    return false;
                if (stream.ReadByte() < 0)
                    return false;
                Span<byte> size = stackalloc byte[4];
                if (stream.Read(size) < 4)
                    return false;
                int components = stream.ReadByte();
                if (components == 1)
                {
                    channels = 1;
                    formatName = "Gray8";
                    return true;
                }

                if (components >= 3)
                {
                    channels = 3;
                    formatName = "Bgr24";
                    return true;
                }

                return false;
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

    private static bool TryReadTiffFormat(Stream stream, ReadOnlySpan<byte> header, int read, out int channels, out bool alpha, out string formatName)
    {
        channels = 0;
        alpha = false;
        formatName = "";
        if (!stream.CanSeek || read < 8)
            return false;

        bool little = header[0] == (byte)'I';
        int ifd = ReadInt32(header[4..8], little);
        if (ifd < 8 || ifd + 2 > stream.Length)
            return false;

        stream.Position = ifd;
        Span<byte> countBytes = stackalloc byte[2];
        if (stream.Read(countBytes) < 2)
            return false;
        int count = little ? countBytes[0] | (countBytes[1] << 8) : (countBytes[0] << 8) | countBytes[1];
        if (count <= 0 || count > 512)
            return false;

        int samples = 1;
        int bits = 8;
        int photometric = 1;
        Span<byte> entry = stackalloc byte[12];
        for (int i = 0; i < count; i++)
        {
            if (stream.Read(entry) < 12)
                return false;
            int tag = little ? entry[0] | (entry[1] << 8) : (entry[0] << 8) | entry[1];
            int value = little ? entry[8] | (entry[9] << 8) : (entry[8] << 8) | entry[9];
            if (tag == 258) bits = value;
            else if (tag == 262) photometric = value;
            else if (tag == 277) samples = Math.Max(1, value);
        }

        if (samples == 1 || photometric is 0 or 1)
        {
            channels = bits > 8 ? 2 : 1;
            formatName = bits > 8 ? "Gray16" : "Gray8";
            return true;
        }

        if (samples >= 4)
        {
            channels = 4;
            alpha = true;
            formatName = "Bgra32";
            return true;
        }

        channels = 3;
        formatName = "Bgr24";
        return true;
    }

    private static int ReadInt32(ReadOnlySpan<byte> bytes, bool little) =>
        little
            ? bytes[0] | (bytes[1] << 8) | (bytes[2] << 16) | (bytes[3] << 24)
            : (bytes[0] << 24) | (bytes[1] << 16) | (bytes[2] << 8) | bytes[3];
}
