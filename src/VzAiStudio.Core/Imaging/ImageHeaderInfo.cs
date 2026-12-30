namespace VzAiStudio.Core.Imaging;

/// <summary>只讀檔頭得到的影像尺寸與預計存放格式。無法判斷格式時 Channels 為 0。</summary>
public sealed record ImageHeaderInfo(
    int Width,
    int Height,
    int Channels,
    bool HasAlpha,
    string PixelFormatName)
{
    public bool FormatKnown => Channels > 0 && Width > 0 && Height > 0;

    /// <summary>快取列距。與載入後緊密排列的 stride 相同：寬 × 每像素通道位元組。</summary>
    public int Stride => FormatKnown ? Width * Channels : 0;

    /// <summary>解碼後像素位元組。含 stride，即 stride × 高。</summary>
    public long DecodedBytes => FormatKnown ? (long)Stride * Height : 0;

    public bool IsGrayscale => Channels == 1;
    public bool IsColor => Channels >= 3;
}
