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
}
