namespace VzAiStudio.Core.Imaging.Sources;

/// <summary>
/// 可選的檔案解碼器。App 啟動時可掛上 WPF 解碼，以支援 TIFF／GIF；
/// 未掛上時使用 Core 的 BMP／PNG／JPEG 解碼。
/// </summary>
public static class ImageDecodeRuntime
{
    public static Func<string, PinnedPixelLease>? FileDecoder { get; set; }

    public static Func<byte[], string?, PinnedPixelLease>? BytesDecoder { get; set; }
}
