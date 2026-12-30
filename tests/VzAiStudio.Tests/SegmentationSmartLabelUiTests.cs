using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Tests;

/// <summary>分割標注智能標注介面修正：工具中文名稱、提示文字與智能筆劃生命週期。</summary>
public sealed class SegmentationSmartLabelUiTests
{
    // 與分割標注視窗工具列按鈕的 CommandParameter 一一對應。
    private static readonly Dictionary<string, string> ExpectedToolNames = new()
    {
        ["CircleBrush"] = "圓形筆",
        ["SquareBrush"] = "方形筆",
        ["LineBrush"] = "線形筆",
        ["SquareLineBrush"] = "方形線筆",
        ["PenFill"] = "鋼筆填充",
        ["PencilFill"] = "鉛筆填充",
        ["TwoPointCircle"] = "兩點畫圓",
        ["MagicWand"] = "魔術棒",
        ["SmartForeground"] = "增加筆",
        ["SmartBackground"] = "刪除筆",
        ["Eraser"] = "橡皮擦",
        ["Pan"] = "平移",
        ["EdgeSnapBox"] = "貼邊框選",
        ["EdgeSnapPoint"] = "貼邊點選",
        ["Sam"] = "SAM 智能標注"
    };

    [Fact]
    public void ToolDisplayNames_CoverEveryToolbarTool_WithTraditionalChinese()
    {
        Assert.Equal(
            ExpectedToolNames.Keys.OrderBy(k => k, StringComparer.Ordinal),
            SegmentationToolDisplayNames.KnownToolNames.OrderBy(k => k, StringComparer.Ordinal));

        foreach (var (tool, expected) in ExpectedToolNames)
        {
            string display = SegmentationToolDisplayNames.GetDisplayName(tool);
            Assert.Equal(expected, display);
            Assert.NotEqual(tool, display);
            // SAM 是模型正式縮寫，顯示名稱「SAM 智能標注」會含這三個字母；其餘工具不得洩漏英文列舉名。
            if (!string.Equals(tool, "Sam", StringComparison.Ordinal))
                Assert.DoesNotContain(tool, display, StringComparison.OrdinalIgnoreCase);
            Assert.True(display.Any(c => c >= 0x4E00 && c <= 0x9FFF), $"{tool} 的顯示名稱不是中文：{display}");
        }
    }

    [Fact]
    public void ToolDisplayNames_UnknownTool_DoesNotLeakEnglishName()
    {
        Assert.Equal("未知工具", SegmentationToolDisplayNames.GetDisplayName("SomethingElse"));
        Assert.Equal("未知工具", SegmentationToolDisplayNames.GetDisplayName(null));
    }

    [Fact]
    public void SmartSegmentation_EmptyForegroundMessage_MentionsIncreaseBrushButton()
    {
        var image = RgbImageBuffer.CreateSolid(16, 16, 200, 200, 200);
        var engine = new SmartSegmentationEngine();

        var none = engine.Preview(image, [], fillHoles: false, smooth: false);
        Assert.False(none.Success);
        Assert.Contains("「增加筆」", none.Message);
        Assert.Contains("預覽智能標注", none.Message);
        Assert.DoesNotContain("增加工具筆", none.Message);

        // 只有刪除筆（背景）筆劃時，同樣要提示先用「增加筆」。
        var backgroundOnly = engine.Preview(image,
        [
            new SmartAnnotationStroke { Kind = SmartStrokeKind.Background, Radius = 1, Points = [new MaskPoint(3, 3)] }
        ], fillHoles: false, smooth: false);
        Assert.False(backgroundOnly.Success);
        Assert.Contains("「增加筆」", backgroundOnly.Message);
    }

    [Fact]
    public void SmartHint_DescribesUsageStepsAndStrokeColors()
    {
        Assert.Contains("「增加筆」", SmartSegmentationEngine.UsageHint);
        Assert.Contains("「刪除筆」", SmartSegmentationEngine.UsageHint);
        Assert.Contains("預覽智能標注", SmartSegmentationEngine.UsageHint);
        Assert.Contains("套用智能標注", SmartSegmentationEngine.UsageHint);
        Assert.Contains("綠色", SmartSegmentationEngine.UsageHint);
        Assert.Contains("琥珀", SmartSegmentationEngine.UsageHint);
    }

    [Fact]
    public void EditorState_SmartStroke_AddClearApplyAndReloadLifecycle()
    {
        var image = RgbImageBuffer.CreateSolid(24, 24, 210, 210, 210);
        image.FillRect(6, 6, 10, 10, 15, 15, 15);
        var document = VzAiStudio.Core.Services.SegmentationService.CreateEmpty("node1");
        var editor = new SegmentationEditorState(document, new MaskCanvas(24, 24)) { CurrentImage = image };

        // 加入前景與背景筆劃後保留在狀態中，供畫布持續顯示。
        editor.AddSmartStroke(SmartStrokeKind.Foreground, [new MaskPoint(10, 10), new MaskPoint(11, 10)], 2);
        editor.AddSmartStroke(SmartStrokeKind.Background, [new MaskPoint(2, 2)], 2);
        Assert.Equal(2, editor.SmartStrokes.Count);
        Assert.Equal(SmartStrokeKind.Foreground, editor.SmartStrokes[0].Kind);
        Assert.Equal(SmartStrokeKind.Background, editor.SmartStrokes[1].Kind);

        // 預覽不會清掉筆劃，使用者仍看得到自己畫的位置。
        var preview = editor.PreviewSmart();
        Assert.True(preview.Success, preview.Message);
        Assert.NotNull(editor.SmartPreviewMask);
        Assert.Equal(2, editor.SmartStrokes.Count);

        // 清除筆劃。
        editor.ClearSmartStrokes();
        Assert.Empty(editor.SmartStrokes);
        Assert.Null(editor.SmartPreviewMask);

        // 套用智能標注後筆劃清空。
        editor.AddSmartStroke(SmartStrokeKind.Foreground, [new MaskPoint(10, 10)], 1);
        var applied = editor.ApplySmartPreview();
        Assert.True(applied.Success, applied.Message);
        Assert.Empty(editor.SmartStrokes);
        Assert.Null(editor.SmartPreviewMask);

        // 切換影像／視圖會重建畫布，舊筆劃一併清除。
        editor.AddSmartStroke(SmartStrokeKind.Foreground, [new MaskPoint(10, 10)], 1);
        editor.AddSmartStroke(SmartStrokeKind.Background, [new MaskPoint(1, 1)], 1);
        editor.ReplaceCanvas(new MaskCanvas(24, 24), MaskClip.Full(24, 24));
        Assert.Empty(editor.SmartStrokes);
        Assert.Null(editor.SmartPreviewMask);
    }
}
