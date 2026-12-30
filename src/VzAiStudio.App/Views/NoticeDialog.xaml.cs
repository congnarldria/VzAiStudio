using System.Windows;
using System.Windows.Media;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>
/// 深色主題提示與錯誤對話框（用於顯示操作說明或檔案載入錯誤）。
/// </summary>
public partial class NoticeDialog : Window
{
    public NoticeDialog(string title, string message, bool isError = false)
    {
        InitializeComponent();
        Title = isError ? $"錯誤 — {title}" : $"功能提示 — {title}";
        TitleText.Text = title;
        MessageText.Text = message;

        if (isError)
        {
            // 錯誤彈窗一律寫入 studio.log，之後可直接從日誌追查，不必再靠截圖。
            StudioLogService.Default.Error("錯誤彈窗", $"{title}：{message}");
            IconGlyph.Text = "!";
            IconGlyph.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E74C3C"));
            IconBadge.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E74C3C"));
            IconBadge.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#22E74C3C"));
        }
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
