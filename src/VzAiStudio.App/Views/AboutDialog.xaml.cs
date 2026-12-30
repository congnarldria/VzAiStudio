using System.Windows;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>
/// 關於 VzAiStudio 對話框（誠實說明獨立工作站定位，無假授權畫面）。
/// </summary>
public partial class AboutDialog : Window
{
    public AboutDialog()
    {
        InitializeComponent();
        VersionText.Text = StudioProductVersion.DisplayName(typeof(AboutDialog).Assembly);
    }

    /// <summary>關於畫面目前顯示的產品名稱與版號，供測試核對是否來自組件。</summary>
    public string DisplayedProductVersion => VersionText.Text;

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
