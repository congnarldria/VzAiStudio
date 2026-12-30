using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Tests.TestSupport;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>筆刷四檔預設大小與自訂顯示。</summary>
public sealed class BrushSizePresetTests
{
    [Fact]
    public void 四檔預設為小中大特大()
    {
        Assert.Equal(new[] { 5, 25, 50, 100 }, BrushSizePresets.All.Select(p => p.Size).ToArray());
        Assert.Equal(new[] { "小", "中", "大", "特大" }, BrushSizePresets.All.Select(p => p.Name).ToArray());
    }

    [Theory]
    [InlineData(5, "小 5 px")]
    [InlineData(25, "中 25 px")]
    [InlineData(50, "大 50 px")]
    [InlineData(100, "特大 100 px")]
    [InlineData(8, "自訂 8 px")]
    [InlineData(512, "自訂 512 px")]
    public void 顯示文字在四檔與自訂之間正確(int size, string expected)
    {
        Assert.Equal(expected, BrushSizePresets.DisplayText(size));
        Assert.Equal(BrushSizePresets.All.Any(p => p.Size == size), BrushSizePresets.IsPreset(size));
    }

    [Fact]
    public void 工作區下拉選單與偏好設定有接上()
    {
        var root = FindRepoRoot();
        var xaml = File.ReadAllText(Path.Combine(root, "src", "VzAiStudio.App", "Views", "SegmentationWorkspaceView.xaml"));
        Assert.Contains("BrushSizePresetCombo", xaml);
        var combo = xaml.IndexOf("BrushSizePresetCombo", StringComparison.Ordinal);
        var brush = xaml.IndexOf("ToolCircleBrushButton", StringComparison.Ordinal);
        Assert.True(combo > brush, "預設大小下拉選單應放在筆刷 icon 附近。");
        var vm = File.ReadAllText(Path.Combine(root, "src", "VzAiStudio.App", "ViewModels", "SegmentationViewModel.cs"));
        Assert.Contains("SyncBrushSizePresetItems", vm);
        Assert.Contains("SegmentationBrushSize", vm);
        var comboBlock = xaml[combo..xaml.IndexOf("</ComboBox>", combo, StringComparison.Ordinal)];
        Assert.Contains("IsEditable=\"True\"", comboBlock);
    }

