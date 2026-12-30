using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using VzAiStudio.App.Controls;
using VzAiStudio.Core.Flow;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>
/// 掃描 UI 字串與會輸出給使用者的檔案，確認不含指定廠商字樣。
/// 「關於」對話框、說明選單實作與參考資料視窗由另一團隊處理，本測試先排除那些檔案。
/// </summary>
public sealed class UiVendorStringScanTests
{
    private static readonly string[] Forbidden =
    [
        "阿丘", "Aqrose", "AQROSE", "aqrose",
        "AIDI", "aidi", "VisionFlow", "visionflow",
        "aqlabel", "Aqlabel", "AqLabel", "vfmodel"
    ];

    private static readonly HashSet<string> ReservedForOtherTeam = new(StringComparer.OrdinalIgnoreCase)
    {
        Path.Combine("src", "VzAiStudio.App", "Views", "AboutDialog.xaml"),
        Path.Combine("src", "VzAiStudio.App", "Views", "AboutDialog.xaml.cs"),
        Path.Combine("src", "VzAiStudio.App", "Views", "ReferenceLinksDialog.xaml"),
        Path.Combine("src", "VzAiStudio.App", "Views", "ReferenceLinksDialog.xaml.cs"),
        Path.Combine("src", "VzAiStudio.App", "Views", "MainWindow.xaml.cs"),
        Path.Combine("docs", "help", "index.html")
    };

    [Fact]
    public void UiAndUserFacingFiles_DoNotContainVendorMarks()
    {
        var repo = FindRepoRoot();
        var hits = new List<string>();
        foreach (var file in EnumerateScanFiles(repo))
        {
            var relative = Path.GetRelativePath(repo, file);
            if (ReservedForOtherTeam.Contains(relative))
                continue;

            var text = File.ReadAllText(file);
            if (file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                text = ExtractCsUserFacingText(text);

            foreach (var mark in Forbidden)
            {
                if (ContainsForbiddenMark(text, mark))
                    hits.Add(relative + " 含有「" + mark + "」");
            }
        }

        Assert.True(hits.Count == 0, "UI 或使用者輸出仍含廠商字樣：\n" + string.Join("\n", hits));
    }

    [Fact]
    public void MainWindowTitle_UsesProductNameWithoutStageLabel()
    {
        var titleSource = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "ViewModels", "MainViewModel.Phase14.cs")));
        Assert.Contains("VzAiStudio", titleSource);
        Assert.DoesNotContain("第 15 階段", titleSource);
        Assert.DoesNotContain("二次開發 SDK", ExtractWindowTitleBlock(titleSource));
    }

    [Fact]
    public void FlowCanvas_EmptyAreaMenu_HasRealActions_AndHidesTemplateUntilAvailable()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                EnsureApplicationResources();
                var canvas = new FlowCanvasControl();
                canvas.Bind(new FlowEditorState(), "測試流程");
                canvas.FlowTemplateFeatureAvailable = false;
                var menu = canvas.CreateEmptyAreaContextMenu();
                var headers = CollectHeaders(menu).ToList();
                Assert.Contains("新增節點", headers);
                Assert.Contains("分割", headers);
                Assert.Contains("檢測", headers);
                Assert.Contains("貼上", headers);
                Assert.Contains("重新排列", headers);
                Assert.Contains("置中適配", headers);
                Assert.Contains("偏好設定", headers);
                Assert.DoesNotContain("從模板新增", headers);

                canvas.FlowTemplateFeatureAvailable = true;
                var withTemplate = CollectHeaders(canvas.CreateEmptyAreaContextMenu()).ToList();
                Assert.Contains("從模板新增", withTemplate);

                var source = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Controls", "FlowCanvasControl.xaml.cs")));
                Assert.Contains("開始訓練", source);
                Assert.Contains("執行推論", source);
                Assert.Contains("停止", source);
                var xaml = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Controls", "FlowCanvasControl.xaml")));
                Assert.Contains("＋新增節點", xaml);
                Assert.Contains("自動排版", xaml);
                Assert.Contains("置中適配", xaml);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            throw new Xunit.Sdk.XunitException("流程列空白處右鍵選單測試失敗：" + failure);
    }

    private static IEnumerable<string> CollectHeaders(ItemsControl menu)
    {
        foreach (var item in menu.Items)
        {
            if (item is MenuItem mi)
            {
                if (mi.Header is string header)
                    yield return header;
                foreach (var child in CollectHeaders(mi))
                    yield return child;
            }
        }
    }

    private static string ExtractCsUserFacingText(string source)
    {
        // 只掃字串常值，內部型別名稱與格式偵測副檔名不列入 UI 掃描。
        var matches = Regex.Matches(source, "@\"(?:[^\"]|\"\")*\"|\"(?:\\\\.|[^\"\\\\])*\"");
        return string.Join("\n", matches.Select(m => m.Value));
    }

    private static string ExtractWindowTitleBlock(string source)
    {
        var start = source.IndexOf("public string WindowTitle", StringComparison.Ordinal);
        Assert.True(start >= 0);
        return source.Substring(start, Math.Min(600, source.Length - start));
    }

    private static IEnumerable<string> EnumerateScanFiles(string repo)
    {
        var roots = new[]
        {
            Path.Combine(repo, "src", "VzAiStudio.App"),
            Path.Combine(repo, "src", "VzAiStudio.Core", "Services"),
            Path.Combine(repo, "src", "VzAiStudio.Sdk"),
            Path.Combine(repo, "samples", "VzAiStudio.SdkSample"),
            Path.Combine(repo, "docs")
        };
        foreach (var root in roots)
        {
            if (!Directory.Exists(root))
                continue;
            foreach (var file in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                    file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                    continue;
                var ext = Path.GetExtension(file);
                if (ext is ".cs" or ".xaml" or ".md" or ".html" or ".txt")
                    yield return file;
            }
        }

        var readme = Path.Combine(repo, "README.md");
        if (File.Exists(readme))
            yield return readme;
        var notices = Path.Combine(repo, "THIRD_PARTY_NOTICES");
        if (File.Exists(notices))
            yield return notices;
    }

    private static bool ContainsForbiddenMark(string text, string mark)
    {
        // 內部格式偵測可保留副檔名本身，但 UI 與輸出檔不得出現這些字樣。
        if (mark is "aqlabel" or "Aqlabel" or "AqLabel" or "vfmodel")
        {
            var stripped = text
                .Replace("\".aqlabel\"", "", StringComparison.Ordinal)
                .Replace("\".vfmodel\"", "", StringComparison.Ordinal)
                .Replace("\"*.vfmodel\"", "", StringComparison.Ordinal);
            return stripped.Contains(mark, StringComparison.Ordinal);
        }

        return text.Contains(mark, StringComparison.Ordinal);
    }

    private static void EnsureApplicationResources()
    {
        if (Application.Current is null)
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        if (!Application.Current!.Resources.MergedDictionaries.Any(d =>
                d.Source is not null && d.Source.OriginalString.Contains("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase)))
        {
            Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/VzAiStudio.App;component/Themes/DarkTheme.xaml", UriKind.Absolute)
            });
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VzAiStudio.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("找不到 VzAiStudio.sln");
    }

    private static string FindRepoFile(string relative)
    {
        var path = Path.Combine(FindRepoRoot(), relative);
        if (!File.Exists(path))
            throw new FileNotFoundException(relative);
        return path;
    }
}
