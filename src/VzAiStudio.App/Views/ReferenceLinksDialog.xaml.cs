using System.Diagnostics;
using System.Windows;
using System.Windows.Navigation;

namespace VzAiStudio.App.Views;

/// <summary>
/// 列出 BOT交接計劃.md 中的 7 筆公開官方參考連結。
/// </summary>
public partial class ReferenceLinksDialog : Window
{
    public sealed record ReferenceLinkItem(string Title, string Url, string Purpose);

    public ReferenceLinksDialog()
    {
        InitializeComponent();
        LinksList.ItemsSource = new[]
        {
            new ReferenceLinkItem("AIDI 3.2 發布", "https://cn.aqrose.com/id48358475.html", "算法畫布、CPU 推理、良品學習"),
            new ReferenceLinkItem("AIDI 3.3 發布", "https://cn.aqrose.com/id45769575.html", "三重檢測網路、EL 非監督分割、幾何匹配、智能標注、區域建模"),
            new ReferenceLinkItem("AIDI 3.4 發布", "https://cn.aqrose.com/id01782145.html", "智能標注重構、AI Agent、VLM 檢測、EL 異常分類、分割自動切分視圖"),
            new ReferenceLinkItem("官網下載頁", "https://cn.aqrose.com/dc224548.html", "確認最新安裝包仍是 3.4.1"),
            new ReferenceLinkItem("VisionFlow 0.13 工具清單", "https://aidi-sdk.cn-bj.ufileos.com/v0.13.0-release/auto_docs/tools.html", "最新 SDK 工具名稱"),
            new ReferenceLinkItem("VisionFlow 0.13 工具說明", "https://aidi-sdk.cn-bj.ufileos.com/v0.13.0-release/tool_introduction/index.html", "幾何匹配、EL、VLM、測量、斑點、自訂區域"),
            new ReferenceLinkItem("VisionFlow 0.13 更新", "https://aidi-sdk.cn-bj.ufileos.com/v0.13.0-release/relnotes.html", "中斷續訓、EL 分類、VLM 續訓"),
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
