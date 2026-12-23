using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Tests;

public sealed class MagicWandAndSmartSegmentationTests
{
    [Fact]
    public void MagicWand_ToleranceRoiAndFillHoles()
    {
        var image = RgbImageBuffer.CreateSolid(20, 20, 10, 10, 10);
        image.FillRect(4, 4, 12, 12, 200, 30, 30);
        image.FillRect(8, 8, 4, 4, 10, 10, 10);

        var loose = MagicWandEngine.Select(image, 5, 5, 20, roi: null, fillHoles: false);
        Assert.Equal(1, loose[5 * 20 + 5]);
        Assert.Equal(0, loose[9 * 20 + 9]);

        var filled = MagicWandEngine.Select(image, 5, 5, 20, roi: null, fillHoles: true);
        Assert.Equal(1, filled[9 * 20 + 9]);

        var roi = new MaskRect(0, 0, 10, 20);
        var clipped = MagicWandEngine.Select(image, 5, 5, 20, roi, fillHoles: false);
        Assert.Equal(1, clipped[5 * 20 + 5]);
        Assert.Equal(0, clipped[5 * 20 + 12]);
        Assert.Equal(0, clipped[0]);
    }

    [Fact]
    public void SmartAnnotation_SnapsToEdge_AndBackgroundStrokeCuts()
    {
        var image = RgbImageBuffer.CreateSolid(48, 32, 220, 220, 220);
        image.FillRect(8, 6, 20, 20, 25, 25, 25);
        var engine = new SmartSegmentationEngine();
        Assert.False(engine.RequiresTrainedModel);
        Assert.Contains("不依賴訓練模型", engine.Description);

        var preview = engine.Preview(image,
        [
            new SmartAnnotationStroke { Kind = SmartStrokeKind.Foreground, Radius = 1, Points = [new MaskPoint(16, 16)] }
        ], fillHoles: true, smooth: false);
        Assert.True(preview.Success, preview.Message);
        Assert.Equal(1, preview.Mask[16 * 48 + 16]);
        Assert.Equal(0, preview.Mask[16 * 48 + 40]);
        int inside = 0, leak = 0;
        for (int y = 6; y < 26; y++)
        for (int x = 8; x < 28; x++)
            if (preview.Mask[y * 48 + x] != 0) inside++;
        for (int y = 0; y < 32; y++)
        for (int x = 32; x < 48; x++)
            if (preview.Mask[y * 48 + x] != 0) leak++;
        Assert.True(inside > 200, $"前景應吸附缺陷塊，實際 {inside}");
        Assert.True(leak < 20, $"不應溢流到亮背景，實際 {leak}");

        var cut = engine.Preview(image,
        [
            new SmartAnnotationStroke { Kind = SmartStrokeKind.Foreground, Radius = 1, Points = [new MaskPoint(16, 16)] },
            new SmartAnnotationStroke { Kind = SmartStrokeKind.Background, Radius = 2, Points = [new MaskPoint(24, 16), new MaskPoint(24, 20)] }
        ], fillHoles: false, smooth: false);
        Assert.True(cut.Success, cut.Message);
        Assert.Equal(0, cut.Mask[16 * 48 + 24]);
    }

    [Fact]
    public void SmartAnnotation_UniformImage_DoesNotFlood_AndThinBarIsSafe()
    {
        var uniform = RgbImageBuffer.CreateSolid(40, 40, 80, 80, 80);
        var engine = new SmartSegmentationEngine();
        var preview = engine.Preview(uniform,
        [
            new SmartAnnotationStroke { Kind = SmartStrokeKind.Foreground, Radius = 1, Points = [new MaskPoint(20, 20)] }
        ], fillHoles: false, smooth: false);
        Assert.True(preview.Success, preview.Message);
        Assert.True(preview.SelectedPixels < 40 * 40, "純色無對比時不得選取整張圖。");
        Assert.True(preview.SelectedPixels > 0);

        var thin = RgbImageBuffer.CreateSolid(40, 20, 230, 230, 230);
        thin.FillRect(4, 9, 30, 3, 20, 20, 20);
        var bar = engine.Preview(thin,
        [
            new SmartAnnotationStroke { Kind = SmartStrokeKind.Foreground, Radius = 1, Points = [new MaskPoint(10, 10), new MaskPoint(20, 10)] }
        ], fillHoles: false, smooth: false);
        Assert.True(bar.Success, bar.Message);
        Assert.Equal(1, bar.Mask[10 * 40 + 18]);
        Assert.Equal(0, bar.Mask[2 * 40 + 18]);
    }

    [Fact]
    public void SmartAnnotation_ApplyAndCancel()
    {
        var image = RgbImageBuffer.CreateSolid(24, 24, 210, 210, 210);
        image.FillRect(6, 6, 10, 10, 15, 15, 15);
        var document = SegmentationServiceDocument();
        var canvas = new MaskCanvas(24, 24);
        var editor = new SegmentationEditorState(document, canvas) { CurrentImage = image };
        editor.AddSmartStroke(SmartStrokeKind.Foreground, [new MaskPoint(10, 10)], 1);
        var preview = editor.PreviewSmart();
        Assert.True(preview.Success, preview.Message);
        editor.CancelSmartPreview();
        Assert.Null(editor.SmartPreviewMask);
        Assert.False(canvas.HasAnyDefect());

        editor.AddSmartStroke(SmartStrokeKind.Foreground, [new MaskPoint(10, 10)], 1);
        var applied = editor.ApplySmartPreview();
        Assert.True(applied.Success, applied.Message);
        Assert.True(canvas.HasAnyDefect());
    }

    private static SegmentationAnnotationDocument SegmentationServiceDocument() =>
        VzAiStudio.Core.Services.SegmentationService.CreateEmpty("node1");
}
