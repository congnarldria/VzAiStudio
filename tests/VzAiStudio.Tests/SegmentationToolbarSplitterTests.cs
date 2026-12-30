using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// 分割標注工作區工具區高度：上下限、偏好設定保存，以及分隔線結構檢查。
/// </summary>
public sealed class SegmentationToolbarSplitterTests
{
    [Fact]
    public void Layout_DefaultMinMax_AreReasonable()
    {
        Assert.Equal(42, SegmentationToolbarLayout.MinHeight);
        Assert.Equal(112, SegmentationToolbarLayout.DefaultHeight);
        Assert.True(SegmentationToolbarLayout.DefaultHeight > SegmentationToolbarLayout.MinHeight);
        Assert.True(SegmentationToolbarLayout.AbsoluteMaxHeight > SegmentationToolbarLayout.DefaultHeight);
        Assert.Equal(200, SegmentationToolbarLayout.MinCanvasAreaHeight);
    }

    [Fact]
    public void Layout_ClampStored_TreatsMissingOrInvalidAsDefaultMarker()
    {
        Assert.Equal(0, SegmentationToolbarLayout.ClampStored(0));
        Assert.Equal(0, SegmentationToolbarLayout.ClampStored(-8));
        Assert.Equal(0, SegmentationToolbarLayout.ClampStored(double.NaN));
        Assert.Equal(SegmentationToolbarLayout.MinHeight, SegmentationToolbarLayout.ClampStored(10));
        Assert.Equal(SegmentationToolbarLayout.AbsoluteMaxHeight, SegmentationToolbarLayout.ClampStored(900));
        Assert.Equal(160, SegmentationToolbarLayout.ClampStored(160));
    }

    [Fact]
    public void Layout_ResolveHeight_RespectsAvailableSpace()
    {
        // 可用高度很大時，仍受絕對上限限制。
        Assert.Equal(SegmentationToolbarLayout.DefaultHeight, SegmentationToolbarLayout.ResolveHeight(0, 900));
        Assert.Equal(180, SegmentationToolbarLayout.ResolveHeight(180, 900));
        Assert.Equal(SegmentationToolbarLayout.MinHeight, SegmentationToolbarLayout.ResolveHeight(20, 900));

        // 可用高度變小時，最大高度要留下畫布空間。
        double max = SegmentationToolbarLayout.ResolveMaxHeight(360);
        Assert.Equal(360 - SegmentationToolbarLayout.SplitterHeight - SegmentationToolbarLayout.MinCanvasAreaHeight, max);
        Assert.Equal(max, SegmentationToolbarLayout.ResolveHeight(400, 360));
        Assert.Equal(SegmentationToolbarLayout.MinHeight, SegmentationToolbarLayout.ResolveHeight(20, 360));
    }

    [Fact]
    public void Preferences_SaveAndLoadToolbarHeight()
    {
        using var tmp = new TempWorkspace();
        var pref = tmp.Session.Preferences.LoadPreferences();
        Assert.Equal(0, pref.SegmentationToolbarHeight);

        pref.SegmentationToolbarHeight = 168;
        tmp.Session.Preferences.SavePreferences(pref);
        Assert.Equal(168, tmp.Session.Preferences.LoadPreferences().SegmentationToolbarHeight);
        Assert.Equal(168, new StudioPreferencesService(tmp.SettingsDir).LoadPreferences().SegmentationToolbarHeight);

        pref.SegmentationToolbarHeight = 12;
        tmp.Session.Preferences.SavePreferences(pref);
        Assert.Equal(SegmentationToolbarLayout.MinHeight, tmp.Session.Preferences.LoadPreferences().SegmentationToolbarHeight);

        pref.SegmentationToolbarHeight = 800;
        tmp.Session.Preferences.SavePreferences(pref);
        Assert.Equal(SegmentationToolbarLayout.AbsoluteMaxHeight, tmp.Session.Preferences.LoadPreferences().SegmentationToolbarHeight);
    }

    [Fact]
    public void Preferences_OldFileWithoutToolbarHeight_UsesDefaultMarker()
    {
        using var tmp = new TempWorkspace();
        var path = Path.Combine(tmp.SettingsDir, StudioPreferencesService.PreferencesFileName);
        File.WriteAllText(path, """
            {
              "format": "vzpref",
              "formatVersion": 1,
              "themeName": "深色工業",
              "annotationFillOpacity": 0.45
            }
            """);
        var pref = tmp.Session.Preferences.LoadPreferences();
        Assert.Equal(0, pref.SegmentationToolbarHeight);

        tmp.Session.Preferences.SavePreferences(pref);
        Assert.Contains("segmentationToolbarHeight", File.ReadAllText(path));
        Assert.False(File.Exists(Path.Combine(tmp.Root, "recent-projects.json")));
        Assert.False(File.Exists(Path.Combine(tmp.SettingsDir, "recent-projects.json")));
    }

    [Fact]
    public void WorkspaceView_HasHorizontalToolbarSplitter()
    {
        var view = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "SegmentationWorkspaceView.xaml")));
        Assert.Contains("x:Name=\"ToolbarSplitter\"", view);
        Assert.Contains("ResizeDirection=\"Rows\"", view);
        Assert.Contains("Cursor=\"SizeNS\"", view);
        Assert.Contains("MouseDoubleClick=\"OnToolbarSplitterDoubleClick\"", view);
        Assert.Contains("x:Name=\"ToolbarScrollViewer\"", view);
        Assert.Contains("x:Name=\"TitleBarScroll\"", view);
        Assert.Contains("x:Name=\"PropertyBarScroll\"", view);
        Assert.Contains("ShowDefectLayerCheck", view);
        Assert.DoesNotContain("返回主流程", view);

        var code = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "SegmentationWorkspaceView.xaml.cs")));
        Assert.Contains("PersistToolbarHeight", code);
        Assert.Contains("LoadPreferences", code);
        Assert.Contains("SavePreferences", code);

        // 其他節點工作區不是同一個共用版面，不應被這次改動波及。
        var detection = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "DetectionWindow.xaml")));
        Assert.DoesNotContain("ToolbarSplitter", detection);
    }

    private static string FindRepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        throw new FileNotFoundException(relative);
    }
}
