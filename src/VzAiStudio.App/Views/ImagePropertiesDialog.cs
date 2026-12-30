using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace VzAiStudio.App.Views;

/// <summary>
/// 圖庫「影像內容／屬性」對話框。顯示真實影像資訊，並提供一鍵複製完整路徑。
/// </summary>
public sealed class ImagePropertiesDialog : Window
{
    private readonly string _fullPath;

    public ImagePropertiesDialog(string body, string fullPath)
    {
        _fullPath = fullPath ?? "";
        Title = "影像內容／屬性";
        Width = 680;
        Height = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x24));
        Foreground = Brushes.White;

        var root = new DockPanel { Margin = new Thickness(14) };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0)
        };
        DockPanel.SetDock(buttons, Dock.Bottom);

        var copy = new Button { Content = "複製完整路徑", Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 0, 8, 0) };
        var status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.LightGray, Margin = new Thickness(0, 0, 12, 0) };
        copy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(_fullPath);
                status.Text = "已複製完整路徑。";
            }
            catch (Exception ex)
            {
                status.Text = "複製失敗：" + ex.Message;
            }
        };
        var close = new Button { Content = "關閉", Padding = new Thickness(12, 4, 12, 4), IsCancel = true };
        close.Click += (_, _) => Close();
        buttons.Children.Add(status);
        buttons.Children.Add(copy);
        buttons.Children.Add(close);

        var text = new TextBox
        {
            Text = body ?? "",
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = new SolidColorBrush(Color.FromRgb(0x28, 0x28, 0x30)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8)
        };

        root.Children.Add(buttons);
        root.Children.Add(text);
        Content = root;
    }
}
