using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 純 C# 的 RGB／灰階像素緩衝。魔術棒與智能標注只依賴此型別，因此可在 Linux 無 WPF 環境完整測試。
/// App 層負責把 BitmapSource 轉成此緩衝。
/// </summary>
public sealed class RgbImageBuffer
{
    public RgbImageBuffer(int width, int height, byte[] rgb, bool isGrayscale = false)
    {
        if (width <= 0 || height <= 0)
            throw new StudioException("影像寬高必須大於 0。");
        if (width > MaskLimits.MaxDimension || height > MaskLimits.MaxDimension)
            throw new StudioException($"影像尺寸超過上限 {MaskLimits.MaxDimension}。");
        ArgumentNullException.ThrowIfNull(rgb);
        if (rgb.Length < checked(width * height * 3))
            throw new StudioException("RGB 緩衝長度不足。");

        Width = width;
        Height = height;
        Rgb = rgb;
        IsGrayscale = isGrayscale;
    }

    public int Width { get; }
    public int Height { get; }
    public byte[] Rgb { get; }
    public bool IsGrayscale { get; }
    private byte[]? _grayCache;

    /// <summary>送入模型訓練與推論的原生通道數：灰階圖為 1，彩色圖為 3。</summary>
    public int ModelChannels => IsGrayscale ? 1 : 3;

    /// <summary>送入模型訓練與推論的原生像素緩衝：灰階圖回傳單通道（W×H），彩色圖回傳 RGB（W×H×3）。</summary>
    public byte[] ModelBytes => IsGrayscale ? ToGrayscaleBytes() : Rgb;

    /// <summary>
    /// 取得單通道灰階位元組陣列（長度 Width × Height）。
    /// 當 IsGrayscale 為 true 時直接取 R 通道（避免多餘加權運算，與原始單通道一致）；
    /// 彩色圖則以標準亮度權重（77R + 150G + 29B >> 8）轉為 1ch。
    /// </summary>
    public byte[] ToGrayscaleBytes()
    {
        if (_grayCache is not null)
            return _grayCache;

        int count = checked(Width * Height);
        var gray = new byte[count];
        if (IsGrayscale)
        {
            for (int i = 0; i < count; i++)
                gray[i] = Rgb[i * 3];
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                int p = i * 3;
                gray[i] = (byte)((Rgb[p] * 77 + Rgb[p + 1] * 150 + Rgb[p + 2] * 29) >> 8);
            }
        }

