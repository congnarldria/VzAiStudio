using System.Diagnostics;
using System.IO;
using System.Windows;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>
/// 關於 VzAiStudio 對話框（誠實說明獨立工作站定位，並顯示 AGPL-3.0 法律聲明）。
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

    private void OnOpenLicenseClick(object sender, RoutedEventArgs e)
    {
        string? licensePath = FindLicenseFile();
        try
        {
            if (licensePath is not null)
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = licensePath,
                    UseShellExecute = true
                });
                return;
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = "https://www.gnu.org/licenses/agpl-3.0.html",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                "無法開啟授權條款：" + ex.Message + "\n\n請開啟程式目錄或原始碼中的 LICENSE，或前往 https://www.gnu.org/licenses/agpl-3.0.html。",
                "關於 VzAiStudio",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }

    private static string? FindLicenseFile()
    {
        var starts = new[]
        {
            AppContext.BaseDirectory,
            Directory.GetCurrentDirectory()
        };

        foreach (string start in starts)
        {
            DirectoryInfo? dir = new(start);
            for (int i = 0; i < 8 && dir is not null; i++)
            {
                string candidate = Path.Combine(dir.FullName, "LICENSE");
                if (File.Exists(candidate))
                    return candidate;
                dir = dir.Parent;
            }
        }

        return null;
    }
}
