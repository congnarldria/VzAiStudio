using System.Windows;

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
    }
}
