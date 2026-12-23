using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// 防止 WPF 啟動時因 StaticResource 往後參照而直接炸掉。
/// 這類錯誤在 Linux 編譯不會出現，必須用 XML 順序檢查擋住。
/// </summary>
public sealed class XamlStaticResourceOrderTests
{
    [Fact]
    public void DarkTheme_StaticResources_MustReferencePreviouslyDefinedKeys()
    {
        var appRoot = XamlStaticResourceScanner.FindAppProjectRoot();
        var themePath = Path.Combine(appRoot, "Themes", "DarkTheme.xaml");
        Assert.True(File.Exists(themePath), $"找不到主題檔：{themePath}");

        var issues = XamlStaticResourceScanner.ScanDictionaryOrder(themePath);
        Assert.True(issues.Count == 0, string.Join(Environment.NewLine, issues));
    }

    [Fact]
    public void AppXamlFiles_StaticResources_MustExistInThemeOrEarlierLocalKeys()
    {
        var appRoot = XamlStaticResourceScanner.FindAppProjectRoot();
        var themePath = Path.Combine(appRoot, "Themes", "DarkTheme.xaml");
        var themeKeys = XamlStaticResourceScanner.CollectDefinedKeys(themePath);
        Assert.Contains("SubtleButtonStyle", themeKeys);
        Assert.Contains("FlowToolbarButtonStyle", themeKeys);

        var issues = new List<string>();
        foreach (var xaml in Directory.GetFiles(appRoot, "*.xaml", SearchOption.AllDirectories))
        {
            if (xaml.EndsWith($"{Path.DirectorySeparatorChar}Themes{Path.DirectorySeparatorChar}DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) ||
                xaml.EndsWith("/Themes/DarkTheme.xaml", StringComparison.OrdinalIgnoreCase))
            {
                issues.AddRange(XamlStaticResourceScanner.ScanDictionaryOrder(xaml));
                continue;
            }

            issues.AddRange(XamlStaticResourceScanner.ScanFileReferences(xaml, themeKeys));
        }

        Assert.True(issues.Count == 0, string.Join(Environment.NewLine, issues));
    }

    [Fact]
    public void Scanner_DetectsForwardBasedOnReference()
    {
        var temp = Path.Combine(Path.GetTempPath(), "VzAiStudioTests", Guid.NewGuid().ToString("N") + ".xaml");
        Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
        File.WriteAllText(temp, """
            <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                <Style x:Key="LaterStyle" TargetType="Button" BasedOn="{StaticResource MissingBase}" />
                <Style x:Key="MissingBase" TargetType="Button" />
            </ResourceDictionary>
            """);

        try
        {
            var issues = XamlStaticResourceScanner.ScanDictionaryOrder(temp);
            Assert.Contains(issues, i => i.Contains("MissingBase", StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
