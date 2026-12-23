namespace VzAiStudio.Core.Abstractions;

/// <summary>
/// 由畫面層提供的縮圖寫入介面。Core 本身不解碼影像，避免依賴 WPF。
/// </summary>
public interface IProjectThumbnailWriter
{
    /// <summary>
    /// 從來源影像產生 PNG 縮圖並寫入 destinationPngPath。
    /// </summary>
    Task WriteThumbnailAsync(string sourceImagePath, string destinationPngPath, CancellationToken cancellationToken = default);
}