        return _grayCache = gray;
    }

    /// <summary>
    /// 依目標模型期望通道數（null 表示沿用原圖原生通道）回傳對應的像素緩衝與通道數，
    /// 避免在 1ch 灰階模型中強行展開成 3 通道。
    /// </summary>
    public (byte[] Data, int Channels) GetModelInput(int? targetChannels = null)
    {
        int ch = targetChannels is 1 or 3 ? targetChannels.Value : ModelChannels;
        return ch == 1 ? (ToGrayscaleBytes(), 1) : (Rgb, 3);
    }

    /// <summary>將數值向上對齊至 4 的倍數（BMP／GDI+ LockBits 標準 4-byte stride 對齊公式）。</summary>
    public static int AlignTo4(int value)
    {
        if (value <= 0)
            throw new StudioException("對齊數值必須大於 0。");
        return checked((value + 3) & ~3);
    }

    /// <summary>
    /// 將帶有列尾對齊 padding 的像素緩衝逐列去 padding 轉為緊密排列（width × height × channels）。
    /// 避免寬度非 4 倍數的 BMP／相機緩衝直接讀取造成斜切錯位。
    /// </summary>
    public static byte[] StripRowPadding(byte[] padded, int width, int height, int channels, int stride)
    {
        ArgumentNullException.ThrowIfNull(padded);
        if (width <= 0 || height <= 0)
            throw new StudioException("影像寬高必須大於 0。");
        if (channels is not (1 or 3))
            throw new StudioException($"通道數僅支援 1 或 3，實際為 {channels}。");
        int tightRow = checked(width * channels);
        int effectiveStride = stride > 0 ? stride : tightRow;
        if (effectiveStride < tightRow)
            throw new StudioException($"列步距 stride（{effectiveStride}）不可小於每列有效位元組數（{tightRow}）。");
        long required = (long)effectiveStride * (height - 1) + tightRow;
        if (padded.Length < required)
            throw new StudioException($"像素緩衝長度不足：需要至少 {required} 位元組，實際為 {padded.Length}。");

        var packed = new byte[checked(tightRow * height)];
        if (effectiveStride == tightRow)
        {
            Buffer.BlockCopy(padded, 0, packed, 0, packed.Length);
            return packed;
        }

        for (int y = 0; y < height; y++)
            Buffer.BlockCopy(padded, y * effectiveStride, packed, y * tightRow, tightRow);
        return packed;
    }

    /// <summary>
    /// 將寬度非 4 倍數的影像安全向右補齊為 4 的倍數寬度（外部需要 4-byte 寬度對齊時使用；訓練管線預設維持原圖尺寸不硬改比例）。
    /// replicateEdge 為 false 時補黑邊（0），為 true 時複製最右側像素邊界。
    /// 若原本寬度已是 4 的倍數則直接回傳原實例（零複製）。
    /// </summary>
    public RgbImageBuffer PadWidthToMultipleOf4(bool replicateEdge = false)
    {
        int alignedW = AlignTo4(Width);
        if (alignedW == Width)
            return this;

        var dst = new byte[checked(alignedW * Height * 3)];
        int srcRowBytes = checked(Width * 3);
        int dstRowBytes = checked(alignedW * 3);
        for (int y = 0; y < Height; y++)
        {
            int srcOff = y * srcRowBytes;
            int dstOff = y * dstRowBytes;
            Buffer.BlockCopy(Rgb, srcOff, dst, dstOff, srcRowBytes);
            if (replicateEdge)
            {
                byte r = Rgb[srcOff + srcRowBytes - 3];
                byte g = Rgb[srcOff + srcRowBytes - 2];
                byte b = Rgb[srcOff + srcRowBytes - 1];
                for (int x = Width; x < alignedW; x++)
                {
                    int p = dstOff + x * 3;
                    dst[p] = r;
                    dst[p + 1] = g;
                    dst[p + 2] = b;
                }
            }
        }

        return new RgbImageBuffer(alignedW, Height, dst, IsGrayscale);
    }

    public int Index(int x, int y) => (y * Width + x) * 3;

    public void GetPixel(int x, int y, out byte r, out byte g, out byte b)
    {
        int i = Index(x, y);
        r = Rgb[i];
        g = Rgb[i + 1];
        b = Rgb[i + 2];
    }

    public byte Gray(int x, int y)
    {
        GetPixel(x, y, out var r, out var g, out var b);
        return (byte)((r * 77 + g * 150 + b * 29) >> 8);
    }

    /// <summary>歐氏 RGB 距離，範圍約 0～441。</summary>
    public double ColorDistance(int x0, int y0, int x1, int y1)
    {
        GetPixel(x0, y0, out var r0, out var g0, out var b0);
        GetPixel(x1, y1, out var r1, out var g1, out var b1);
        int dr = r0 - r1, dg = g0 - g1, db = b0 - b1;
        return Math.Sqrt(dr * dr + dg * dg + db * db);
    }

    public double ColorDistance(int x, int y, byte r, byte g, byte b)
    {
        GetPixel(x, y, out var r0, out var g0, out var b0);
        int dr = r0 - r, dg = g0 - g, db = b0 - b;
        return Math.Sqrt(dr * dr + dg * dg + db * db);
    }

    public static RgbImageBuffer CreateSolid(int width, int height, byte r, byte g, byte b)
    {
        var rgb = new byte[checked(width * height * 3)];
        for (int i = 0; i < width * height; i++)
        {
            rgb[i * 3] = r;
            rgb[i * 3 + 1] = g;
            rgb[i * 3 + 2] = b;
        }

        return new RgbImageBuffer(width, height, rgb);
    }

    public static RgbImageBuffer FromGray(int width, int height, byte[] gray)
    {
        ArgumentNullException.ThrowIfNull(gray);
        if (gray.Length < width * height)
            throw new StudioException("灰階緩衝長度不足。");
        var rgb = new byte[checked(width * height * 3)];
        for (int i = 0; i < width * height; i++)
        {
            rgb[i * 3] = gray[i];
            rgb[i * 3 + 1] = gray[i];
            rgb[i * 3 + 2] = gray[i];
        }

        return new RgbImageBuffer(width, height, rgb, isGrayscale: true);
    }

    /// <summary>建立測試用影像：在指定矩形填入顏色。</summary>
    public void FillRect(int x, int y, int w, int h, byte r, byte g, byte b)
    {
        int x0 = Math.Clamp(x, 0, Width);
        int y0 = Math.Clamp(y, 0, Height);
        int x1 = Math.Clamp(x + w, 0, Width);
        int y1 = Math.Clamp(y + h, 0, Height);
        for (int yy = y0; yy < y1; yy++)
        {
            for (int xx = x0; xx < x1; xx++)
            {
                int i = Index(xx, yy);
                Rgb[i] = r;
                Rgb[i + 1] = g;
                Rgb[i + 2] = b;
            }
        }
    }
}

/// <summary>遮罩尺寸與類別 ID 上限。</summary>
public static class MaskLimits
{
    public const int MaxDimension = 16384;
    public const int MaxPixels = 64_000_000;
    public const int MinBrushSize = 1;
    public const int MaxBrushSize = 512;
    public const byte BackgroundId = 0;
    public const byte MinClassId = 1;
    public const byte MaxClassId = 254;
    public const int MaxUndoSteps = 30;

    public static void EnsureSize(int width, int height)
    {
        if (width <= 0 || height <= 0)
            throw new StudioException("遮罩寬高必須大於 0。");
        if (width > MaxDimension || height > MaxDimension)
            throw new StudioException($"遮罩尺寸超過上限 {MaxDimension}。");
        long pixels = (long)width * height;
        if (pixels > MaxPixels)
            throw new StudioException($"遮罩像素數超過上限 {MaxPixels}，已拒絕配置以避免記憶體耗盡。");
    }

    public static int ClampBrush(int size) => Math.Clamp(size, MinBrushSize, MaxBrushSize);
}
