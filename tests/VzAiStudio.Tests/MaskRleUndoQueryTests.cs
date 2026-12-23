using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Tests;

public sealed class MaskRleUndoQueryTests
{
    [Fact]
    public void Rle_RoundTrip_EmptyFullCheckerNoiseAndLarge()
    {
        AssertRoundTripBytes(8, 8, new byte[64]);
        AssertRoundTripBytes(8, 8, Enumerable.Repeat((byte)1, 64).ToArray());

        var checker = new byte[64];
        for (int i = 0; i < 64; i++)
            checker[i] = (byte)(((i / 8) + i) % 2);
        AssertRoundTripBytes(8, 8, checker);

        var rng = new Random(7);
        var noise = new byte[32 * 24];
        rng.NextBytes(noise);
        AssertRoundTripBytes(32, 24, noise);

        var large = new ushort[256 * 128];
        for (int i = 0; i < large.Length; i++)
            large[i] = (ushort)(i % 17 == 0 ? 3 : 0);
        var encoded = MaskRleCodec.EncodeUInt16(256, 128, large);
        var decoded = MaskRleCodec.DecodeUInt16(encoded, out var w, out var h);
        Assert.Equal(256, w);
        Assert.Equal(128, h);
        Assert.Equal(large, decoded);
        Assert.True(encoded.Length < large.Length * 2, "稀疏大圖的 RLE 應明顯小於原始 16 位元陣列。");
    }

    [Fact]
    public void UndoRedo_DirtyRectRestoresExactly()
    {
        var canvas = new MaskCanvas(32, 32);
        var undo = new MaskUndoStack();
        var before = canvas.Clone();
        BrushStampEngine.Stamp(canvas, AnnotationLayerType.Defect, 8, 8, 5, BrushShape.Circle, 1, MaskClip.Full(32, 32), false, null);
        undo.Push(before, canvas);
        Assert.Equal(1, canvas.Defect[canvas.Index(8, 8)]);
        Assert.True(undo.Undo(canvas));
        Assert.Equal(0, canvas.Defect[canvas.Index(8, 8)]);
        Assert.True(undo.Redo(canvas));
        Assert.Equal(1, canvas.Defect[canvas.Index(8, 8)]);
    }

    [Fact]
    public void ConnectedComponents_FilterAndHistogramTotalsMatch()
    {
        var canvas = new MaskCanvas(40, 30);
        var clip = MaskClip.Full(40, 30);
        BrushStampEngine.Stamp(canvas, AnnotationLayerType.Defect, 8, 8, 5, BrushShape.Square, 1, clip, false, null);
        BrushStampEngine.Stamp(canvas, AnnotationLayerType.Defect, 28, 20, 5, BrushShape.Square, 1, clip, false, null);
        var palette = LabelPaletteService.CreateDefault();
        var components = ConnectedComponentEngine.Extract(canvas, "img", "full", palette, includeFocus: false, includeIgnore: false);
        Assert.Equal(2, components.Count);
        Assert.All(components, c => Assert.True(c.Area > 0 && c.Width > 0 && c.Height > 0));

        var filtered = AnnotationQueryEngine.Filter(components, new AnnotationFilterCriteria { MinArea = 1, ClassId = 1 });
        Assert.Equal(2, filtered.Count);
        var none = AnnotationQueryEngine.Filter(components, new AnnotationFilterCriteria { MinX = 100 });
        Assert.Empty(none);

        var report = AnnotationQueryEngine.BuildDistribution(components, 40, 30);
        Assert.Equal(components.Count, report.TotalComponents);
        Assert.Equal(components.Count, AnnotationQueryEngine.HistogramTotal(report.ClassDistribution));
        Assert.Equal(components.Count, AnnotationQueryEngine.HistogramTotal(report.WidthHistogram));
        Assert.Equal(components.Count, AnnotationQueryEngine.HistogramTotal(report.HeightHistogram));
        Assert.Equal(components.Count, AnnotationQueryEngine.HistogramTotal(report.AngleHistogram));
        Assert.Equal(components.Count, AnnotationQueryEngine.HistogramTotal(report.AreaHistogram));
        Assert.Equal(components.Count, AnnotationQueryEngine.HistogramTotal(report.PositionGrid));
        Assert.Equal(components.Count, AnnotationQueryEngine.HistogramTotal(report.Quadrants));
    }

    [Fact]
    public void UniqueColor_AndDeleteClassClearsMask()
    {
        var palette = LabelPaletteService.CreateDefault();
        var second = LabelPaletteService.Add(palette, "刮痕");
        Assert.Throws<VzAiStudio.Core.Exceptions.StudioException>(() =>
            LabelPaletteService.ChangeColor(palette, second.Id, palette.Classes[0].Color));

        var canvas = new MaskCanvas(8, 8);
        canvas.Defect[0] = second.Id;
        var document = new SegmentationAnnotationDocument { NodeId = "n", Palette = palette };
        var editor = new SegmentationEditorState(document, canvas);
        var deleted = editor.DeleteClass(second.Id, remapToDefault: false);
        Assert.True(deleted.Success, deleted.Message);
        Assert.Equal(0, canvas.Defect[0]);
        Assert.DoesNotContain(document.Palette.Classes, c => c.Id == second.Id);
    }

    [Fact]
    public void FocusLearning_CannotSaveWithoutDefect_IgnoreLayerIndependent()
    {
        var document = new SegmentationAnnotationDocument { NodeId = "n", Palette = LabelPaletteService.CreateDefault() };
        var canvas = new MaskCanvas(10, 10);
        var editor = new SegmentationEditorState(document, canvas) { Layer = AnnotationLayerType.FocusLearning };
        var blocked = editor.ValidateFocusSave();
        Assert.False(blocked.Success);
        Assert.Contains("有缺陷標注", blocked.Message);

        canvas.Defect[5] = 1;
        Assert.True(editor.ValidateFocusSave().Success);

        editor.Layer = AnnotationLayerType.Ignore;
        editor.BrushSize = 1;
        editor.PaintStamp(2, 2);
        Assert.Equal(1, canvas.Ignore[canvas.Index(2, 2)]);
        editor.Invert();
        Assert.Equal(0, canvas.Ignore[canvas.Index(2, 2)]);
        Assert.Equal(1, canvas.Ignore[canvas.Index(0, 0)]);
        editor.Morphology(0, 1, StructuringElementShape.Square);
        Assert.True(canvas.HasAny(canvas.Ignore));
    }

    [Fact]
    public void SaveTestResultAsLabel_IsHonestlyUnavailable()
    {
        var result = SaveTestResultAsLabel.Execute();
        Assert.False(result.Applied);
        Assert.Equal(SaveTestResultStatus.NotAvailableUntilInference, result.Status);
        Assert.Contains("第 7 階段", result.Message);
    }

    private static void AssertRoundTripBytes(int width, int height, byte[] data)
    {
        var encoded = MaskRleCodec.EncodeBytes(width, height, data);
        var decoded = MaskRleCodec.DecodeBytes(encoded, out var w, out var h);
        Assert.Equal(width, w);
        Assert.Equal(height, h);
        Assert.Equal(data, decoded);
    }
}
