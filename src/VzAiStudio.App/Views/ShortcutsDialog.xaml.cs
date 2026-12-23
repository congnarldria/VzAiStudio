using System.Windows;

namespace VzAiStudio.App.Views;

/// <summary>
/// 第 3 階段快捷鍵說明。完整自訂快捷鍵仍待第 14 階段。
/// </summary>
public partial class ShortcutsDialog : Window
{
    public ShortcutsDialog()
    {
        InitializeComponent();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
