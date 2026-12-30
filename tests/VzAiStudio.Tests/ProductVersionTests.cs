using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using System.Xml.Linq;
using VzAiStudio.App;
using VzAiStudio.App.ViewModels;
using VzAiStudio.App.Views;
using VzAiStudio.Core.Services;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>產品版號由 Directory.Build.props 統一設定，畫面與日誌從組件讀取。</summary>
public sealed class ProductVersionTests
{
    private const string Expected = "0.1.0.0";

    [Fact]
    public void DirectoryBuildProps_IsTheSingleVersionSource()
    {
        var propsPath = Path.Combine(FindRepoRoot(), "Directory.Build.props");
        Assert.True(File.Exists(propsPath), "缺少 Directory.Build.props");
        var doc = XDocument.Load(propsPath);
        Assert.Equal(Expected, ReadProp(doc, "Version"));
        Assert.Equal(Expected, ReadProp(doc, "AssemblyVersion"));
        Assert.Equal(Expected, ReadProp(doc, "FileVersion"));
        Assert.Equal(Expected, ReadProp(doc, "InformationalVersion"));
        Assert.Equal("false", ReadProp(doc, "IncludeSourceRevisionInInformationalVersion"));
        Assert.Null(doc.Descendants("TargetFramework").FirstOrDefault());

        foreach (var csproj in Directory.GetFiles(FindRepoRoot(), "*.csproj", SearchOption.AllDirectories))
        {
            if (csproj.Contains($"{Path.DirectorySeparatorChar}build{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                continue;
            var text = File.ReadAllText(csproj);
            Assert.DoesNotContain("<Version>", text);
            Assert.DoesNotContain("<AssemblyVersion>", text);
            Assert.DoesNotContain("<FileVersion>", text);
            Assert.DoesNotContain("<InformationalVersion>", text);
        }
    }

    [Theory]
    [InlineData(typeof(VzAiStudio.App.App))]
    [InlineData(typeof(StudioLogService))]
    [InlineData(typeof(VzAiStudio.Sdk.VzInferenceRunner))]
    [InlineData(typeof(VzAiStudio.Runtime.VzModelSession))]
    [InlineData(typeof(VzAiStudio.Sam.SamCudaRuntimeProbe))]
    public void ManagedAssembly_ReportsUnifiedVersion(Type type)
    {
        var assembly = type.Assembly;
        Assert.Equal(Expected, assembly.GetName().Version?.ToString());
        Assert.Equal(Expected, assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version);
        Assert.Equal(Expected, assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
        Assert.Equal(Expected, StudioProductVersion.Read(assembly));
        Assert.Equal("VzAiStudio " + Expected, StudioProductVersion.DisplayName(assembly));

        var path = assembly.Location;
        Assert.False(string.IsNullOrWhiteSpace(path));
        var info = FileVersionInfo.GetVersionInfo(path);
        Assert.Equal(Expected, info.FileVersion);
        Assert.Equal(Expected, info.ProductVersion);
    }

    [Fact]
    public void WindowTitleAndStartupLog_ReadAssemblyVersion()
    {
        var vm = new MainViewModel();
        Assert.StartsWith("VzAiStudio " + Expected, vm.WindowTitle);
        Assert.DoesNotContain("0.15.0", vm.WindowTitle);
        Assert.Equal("VzAiStudio " + Expected + " 啟動。", StudioProductVersion.StartupLogMessage(typeof(VzAiStudio.App.App).Assembly));
    }

    [Fact]
    public void AboutDialog_ShowsAssemblyVersion()
    {
        Exception? failure = null;
        string? shown = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                    _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var merged = Application.Current!.Resources.MergedDictionaries;
                if (!merged.Any(d => d.Source is not null && d.Source.OriginalString.Contains("DarkTheme", StringComparison.OrdinalIgnoreCase)))
                {
                    merged.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/VzAiStudio.App;component/Themes/DarkTheme.xaml", UriKind.Absolute)
                    });
                }
                var dlg = new AboutDialog();
                shown = dlg.DisplayedProductVersion;
                dlg.Close();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(failure);
        Assert.Equal("VzAiStudio " + Expected, shown);
    }

    [Fact]
    public void NativeDll_WhenPresent_ReportsUnifiedFileVersion()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "VzAiStudio.Native.dll"),
            Path.Combine(FindRepoRoot(), "src", "VzAiStudio.App", "bin", "Release", "net10.0-windows", "VzAiStudio.Native.dll"),
            Path.Combine(FindRepoRoot(), "build", "native-cpu", "Release", "VzAiStudio.Native.dll")
        };
        var path = candidates.FirstOrDefault(File.Exists);
        Assert.False(string.IsNullOrWhiteSpace(path), "找不到 VzAiStudio.Native.dll，無法核對原生版本資源。");
        var info = FileVersionInfo.GetVersionInfo(path!);
        Assert.Equal(Expected, info.FileVersion);
        Assert.Equal(Expected, info.ProductVersion);
    }

    private static string ReadProp(XDocument doc, string name)
    {
        var value = doc.Descendants(name).Select(e => e.Value.Trim()).FirstOrDefault();
        Assert.False(string.IsNullOrWhiteSpace(value), "Directory.Build.props 缺少 " + name);
        return value!;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")) &&
                File.Exists(Path.Combine(dir.FullName, "VzAiStudio.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("找不到倉庫根目錄。");
    }
}
