using System.Windows;

namespace VzAiStudio.App.Views;

/// <summary>
/// 第 14 階段完整快捷鍵表。主要快捷鍵已實際綁定。
/// </summary>
public partial class ShortcutsDialog : Window
{
    public ShortcutsDialog()
    {
        InitializeComponent();
        ShortcutText.Text = VzAiStudio.Core.Services.ShortcutCatalog.ToDisplayText();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
