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
                     "ToolSamButton",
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
        foreach (var panel in new[] { "PropBrushPanel", "PropMagicPanel", "PropEraserPanel", "PropSmartPanel", "PropSamPanel", "PropEdgePanel", "PropMorphPanel", "PropHintPanel" })
            Assert.Contains($"x:Name=\"{panel}\"", view);
    }

    [Fact]
    public void RightStepTabs_NamedStyle_SetsLightForeground_SoVerticalLabelsAreReadable()
    {
        // 具名樣式不會繼承 DarkTheme 的隱含 RadioButton 前景色；未指定時直排「① 標注管理」「② 訓練」會是預設黑色。
        var view = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "SegmentationWorkspaceView.xaml")));
        var start = view.IndexOf("x:Key=\"SegStepTabStyle\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "找不到 SegStepTabStyle");
        var end = view.IndexOf("</Style>", start, StringComparison.Ordinal);
        var style = view.Substring(start, end - start);
        Assert.Contains("<Setter Property=\"Foreground\" Value=\"{StaticResource TextPrimaryBrush}\" />", style);
    }

    [Fact]
    public void EmbeddedTrainingTab_ShowsYoloMissingWeightHint()
    {
        // 分割訓練已改在主視窗內嵌分頁進行，無權重提示必須出現在這個分頁，不能只留在已不再開啟的獨立訓練視窗。
        var view = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "SegmentationWorkspaceView.xaml")));
        Assert.Contains("Text=\"{Binding YoloHint}\"", view);
        Assert.Contains("YoloHintVisible", view);
    }

    [Fact]
    public void LeavingEmbeddedSegmentationNode_SavesDirtyTrainingParameters()
    {
        // 切換流程節點會釋放分割工作區；若此時不寫入訓練／推理參數，之後按 X 會顯示「全部已儲存」，但修改已遺失。
        var main = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "MainWindow.xaml.cs")));
        var start = main.IndexOf("private void CloseEmbeddedWorkspace()", StringComparison.Ordinal);
        Assert.True(start >= 0, "找不到 CloseEmbeddedWorkspace");
        var body = main.Substring(start);
        Assert.Contains("seg.SaveParametersIfDirty();", body);

        var view = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "SegmentationWorkspaceView.xaml.cs")));
        Assert.Contains("public void SaveParametersIfDirty()", view);
        Assert.Contains("_trainingVm.SaveUiParameters();", view);
    }

    [Fact]
    public void QuickLabelColors_Swatch_BindsBorderBackground_NotFreezableColor()
    {
        // SolidColorBrush.Color 的 Binding 找不到視覺樹，studio.log 會記 BINDING_ERROR，快捷色票也不會上色。
        var view = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "SegmentationWorkspaceView.xaml")));
        // 快捷色票已改成類別色塊加調色盤，同樣把顏色綁在 Background 上。
        Assert.DoesNotMatch("<SolidColorBrush[^>]*Color=\"\\{Binding", view);
        Assert.Contains("Background=\"{Binding Swatch}\"", view);
        Assert.Contains("Background=\"{Binding NewLabelColorBrush}\"", view);
        Assert.Contains("<Border x:Name=\"SwatchBorder\" Background=\"{TemplateBinding Background}\"", view);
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
