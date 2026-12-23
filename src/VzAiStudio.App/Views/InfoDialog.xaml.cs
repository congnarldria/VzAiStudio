using System.Windows;

namespace VzAiStudio.App.Views;

/// <summary>
/// 顯示工作區或專案資訊的唯讀對話框。
/// </summary>
public partial class InfoDialog : Window
{
    public InfoDialog(string title, string body)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        BodyBox.Text = body;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
