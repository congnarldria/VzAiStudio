using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Tests;

/// <summary>
/// stage5 合併後仍缺的標註規則：推論結果預設紅色、清空目前遮罩要確認、畫布右鍵選單。
/// </summary>
public sealed class SegmentationStage5GapTests
{
    [Fact]
    public void Stage5_AlreadyHasBrushPresetsAndGreenDefectDefault()
    {
        Assert.Equal(25, BrushSizePresets.DefaultSize);
        Assert.Equal(new[] { 5, 25, 50, 100 }, BrushSizePresets.All.Select(p => p.Size).ToArray());
        Assert.Equal("#2ECC71", LabelPaletteService.DefaultDefectColor);
        Assert.Equal("#2ECC71", LabelPaletteService.CreateDefault().Classes[0].Color);

        var palette = LabelPaletteService.CreateDefault();
        palette.Classes[0].Color = "#3B9EFF";
        palette.ColorSchemeVersion = 0;
        LabelPaletteService.MigrateLegacyColors(palette);
        Assert.Equal("#3B9EFF", palette.Classes[0].Color);
    }

    [Fact]
    public void PredictionOverlay_DefaultDisplay_IsRed()
    {
        Assert.Equal((0xE7, 0x4C, 0x3C), AnnotationOverlayComposer.PredictionColor);

        var canvas = new MaskCanvas(5, 5);
        var prediction = new byte[25];
        prediction[canvas.Index(2, 2)] = 1;
        var pixels = AnnotationOverlayComposer.ComposeBgra(
            canvas,
            LabelPaletteService.CreateDefault(),
            0.45,
            null,
            visibility: new OverlayVisibilityOptions { ShowDefect = false, ShowFocus = false, ShowIgnore = false, ShowPrediction = true },
            predictionMask: prediction);

        int p = canvas.Index(2, 2) * 4;
        Assert.Equal(0x3C, pixels[p]);
        Assert.Equal(0x4C, pixels[p + 1]);
        Assert.Equal(0xE7, pixels[p + 2]);
        Assert.True(pixels[p + 3] > 0);
    }

    [Fact]
    public void Workspace_KeepsSplitterAndAddsCanvasContextMenu()
    {
        var view = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "SegmentationWorkspaceView.xaml")));
        Assert.Contains("x:Name=\"ToolbarSplitter\"", view);
        Assert.Contains("x:Name=\"BrushSizePresetCombo\"", view);
        Assert.Contains("ClearCurrentIconButton", view);

        var code = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "SegmentationWorkspaceView.xaml.cs")));
        Assert.Contains("ShowCanvasContextMenu", code);
        Assert.Contains("清除目前遮罩", code);

        var clear = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "ViewModels", "SegmentationViewModel.ColorAndClear.cs")));
        Assert.Contains("⚠ 確定要清除目前影像", clear);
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
