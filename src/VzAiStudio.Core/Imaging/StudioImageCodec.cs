using System.IO.Compression;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Tooling;

namespace VzAiStudio.Core.Imaging;

/// <summary>無 WPF、無 System.Drawing 的 BMP／PNG／JPEG 解碼，供二次開發從檔案或編碼位元組讀圖。</summary>
public static class StudioImageCodec
{
    public static DecodedImage DecodeFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("影像路徑不可空白。");
        if (!File.Exists(path))
            throw new InvalidOperationException($"找不到影像檔：{path}");

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"無法讀取影像檔（請確認繁體中文路徑與權限）：{path}。{ex.Message}");
        }

        return DecodeBytes(bytes, Path.GetFileName(path));
    }

    public static DecodedImage DecodeBytes(byte[] bytes, string? hintName)
    {
        if (bytes is null || bytes.Length == 0)
            throw new InvalidOperationException("已編碼影像位元組不可空白。");

        try
        {
            if (IsBmp(bytes))
                return DecodeBmp(bytes);
            if (IsPng(bytes))
                return DecodePng(bytes);
            if (IsJpeg(bytes))
                return DecodeJpeg(bytes);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"解碼影像失敗{(string.IsNullOrWhiteSpace(hintName) ? "" : "（" + hintName + "）")}：{ex.Message}");
        }

        throw new InvalidOperationException(
            "無法辨識影像格式。請提供 BMP、PNG 或 JPEG，或改用 FromRawPixels 傳入相機原始緩衝區。" +
            (string.IsNullOrWhiteSpace(hintName) ? "" : " 檔名提示：" + hintName));
    }

    public static DecodedImage FromRaw(byte[] data, int width, int height, int channels, int stride)
    {
        if (data is null)
            throw new InvalidOperationException("原始像素緩衝區不可為 null。");
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException($"影像寬高必須大於 0，目前為 {width}×{height}。");
        if (width > MaskLimits.MaxDimension || height > MaskLimits.MaxDimension)
            throw new InvalidOperationException($"影像尺寸超過上限 {MaskLimits.MaxDimension}。");
        if (channels is not (1 or 3))
            throw new InvalidOperationException($"通道數只支援 1（灰階）或 3（RGB／BGR），目前為 {channels}。");

        int minStride = checked(width * channels);
        if (stride <= 0)
            stride = minStride;
        if (stride < minStride)
            throw new InvalidOperationException($"stride 不可小於 {minStride}（寬 × 通道數），目前為 {stride}。");

        long needed = (long)stride * (height - 1) + minStride;
        if (data.Length < needed)
            throw new InvalidOperationException($"原始像素緩衝區長度不足：需要至少 {needed} 位元組，實際為 {data.Length}。");

        var rgb = new byte[checked(width * height * 3)];
        for (int y = 0; y < height; y++)
        {
            int srcRow = y * stride;
            for (int x = 0; x < width; x++)
            {
                int di = (y * width + x) * 3;
                if (channels == 1)
                {
                    byte g = data[srcRow + x];
                    rgb[di] = g;
                    rgb[di + 1] = g;
                    rgb[di + 2] = g;
                }
                else
                {
                    int si = srcRow + x * 3;
                    rgb[di] = data[si];
                    rgb[di + 1] = data[si + 1];
                    rgb[di + 2] = data[si + 2];
                }
            }
        }

        return new DecodedImage(width, height, channels, rgb, channels == 1);
    }

    private static bool IsBmp(byte[] data) => data.Length >= 2 && data[0] == (byte)'B' && data[1] == (byte)'M';
    private static bool IsPng(byte[] data) =>
        data.Length >= 8 && data[0] == 137 && data[1] == 80 && data[2] == 78 && data[3] == 71;
    private static bool IsJpeg(byte[] data) => data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;

    private static DecodedImage DecodeBmp(byte[] data)
    {
        if (data.Length < 54)
            throw new InvalidOperationException("BMP 檔頭不完整。");
        int offset = BitConverter.ToInt32(data, 10);
        int width = BitConverter.ToInt32(data, 18);
        int rawHeight = BitConverter.ToInt32(data, 22);
        int height = Math.Abs(rawHeight);
        int bpp = BitConverter.ToInt16(data, 28);
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException("BMP 寬高無效。");
        if (bpp is not (8 or 24 or 32))
            throw new InvalidOperationException($"目前僅支援 8／24／32 位元 BMP，此檔為 {bpp} 位元。");

        int bytesPerPixel = bpp / 8;
        int stride = ((width * bytesPerPixel + 3) / 4) * 4;
        if (offset < 54 || offset + stride * height > data.Length)
            throw new InvalidOperationException("BMP 像素資料長度不足或位移無效。");

        bool bottomUp = rawHeight > 0;
        var palette = bpp == 8 ? ReadPalette(data, offset) : null;
        bool gray = bpp == 8 && (palette is null || IsGrayPalette(palette));
        var rgb = new byte[width * height * 3];
        for (int y = 0; y < height; y++)
        {
            int srcY = bottomUp ? height - 1 - y : y;
            for (int x = 0; x < width; x++)
            {
                int si = offset + srcY * stride + x * bytesPerPixel;
                int di = (y * width + x) * 3;
                if (palette is not null)
                {
                    int entry = data[si] * 3;
                    rgb[di] = palette[entry];
                    rgb[di + 1] = palette[entry + 1];
                    rgb[di + 2] = palette[entry + 2];
                }
                else if (bpp == 8)
                {
                    byte g = data[si];
                    rgb[di] = g;
                    rgb[di + 1] = g;
                    rgb[di + 2] = g;
                }
                else
                {
                    rgb[di] = data[si + 2];
                    rgb[di + 1] = data[si + 1];
                    rgb[di + 2] = data[si];
                }
            }
        }

        return new DecodedImage(width, height, gray ? 1 : 3, rgb, gray);
    }

    /// <summary>
    /// 讀 8 位元 BMP 的調色盤（256 組 RGB）。工作站畫面與訓練由 WPF 解碼，會套用調色盤，這裡必須一致。
    /// 像素值就是灰階值（恆等調色盤）、檔案沒有調色盤或調色盤全為 0 時回傳 null，直接使用像素值。
    /// </summary>
    private static byte[]? ReadPalette(byte[] data, int pixelOffset)
    {
        int start = 14 + BitConverter.ToInt32(data, 14);
        int used = BitConverter.ToInt32(data, 46);
        int count = Math.Min(used is > 0 and <= 256 ? used : 256, (pixelOffset - start) / 4);
        if (start < 54 || count <= 0)
            return null;

        var rgb = new byte[256 * 3];
        bool identity = true, empty = true;
        for (int i = 0; i < count; i++)
        {
            int p = start + i * 4;
            byte b = data[p], g = data[p + 1], r = data[p + 2];
            rgb[i * 3] = r;
            rgb[i * 3 + 1] = g;
            rgb[i * 3 + 2] = b;
            identity &= r == i && g == i && b == i;
            empty &= (r | g | b) == 0;
        }
        return identity || empty ? null : rgb;
    }

    private static bool IsGrayPalette(byte[] rgb)
    {
        for (int p = 0; p < rgb.Length; p += 3)
            if (rgb[p] != rgb[p + 1] || rgb[p + 1] != rgb[p + 2])
                return false;
        return true;
    }

    private static DecodedImage DecodePng(byte[] data)
    {
        int pos = 8;
        int width = 0, height = 0, bitDepth = 0, colorType = 0;
        var idat = new MemoryStream();
        while (pos + 8 <= data.Length)
        {
            int len = ReadInt32Be(data, pos);
            if (len < 0 || pos + 12 + len > data.Length)
                throw new InvalidOperationException("PNG 區塊長度無效。");
            string type = System.Text.Encoding.ASCII.GetString(data, pos + 4, 4);
            int payload = pos + 8;
            if (type == "IHDR")
            {
                width = ReadInt32Be(data, payload);
                height = ReadInt32Be(data, payload + 4);
                bitDepth = data[payload + 8];
                colorType = data[payload + 9];
                if (data[payload + 10] != 0 || data[payload + 11] != 0 || data[payload + 12] != 0)
                    throw new InvalidOperationException("目前僅支援非交錯、標準壓縮的 PNG。");
            }
            else if (type == "IDAT")
            {
                idat.Write(data, payload, len);
            }
            else if (type == "IEND")
            {
                break;
            }

            pos += 12 + len;
        }

        if (width <= 0 || height <= 0)
            throw new InvalidOperationException("PNG 缺少有效的 IHDR。");
        if (bitDepth != 8)
            throw new InvalidOperationException($"目前僅支援 8 位元 PNG，此檔為 {bitDepth} 位元。");
        if (colorType is not (0 or 2 or 4 or 6))
            throw new InvalidOperationException($"目前不支援此 PNG 色彩類型：{colorType}。");

        int channels = colorType switch { 0 => 1, 2 => 3, 4 => 2, _ => 4 };
        byte[] inflated = InflateZlib(idat.ToArray());
        int stride = width * channels;
        int expected = (stride + 1) * height;
        if (inflated.Length < expected)
            throw new InvalidOperationException("PNG 解壓後資料長度不足。");

        var recon = new byte[stride * height];
        int src = 0;
        for (int y = 0; y < height; y++)
        {
            byte filter = inflated[src++];
            int dest = y * stride;
            int prev = (y - 1) * stride;
            for (int x = 0; x < stride; x++)
            {
                int raw = inflated[src++];
                int a = x >= channels ? recon[dest + x - channels] : 0;
                int b = y > 0 ? recon[prev + x] : 0;
                int c = y > 0 && x >= channels ? recon[prev + x - channels] : 0;
                recon[dest + x] = filter switch
                {
                    0 => (byte)raw,
                    1 => (byte)(raw + a),
                    2 => (byte)(raw + b),
                    3 => (byte)(raw + ((a + b) / 2)),
                    4 => (byte)(raw + Paeth(a, b, c)),
                    _ => throw new InvalidOperationException("PNG 使用了未知的列過濾器。")
                };
            }
        }

        var rgb = new byte[width * height * 3];
        bool gray = colorType is 0 or 4;
        for (int i = 0, p = 0; i < width * height; i++)
        {
            int di = i * 3;
            if (colorType == 0)
            {
                byte g = recon[p++];
                rgb[di] = g; rgb[di + 1] = g; rgb[di + 2] = g;
            }
            else if (colorType == 2)
            {
                rgb[di] = recon[p++]; rgb[di + 1] = recon[p++]; rgb[di + 2] = recon[p++];
            }
            else if (colorType == 4)
            {
                byte g = recon[p++]; p++;
                rgb[di] = g; rgb[di + 1] = g; rgb[di + 2] = g;
            }
            else
            {
                rgb[di] = recon[p++]; rgb[di + 1] = recon[p++]; rgb[di + 2] = recon[p++]; p++;
            }
        }

        return new DecodedImage(width, height, gray ? 1 : 3, rgb, gray);
    }

    private static DecodedImage DecodeJpeg(byte[] data)
    {
        // 基準線 JPEG（SOF0）解碼：供產線常見相機輸出使用。
        var reader = new JpegReader(data);
        return reader.Decode();
    }

    private static byte[] InflateZlib(byte[] zlib)
    {
        if (zlib.Length < 6)
            throw new InvalidOperationException("PNG 壓縮資料過短。");
        using var input = new MemoryStream(zlib, 2, zlib.Length - 6);
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        deflate.CopyTo(output);
        return output.ToArray();
    }

    private static int ReadInt32Be(byte[] data, int offset) =>
        (data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3];

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }
}

public sealed class DecodedImage
{
    public DecodedImage(int width, int height, int channels, byte[] rgb, bool isGrayscale)
    {
        Width = width;
        Height = height;
        Channels = channels;
        Rgb = rgb;
        IsGrayscale = isGrayscale;
        Buffer = new RgbImageBuffer(width, height, rgb, isGrayscale);
    }

    public int Width { get; }
    public int Height { get; }
    public int Channels { get; }
    public byte[] Rgb { get; }
    public bool IsGrayscale { get; }
    public RgbImageBuffer Buffer { get; }

    public byte[] Gray()
    {
        var gray = new byte[Width * Height];
        for (int i = 0; i < gray.Length; i++)
            gray[i] = Buffer.Gray(i % Width, i / Width);
        return gray;
    }
}
