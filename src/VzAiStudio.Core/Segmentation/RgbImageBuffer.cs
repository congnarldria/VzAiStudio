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
