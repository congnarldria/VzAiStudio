using System.Windows;

namespace VzAiStudio.App.Views;

/// <summary>
/// 明確告知使用者：回退要等重開專案才生效，並提供立即重開。
/// </summary>
public partial class RollbackNoticeDialog : Window
{
    public bool RequestReopen { get; private set; }

    public RollbackNoticeDialog(string message)
    {
        InitializeComponent();
        MessageText.Text = message;
    }

    private void OnReopenClick(object sender, RoutedEventArgs e)
    {
        RequestReopen = true;
        DialogResult = true;
        Close();
    }

    private void OnLaterClick(object sender, RoutedEventArgs e)
    {
        RequestReopen = false;
        DialogResult = false;
        Close();
    }
}
