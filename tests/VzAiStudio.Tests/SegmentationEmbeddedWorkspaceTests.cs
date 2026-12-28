using System;
using System.IO;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>
/// 分割標注工作區改為單一主視窗內嵌，並改用原創向量 Icon 工具列的結構檢查。
/// </summary>
public class SegmentationEmbeddedWorkspaceTests
{
    [Fact]
    public void WorkspaceView_IsUserControl_AndWindowIsThinShell()
    {
        var view = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "SegmentationWorkspaceView.xaml")));
        Assert.StartsWith("<UserControl", view.TrimStart());

        var shell = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "SegmentationWindow.xaml")));
        Assert.DoesNotContain("ToolCircleBrushButton", shell);

        var shellCode = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "SegmentationWindow.xaml.cs")));
        Assert.Contains("SegmentationWorkspaceView", shellCode);
    }

    [Fact]
    public void MainWindow_EmbedsSegmentationWorkspace_InsteadOfOpeningDialog()
    {
        var xaml = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "MainWindow.xaml")));
        Assert.Contains("SegmentationWorkspaceHost", xaml);

        var code = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "MainWindow.xaml.cs")));
        Assert.Contains("ShowEmbeddedSegmentationWorkspace(nodeId)", code);
        Assert.DoesNotContain("new SegmentationWindow(_vm.Session, nodeId)", code);
        Assert.Contains("HandleShortcut", code);
    }

    [Fact]
    public void WorkspaceView_IconButtons_HaveTraditionalChineseToolTipsAndFastDelay()
    {
        var view = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "SegmentationWorkspaceView.xaml")));
        foreach (var name in new[]
                 {
                     "ToolCircleBrushButton", "ToolSquareBrushButton", "ToolLineBrushButton", "ToolSquareLineBrushButton",
                     "ToolPenFillButton", "ToolPencilFillButton", "ToolTwoPointCircleButton", "ToolMagicWandButton",
                     "ToolSmartForegroundButton", "ToolSmartBackgroundButton", "ToolEdgeSnapBoxButton", "ToolEdgeSnapPointButton",
                     "ToolEraserButton", "ToolPanButton", "MorphPanelButton",
                     "UndoIconButton", "RedoIconButton", "InvertIconButton", "FitIconButton", "SaveIconButton",
                     "SaveNextIconButton", "OkNextIconButton", "SaveTestIconButton", "HelpIconButton"
                 })
        {
            Assert.Contains($"x:Name=\"{name}\"", view);
        }

        Assert.Contains("圓形筆 — ", view);
        Assert.Contains("復原 — 復原上一步標注編輯（Ctrl+Z）", view);
        Assert.Contains("ToolTipService.InitialShowDelay\" Value=\"150\"", view);
        Assert.Contains("ToolTipService.ShowDuration\" Value=\"8000\"", view);
        Assert.DoesNotContain("Text=\"{Binding SmartHint}\" TextWrapping=\"Wrap\" Foreground", view);
        foreach (var panel in new[] { "PropBrushPanel", "PropMagicPanel", "PropEraserPanel", "PropSmartPanel", "PropEdgePanel", "PropMorphPanel", "PropHintPanel" })
            Assert.Contains($"x:Name=\"{panel}\"", view);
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
