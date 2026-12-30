namespace VzAiStudio.Core.Gallery;

/// <summary>已解碼的縮圖像點與原圖中繼資料。像素為緊密排列，不含 BMP stride 填充。</summary>
public sealed class CachedThumbnail
{
    public const byte FormatGray8 = 1;
    public const byte FormatBgra32 = 2;

    public required int OriginalWidth { get; init; }
    public required int OriginalHeight { get; init; }
    public required int ThumbWidth { get; init; }
    public required int ThumbHeight { get; init; }
    public required byte PixelFormat { get; init; }
    public required byte[] Pixels { get; init; }
    public string PixelFormatName { get; init; } = "--";
    public int BitsPerPixel { get; init; }
    public double DpiX { get; init; } = 96;
    public double DpiY { get; init; } = 96;

    public int BytesPerPixel => PixelFormat == FormatGray8 ? 1 : 4;

    public int Stride => ThumbWidth * BytesPerPixel;
}
