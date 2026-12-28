using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Deployment;

/// <summary>
/// 產線記憶體影像。可直接由相機取像緩衝建立，不必先寫入硬碟。
/// 通道數允許 1（灰階）或 3（RGB）。
/// </summary>
public sealed class VzImageBuffer
{
    /// <summary>以既有像素建立影像。stride 為 0 時視為 width × channels。</summary>
    public VzImageBuffer(int width, int height, int channels, byte[] pixels, int stride = 0)
    {
        if (width <= 0 || height <= 0)
            throw new VzModelException("影像寬高必須大於 0。");
        if (channels is not (1 or 3))
            throw new VzModelException("影像通道數只允許 1（灰階）或 3（RGB）。");
        ArgumentNullException.ThrowIfNull(pixels);

        int rowBytes = stride > 0 ? stride : checked(width * channels);
        if (rowBytes < width * channels)
            throw new VzModelException("影像 stride 小於一列所需位元組。");
        if (pixels.Length < checked(rowBytes * height))
            throw new VzModelException("影像緩衝長度不足。");

        Width = width;
        Height = height;
        Channels = channels;
        if (channels == 3 && stride == 0)
        {
            Pixels = pixels;
        }
        else
        {
            var packed = new byte[checked(width * height * channels)];
            for (int y = 0; y < height; y++)
                Buffer.BlockCopy(pixels, y * rowBytes, packed, y * width * channels, width * channels);
            Pixels = packed;
        }
    }

    /// <summary>影像寬。</summary>
    public int Width { get; }

    /// <summary>影像高。</summary>
    public int Height { get; }

    /// <summary>通道數：1 或 3。</summary>
    public int Channels { get; }

    /// <summary>緊密排列的像素緩衝。</summary>
    public byte[] Pixels { get; }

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

    /// <summary>從 RGB 位元組建立。</summary>
    public static VzImageBuffer FromRgb(int width, int height, byte[] rgb) =>
        new(width, height, 3, rgb);

    /// <summary>從灰階位元組建立。</summary>
    public static VzImageBuffer FromGray(int width, int height, byte[] gray) =>
        new(width, height, 1, gray);
}
