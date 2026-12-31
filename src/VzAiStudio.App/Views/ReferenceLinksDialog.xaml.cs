using System.Diagnostics;
using System.Windows;
using System.Windows.Navigation;

namespace VzAiStudio.App.Views;

/// <summary>
/// 列出 VzAiStudio 公開文件的參考連結。
/// </summary>
public partial class ReferenceLinksDialog : Window
{
    public sealed record ReferenceLinkItem(string Title, string Url, string Purpose);

    public ReferenceLinksDialog()
    {
        InitializeComponent();
        LinksList.ItemsSource = new[]
        {
            new ReferenceLinkItem("自動標註說明", "https://github.com/congnarldria/VzAiStudio/blob/main/docs/AUTO_LABELING.md", "自動標註現況、模型選型與授權"),
            new ReferenceLinkItem("SAM 互動標註", "https://github.com/congnarldria/VzAiStudio/blob/main/docs/SAM_ANNOTATION.md", "SAM 權重放置與互動標註"),
            new ReferenceLinkItem("外部標註工具", "https://github.com/congnarldria/VzAiStudio/blob/main/docs/EXTERNAL_LABELING.md", "透過交換資料夾與外部標註工具往返"),
            new ReferenceLinkItem("專案格式", "https://github.com/congnarldria/VzAiStudio/blob/main/docs/project-format.md", "VzAiStudio 自有專案資料夾格式"),
            new ReferenceLinkItem("無顯卡／CPU 執行", "https://github.com/congnarldria/VzAiStudio/blob/main/docs/CPU_ONLY_GUIDE.md", "CPU-only 與多模型執行緒"),
            new ReferenceLinkItem("C# 二次開發", "https://github.com/congnarldria/VzAiStudio/blob/main/docs/SECONDARY_DEVELOPMENT.md", "VzAiStudio.Sdk 推理介面"),
            new ReferenceLinkItem("測試報告總索引", "https://github.com/congnarldria/VzAiStudio/blob/main/docs/test-reports/README.md", "中、英、日三語測試報告"),
        };
    }

    private void OnHyperlinkNavigate(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            var dlg = new NoticeDialog("無法開啟連結", $"無法以預設瀏覽器開啟連結：\n{e.Uri.AbsoluteUri}\n\n{ex.Message}", isError: true)
            {
                Owner = this
            };
            dlg.ShowDialog();
        }
        e.Handled = true;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
