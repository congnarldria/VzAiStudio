using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.Tests;

public sealed class ViewSplitMergeMaskFilterTests
{
    [Fact]
    public void GridSplit_PositiveAndNegativeGap_KeepsPositiveSize()
    {
        var source = new ViewItem { Cx = 50, Cy = 50, Width = 100, Height = 80, AngleDeg = 0 };
        var spaced = ViewGridSplitMerge.Split(source, 2, 2, gapX: 4, gapY: 4, "g1");
        Assert.Equal(4, spaced.Count);
        Assert.All(spaced, v => Assert.True(v.Width > 0 && v.Height > 0));
        Assert.All(spaced, v => Assert.Equal("g1", v.TransformGroupId));

        var overlap = ViewGridSplitMerge.Split(source, 2, 1, gapX: -10, gapY: 0, "g2");
        Assert.Equal(2, overlap.Count);
        Assert.True(overlap[0].Width > 50);

        var bad = Assert.Throws<StudioException>(() => ViewGridSplitMerge.Split(source, 0, 1, 0, 0, "g"));
        Assert.Contains("大於或等於 1", bad.Message);
        var tooMuchGap = Assert.Throws<StudioException>(() => ViewGridSplitMerge.Split(source, 2, 1, 200, 0, "g"));
        Assert.Contains("大於 0", tooMuchGap.Message);
    }

    [Fact]
    public void Merge_UsesBoundingBoxOfAllCorners()
    {
        var a = new ViewItem { Cx = 10, Cy = 10, Width = 10, Height = 10 };
        var b = new ViewItem { Cx = 30, Cy = 20, Width = 10, Height = 10 };
        var merged = ViewGridSplitMerge.Merge([a, b], "mg");
        Assert.Equal(ViewSourceKind.Merged, merged.Source);
        Assert.True(merged.Width >= 30);
        Assert.True(merged.Height >= 20);

        var one = Assert.Throws<StudioException>(() => ViewGridSplitMerge.Merge([a], "mg"));
        Assert.Contains("2 個", one.Message);
    }

    [Fact]
    public void AutoMask_WithoutUpstream_IsHonest_AndInvertWorks()
    {
        var fail = ViewMaskEngine.TryBuildAutoMasks("img", null, false, 100, 80, out var empty);
        Assert.False(fail.Success);
        Assert.Equal(ViewMaskEngine.NoUpstreamMessage, fail.Message);
        Assert.Empty(empty);

        var ok = ViewMaskEngine.TryBuildAutoMasks("img",
        [
            new UpstreamResultRegion
            {
                ImageId = "img",
                ClassName = "刮傷",
                Points = [new(10, 10), new(30, 10), new(30, 30), new(10, 30)]
            }
        ], false, 100, 80, out var masks);
        Assert.True(ok.Success);
        Assert.Single(masks);
        Assert.True(ViewMaskEngine.IsEffectivePoint(20, 20, masks, invertMask: false));
        Assert.False(ViewMaskEngine.IsEffectivePoint(20, 20, masks, invertMask: true));
        Assert.True(ViewMaskEngine.IsEffectivePoint(90, 70, masks, invertMask: true));

        var full = ViewMaskEngine.TryBuildAutoMasks("img", null, true, 100, 80, out var fullMasks);
        Assert.True(full.Success);
        Assert.Single(fullMasks);
    }

    [Fact]
    public void Filter_DefaultKeepsNgAndUnknown_OkRequiresCheckbox()
    {
        var settings = new ViewFilterSettings();
        Assert.True(ViewFilterEngine.ShouldKeep(new ViewFilterSource { Judgment = JudgmentStatus.Unknown }, settings));
        Assert.True(ViewFilterEngine.ShouldKeep(new ViewFilterSource { Judgment = JudgmentStatus.Ng, NgClassIds = ["scratch"] }, settings));
        Assert.False(ViewFilterEngine.ShouldKeep(new ViewFilterSource { Judgment = JudgmentStatus.Ok }, settings));

        settings.KeepOk = true;
        Assert.True(ViewFilterEngine.ShouldKeep(new ViewFilterSource { Judgment = JudgmentStatus.Ok }, settings));

        settings.KeepAllNg = false;
        settings.KeepNgClassIds = ["scratch"];
        Assert.True(ViewFilterEngine.ShouldKeep(new ViewFilterSource { Judgment = JudgmentStatus.Ng, NgClassIds = ["scratch"] }, settings));
        Assert.False(ViewFilterEngine.ShouldKeep(new ViewFilterSource { Judgment = JudgmentStatus.Ng, NgClassIds = ["dent"] }, settings));
    }
}
