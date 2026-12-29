using VzAiStudio.Core.Imaging;

namespace VzAiStudio.Sdk;

/// <summary>
/// 二次開發影像輸入。可從檔案路徑、相機原始像素或已編碼位元組建立。
/// 無效輸入會丟出含繁體中文說明的 <see cref="InvalidOperationException"/>，避免難以理解的原生當機。
/// </summary>
public sealed class VzImageInput
{
    private VzImageInput(DecodedImage decoded, string sourceDescription)
    {
        Width = decoded.Width;
        Height = decoded.Height;
        Channels = decoded.Channels;
        Rgb = decoded.Rgb;
        IsGrayscale = decoded.IsGrayscale;
        SourceDescription = sourceDescription;
        Buffer = decoded.Buffer;
    }

    /// <summary>影像寬。</summary>
    public int Width { get; }

    /// <summary>影像高。</summary>
    public int Height { get; }

    /// <summary>原始通道數：1 為灰階，3 為彩色。</summary>
    public int Channels { get; }

    /// <summary>是否以灰階來源建立。</summary>
    public bool IsGrayscale { get; }

    /// <summary>內部 RGB 交錯緩衝（灰階會展開成三通道）。</summary>
    public byte[] Rgb { get; }

    /// <summary>來源說明，例如檔案路徑或 raw。</summary>
    public string SourceDescription { get; }

    internal Core.Segmentation.RgbImageBuffer Buffer { get; }

    /// <summary>
    /// 從檔案路徑載入影像。支援 BMP／PNG／JPEG，以及繁體中文路徑。
    /// </summary>
    public static VzImageInput FromFile(string path)
    {
        var decoded = StudioImageCodec.DecodeFile(path);
        return new VzImageInput(decoded, path);
    }

    /// <summary>
    /// 從相機 SDK 原始像素緩衝區建立。
    /// 通道數只允許 1（灰階）或 3（RGB；若相機輸出 BGR，請先自行轉成 RGB 或在文件說明中對調）。
    /// stride 為 0 時視為 width × channels。
    /// </summary>
    public static VzImageInput FromRawPixels(byte[] data, int width, int height, int channels, int stride = 0)
    {
        var decoded = StudioImageCodec.FromRaw(data, width, height, channels, stride);
        return new VzImageInput(decoded, "raw-pixels");
    }

    /// <summary>
    /// 從已編碼影像位元組建立。可選擇提供檔名提示以利錯誤訊息。
    /// </summary>
    public static VzImageInput FromEncodedBytes(byte[] bytes, string? hintName = null)
    {
        var decoded = StudioImageCodec.DecodeBytes(bytes, hintName);
        return new VzImageInput(decoded, hintName ?? "encoded-bytes");
    }
}
