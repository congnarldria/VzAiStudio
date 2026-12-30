namespace VzAiStudio.Core.Imaging;

/// <summary>
/// 第 1、2 階段共用的影像副檔名判斷。解碼仍由 App 的 WPF 服務負責。
/// </summary>
public static class SupportedImageFormats
{
    public static readonly string[] Extensions =
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".gif"
    };

    public const string OpenFileDialogFilter =
        "支援的影像格式 (*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.gif)|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.gif|所有檔案 (*.*)|*.*";

    public static bool IsSupportedFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var ext = Path.GetExtension(path);
        return Extensions.Any(e => e.Equals(ext, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>本機路徑、UNC 或 https 位址是否為支援的影像副檔名。</summary>
    public static bool IsSupportedAddress(string address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return false;
        if (address.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            address.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri))
                return false;
            return IsSupportedFile(uri.AbsolutePath);
        }

        return IsSupportedFile(address);
    }
}
