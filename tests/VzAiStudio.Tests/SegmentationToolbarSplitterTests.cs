using System.Threading;
using System.Windows;
using System.Windows.Controls;
using VzAiStudio.App.Views;
using VzAiStudio.Core.Flow;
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
        Assert.Equal(80, SegmentationToolbarLayout.DefaultHeight);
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

    [Fact]
    public void WorkspaceView_LayoutsWithoutClipping_AtTargetResolutionsAndScaling()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("分隔線版面");
        var flow = new FlowEditorState(project.Flow);
        var input = FlowGraph.FindInputNode(flow.Document)!.Id;
        var seg = flow.AddNode("segment", input);
        Assert.True(seg.Success, seg.Message);
        project.Flow = FlowGraph.Clone(flow.Document);
        tmp.Session.SaveActiveProjectFlow();

        Exception? failure = null;
        WpfTestHost.Run(() =>
        {
            try
            {
                EnsureApplicationResources();
                var view = new SegmentationWorkspaceView(tmp.Session, seg.NodeId!);

                // 對應 1920×1080／1600×900，以及 100%／120% 縮放後的邏輯尺寸。
                // 後半組再扣掉選單、流程列與狀態列，模擬工作區實際可用高度。
                foreach (var size in new[]
                         {
                             new Size(1920, 1080),
                             new Size(1600, 900),
                             new Size(1600, 900),
                             new Size(1334, 750),
                             new Size(1920, 720),
                             new Size(1600, 540),
                             new Size(1334, 400)
                         })
                {
                    Layout(view, size);
                    AssertVisibleInside(view, "ToolbarSplitter");
                    AssertVisibleInside(view, "TitleBarScroll");
                    AssertVisibleInside(view, "PropertyBarScroll");
                    AssertVisibleInside(view, "ShowDefectLayerCheck");
                    AssertVisibleInside(view, "OpenTrainingButton");
                    AssertVisibleInside(view, "AiPreLabelIconButton");
                    AssertVisibleInside(view, "Canvas");
                    var preLabel = (System.Windows.Controls.Button)view.FindName("AiPreLabelIconButton")!;
                    Assert.True(preLabel.ActualWidth > 30, "AI 預標按鈕應顯示文字，寬度需大於純圖示。");

                    var canvas = (FrameworkElement)view.FindName("Canvas")!;
                    Assert.True(canvas.ActualHeight >= 180, $"畫布高度不足：{size.Width}×{size.Height} → {canvas.ActualHeight}");
                    Assert.True(canvas.ActualWidth >= 200, $"畫布寬度不足：{size.Width}×{size.Height} → {canvas.ActualWidth}");
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });


        if (failure is not null)
            throw new Xunit.Sdk.XunitException("目標解析度版面檢查失敗：" + failure);
    }

    private static void Layout(FrameworkElement element, Size size)
    {
        element.ApplyTemplate();
        element.Measure(size);
        element.Arrange(new Rect(size));
        element.UpdateLayout();
    }

    private static void AssertVisibleInside(FrameworkElement root, string name)
    {
        var child = root.FindName(name) as FrameworkElement;
        Assert.NotNull(child);
        Assert.True(child!.ActualWidth > 1, name + " 寬度為 0");
        Assert.True(child.ActualHeight > 1, name + " 高度為 0");
        var origin = child.TranslatePoint(new Point(0, 0), root);
        Assert.True(origin.X >= -1, name + " 左側超出工作區");
        Assert.True(origin.Y >= -1, name + " 上方超出工作區");
        Assert.True(origin.X + child.ActualWidth <= root.ActualWidth + 1.5, name + " 右側超出工作區");
        Assert.True(origin.Y + child.ActualHeight <= root.ActualHeight + 1.5, name + " 下方超出工作區");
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
