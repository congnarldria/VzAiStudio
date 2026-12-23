using System.Windows;

namespace VzAiStudio.App.Views;

/// <summary>
/// 關於 VzAiStudio 對話框（誠實說明獨立工作站定位，無假授權畫面）。
/// </summary>
public partial class AboutDialog : Window
{
    public AboutDialog()
    {
        InitializeComponent();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
