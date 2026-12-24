using System.IO;
using Microsoft.Win32;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>
/// 專案／工作區相關對話框的預設起始位置：固定預設專案目錄（執行檔旁 Projects）。
/// 純影像匯入、報表、資料包、模型匯出等對話框不套用，維持原本行為。
/// </summary>
internal static class ProjectDialogDefaults
{
    /// <summary>取得可作為起始位置的預設專案目錄；不存在時嘗試建立，失敗回傳 null。</summary>
    public static string? GetInitialDirectory()
    {
        var dir = DefaultProjectPaths.CurrentDirectory;
        try
        {
            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            return dir;
        }
        catch
        {
            return null;
        }
    }

    public static void Apply(OpenFolderDialog dialog, string? directory = null)
    {
        var dir = directory ?? GetInitialDirectory();
        if (dir is null || !Directory.Exists(dir))
            return;
        dialog.InitialDirectory = dir;
        // DefaultDirectory：使用者之後在同一對話框切換位置時，「預設」仍回到此目錄。
        dialog.DefaultDirectory = dir;
    }

    public static void Apply(FileDialog dialog, string? directory = null)
    {
        var dir = directory ?? GetInitialDirectory();
        if (dir is null || !Directory.Exists(dir))
            return;
        dialog.InitialDirectory = dir;
        dialog.DefaultDirectory = dir;
    }
}