    [Fact]
    public void 左側工具列依常用程度排列且群組間有分隔線()
    {
        var xaml = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "VzAiStudio.App", "Views", "SegmentationWorkspaceView.xaml"));
        string[] expected =
        [
            "ToolPanButton",
            "ToolGroupSeparator1", "ToolCircleBrushButton", "ToolEraserButton", "ToolSquareBrushButton", "BrushSizePresetCombo",
            "ToolGroupSeparator2", "ToolPenFillButton", "ToolLineBrushButton", "ToolSquareLineBrushButton", "ToolPencilFillButton", "ToolTwoPointCircleButton",
            "ToolGroupSeparator3", "ToolMagicWandButton", "ToolSmartForegroundButton", "ToolSmartBackgroundButton", "ToolEdgeSnapBoxButton", "ToolEdgeSnapPointButton",
            "ToolSamButton",
            "ToolGroupSeparator4", "MorphPanelButton"
        ];
        int previous = -1;
        foreach (var name in expected)
        {
            int at = xaml.IndexOf($"x:Name=\"{name}\"", StringComparison.Ordinal);
            Assert.True(at > previous, $"{name} 的位置不正確。");
            previous = at;
        }
    }

    [Fact]
    public void 四檔都在允許範圍內且示意圓點逐級變大()
    {
        double previous = 0;
        foreach (var preset in BrushSizePresets.All)
        {
            Assert.InRange(preset.Size, MaskLimits.MinBrushSize, MaskLimits.MaxBrushSize);
            double dot = BrushSizePresets.DotDiameter(preset.Size);
            Assert.True(dot > previous);
            previous = dot;
        }
    }

    [Theory]
    [InlineData(5)]
    [InlineData(25)]
    [InlineData(50)]
    [InlineData(100)]
    public void 四檔大小同時套用圓形方形線形筆與橡皮擦(int size)
    {
        SegmentationEditorState Make(out MaskCanvas canvas)
        {
            canvas = new MaskCanvas(400, 400);
            var doc = new SegmentationAnnotationDocument { NodeId = "n", Palette = LabelPaletteService.CreateDefault() };
            return new SegmentationEditorState(doc, canvas) { BrushSize = size };
        }
        static int ColumnCount(MaskCanvas c, int x) => Enumerable.Range(0, c.Height).Count(y => c.Defect[c.Index(x, y)] != 0);

        var square = Make(out var sq);
        square.BrushShape = BrushShape.Square;
        square.PaintStamp(200, 200);
        Assert.Equal(size * size, sq.Defect.Count(v => v != 0));
        square.EraserShape = EraserShape.Square;
        square.EraseStamp(200, 200);
        Assert.DoesNotContain(sq.Defect, v => v != 0);

        var circle = Make(out var ci);
        circle.BrushShape = BrushShape.Circle;
        circle.PaintStamp(200, 200);
        int circleCount = ci.Defect.Count(v => v != 0);
        Assert.InRange(circleCount, size * size / 2, size * size - 1);
        Assert.InRange(ColumnCount(ci, 200), size - 1, size);
        circle.EraserShape = EraserShape.Circle;
        circle.EraseStamp(200, 200);
        Assert.DoesNotContain(ci.Defect, v => v != 0);

        foreach (bool squareLine in new[] { false, true })
        {
            var line = Make(out var li);
            line.PaintLine(120, 200, 280, 200, squareLine);
            Assert.InRange(ColumnCount(li, 200), size - 1, size);
            line.EraserShape = squareLine ? EraserShape.Square : EraserShape.Circle;
            line.EraseLine(120, 200, 280, 200);
            Assert.DoesNotContain(li.Defect, v => v != 0);
        }
    }

    [Fact]
    public void 偏好設定預設為中25且舊檔的0也改用預設()
    {
        using var tmp = new TempWorkspace();
        Assert.Equal(25, tmp.Session.Preferences.LoadPreferences().SegmentationBrushSize);
        File.WriteAllText(Path.Combine(tmp.SettingsDir, StudioPreferencesService.PreferencesFileName),
            "{\"format\":\"vzpref\",\"formatVersion\":1,\"segmentationBrushSize\":0}");
        Assert.Equal(25, tmp.Session.Preferences.LoadPreferences().SegmentationBrushSize);
    }

    [Theory]
    [InlineData(15)]
    [InlineData(30)]
    [InlineData(60)]
    public void 舊偏好設定中的舊預設值顯示為自訂(int old)
    {
        using var tmp = new TempWorkspace();
        File.WriteAllText(Path.Combine(tmp.SettingsDir, StudioPreferencesService.PreferencesFileName),
            "{\"format\":\"vzpref\",\"formatVersion\":1,\"segmentationBrushSize\":" + old + "}");
        int loaded = tmp.Session.Preferences.LoadPreferences().SegmentationBrushSize;
        Assert.Equal(old, loaded);
        Assert.False(BrushSizePresets.IsPreset(loaded));
        Assert.Equal($"自訂 {old} px", BrushSizePresets.DisplayText(loaded));
    }

    [Theory]
    [InlineData("40", 40)]
    [InlineData(" 1 ", 1)]
    [InlineData("512", 512)]
    [InlineData("70 px", 70)]
    [InlineData("中 33 px", 33)]
    [InlineData("特大 120", 120)]
    [InlineData("自訂 12 px", 12)]
    [InlineData("４５", 45)]
    public void 手動輸入合法整數直接套用(string text, int expected)
    {
        var r = BrushSizePresets.ParseInput(text, 25);
        Assert.True(r.Accepted);
        Assert.False(r.Clamped);
        Assert.Equal(expected, r.Size);
        Assert.Equal("", r.Hint);
    }

    [Theory]
    [InlineData("0", 1)]
    [InlineData("-8", 1)]
    [InlineData("513", 512)]
    [InlineData("99999999999999", 512)]
    public void 手動輸入超出範圍夾到邊界並提示(string text, int expected)
    {
        var r = BrushSizePresets.ParseInput(text, 25);
        Assert.True(r.Clamped);
        Assert.Equal(expected, r.Size);
        Assert.Contains($"{expected} px", r.Hint);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("12.5")]
    [InlineData("-")]
    [InlineData("1 2")]
    public void 手動輸入非整數還原原值(string text)
    {
        var r = BrushSizePresets.ParseInput(text, 37);
        Assert.False(r.Accepted);
        Assert.Equal(37, r.Size);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "VzAiStudio.sln")) && !Directory.Exists(Path.Combine(dir.FullName, "src")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("找不到專案根目錄。");
    }
}
