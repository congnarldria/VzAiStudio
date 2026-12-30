using System.IO;
using System.Windows;
using VzAiStudio.App.ScreenKeyboard;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App;

/// <summary>
/// VzAiStudio 應用程式進入點。
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(
                $"發生未預期錯誤：\n{args.Exception.Message}",
                "VzAiStudio 錯誤",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true;
        };

        // 全域螢幕鍵盤：任何視窗／對話框的文字或數字欄取得焦點時自動彈出。
        var settingsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VzAiStudio");
        OnScreenKeyboardService.Start(new StudioPreferencesService(settingsDir));
    }
}
