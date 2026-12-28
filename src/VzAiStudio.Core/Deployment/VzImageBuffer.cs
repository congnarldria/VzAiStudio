using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Deployment;

/// <summary>
/// 產線記憶體影像。可直接由相機取像緩衝建立，不必先寫入硬碟。
/// 通道數允許 1（灰階）或 3（RGB）。
/// </summary>
public sealed class VzImageBuffer
{
    /// <summary>
    /// 以既有像素建立影像。stride 為 0 時預設緊密排列（width × channels）；
    /// 若 stride 為 0 但緩衝長度剛好等於 4-byte 對齊 stride × height（例如 BMP／GDI+ LockBits 原始陣列），
    /// 會自動偵測並逐列去除尾端 padding 轉為緊密排列，避免寬度非 4 倍數時畫面斜切錯位。
    /// </summary>
    public VzImageBuffer(int width, int height, int channels, byte[] pixels, int stride = 0)
    {
        if (width <= 0 || height <= 0)
            throw new VzModelException("影像寬高必須大於 0。");
        if (channels is not (1 or 3))
            throw new VzModelException("影像通道數只允許 1（灰階）或 3（RGB）。");
        ArgumentNullException.ThrowIfNull(pixels);
        if (stride < 0)
            throw new VzModelException($"影像 stride 不可為負數（實際為 {stride}）。");

        int tightRow = checked(width * channels);
        int aligned4Row = checked((tightRow + 3) & ~3);
        long tightTotal = (long)tightRow * height;
        long aligned4Total = (long)aligned4Row * height;

        int rowBytes;
        bool strippedPadding;
        if (stride > 0)
        {
            if (stride < tightRow)
                throw new VzModelException($"影像 stride（{stride}）小於每列所需位元組數（{tightRow}）。");
            long needed = (long)stride * (height - 1) + tightRow;
            if (pixels.Length < needed)
                throw new VzModelException($"影像緩衝長度不足：依 stride={stride} 需要至少 {needed} 位元組，實際僅 {pixels.Length} 位元組。");
            rowBytes = stride;
            strippedPadding = stride > tightRow;
        }
        else if (pixels.Length == tightTotal)
        {
            rowBytes = tightRow;
            strippedPadding = false;
        }
        else if (aligned4Row > tightRow && pixels.Length == aligned4Total)
        {
            // 自動偵測 BMP／GDI+ Bitmap.LockBits 的 4-byte 對齊列緩衝並去除每列尾端 padding。
            rowBytes = aligned4Row;
            strippedPadding = true;
        }
        else
        {
            string expectedDesc = aligned4Row > tightRow
                ? $"緊密長度 {tightTotal} 或 4-byte 對齊長度 {aligned4Total} 位元組"
                : $"緊密長度 {tightTotal} 位元組";
            throw new VzModelException(
                $"影像像素緩衝長度（{pixels.Length} 位元組）與尺寸 {width}×{height}×{channels} 不符（預期 {expectedDesc}；若有自訂列距請明確傳入 Stride）。");
        }

        Width = width;
        Height = height;
        Channels = channels;
        Stride = tightRow;
        SourceStride = rowBytes;
        HadRowPaddingStripped = strippedPadding;

        if (!strippedPadding)
        {
            Pixels = pixels;
        }
        else
        {
            var packed = new byte[checked(tightRow * height)];
            for (int y = 0; y < height; y++)
                Buffer.BlockCopy(pixels, y * rowBytes, packed, y * tightRow, tightRow);
            Pixels = packed;
        }
    }

    /// <summary>影像寬。</summary>
    public int Width { get; }

    /// <summary>影像高。</summary>
    public int Height { get; }

    /// <summary>通道數：1 或 3。</summary>
    public int Channels { get; }

    /// <summary>正規化後的每列位元組數（緊密排列＝Width × Channels）。</summary>
    public int Stride { get; }

    /// <summary>來源緩衝區原始每列位元組數（若曾自動或依指定 Stride 去除 padding，此值會大於 Width × Channels）。</summary>
    public int SourceStride { get; }

    /// <summary>是否已去除每列尾端對齊 padding。</summary>
    public bool HadRowPaddingStripped { get; }

    /// <summary>緊密排列的像素緩衝。</summary>
    public byte[] Pixels { get; }

    /// <summary>驗證影像緩衝並回傳緊密排列的正規化影像，供 Runtime 推論入口防呆呼叫。</summary>
    public VzImageBuffer ValidateAndNormalize()
    {
        if (Width <= 0 || Height <= 0)
            throw new VzModelException("影像寬高必須大於 0。");
        if (Channels is not (1 or 3))
            throw new VzModelException("影像通道數只允許 1（灰階）或 3（RGB）。");
        if (Pixels is null)
            throw new VzModelException("影像像素緩衝不可為 null。");

        int tightTotal = checked(Width * Height * Channels);
        if (Pixels.Length == tightTotal)
            return this;

        return new VzImageBuffer(Width, Height, Channels, Pixels, stride: 0);
    }

    /// <summary>是否為灰階。</summary>
    public bool IsGrayscale => Channels == 1;

    /// <summary>轉成核心 RGB 緩衝。灰階會展開成三通道。</summary>
    public RgbImageBuffer ToRgb()
    {
        if (Channels == 3)
            return new RgbImageBuffer(Width, Height, Pixels);
        return RgbImageBuffer.FromGray(Width, Height, Pixels);
    }

    /// <summary>從核心 RGB 緩衝建立。</summary>
    public static VzImageBuffer FromRgb(RgbImageBuffer image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return new VzImageBuffer(image.Width, image.Height, 3, image.Rgb);
    }

    /// <summary>從 RGB 位元組建立（可選 stride；stride=0 時自動偵測緊密或 4-byte 對齊）。</summary>
    public static VzImageBuffer FromRgb(int width, int height, byte[] rgb, int stride = 0) =>
        new(width, height, 3, rgb, stride);

    /// <summary>從灰階位元組建立（可選 stride；stride=0 時自動偵測緊密或 4-byte 對齊）。</summary>
    public static VzImageBuffer FromGray(int width, int height, byte[] gray, int stride = 0) =>
        new(width, height, 1, gray, stride);
}
