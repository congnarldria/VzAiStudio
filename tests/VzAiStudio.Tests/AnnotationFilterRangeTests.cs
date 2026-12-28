using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Tests;

/// <summary>
/// 標注管理「標注篩選」補齊：位置 X／Y、寬度、高度、角度、面積範圍的輸入解析與實際篩選。
/// </summary>
public sealed class AnnotationFilterRangeTests
{
    private static List<AnnotationComponentInfo> Sample()
    {
        var canvas = new MaskCanvas(100, 80);
        var clip = MaskClip.Full(100, 80);
        // 左上小塊（類別 1）
        BrushStampEngine.Stamp(canvas, AnnotationLayerType.Defect, 10, 10, 4, BrushShape.Square, 1, clip, false, null);
        // 右下大塊（類別 1）
        BrushStampEngine.Stamp(canvas, AnnotationLayerType.Defect, 75, 60, 16, BrushShape.Square, 1, clip, false, null);
        // 中間細長條（類別 2）
        for (int x = 40; x < 60; x++)
            canvas.Defect[canvas.Index(x, 40)] = 2;
        var palette = LabelPaletteService.CreateDefault();
        LabelPaletteService.Add(palette, "刮痕");
        return ConnectedComponentEngine.Extract(canvas, "img", "full", palette, includeFocus: false, includeIgnore: false);
    }

    [Fact]
    public void EmptyInput_MeansNoRestriction()
    {
        var parsed = AnnotationFilterInputParser.Parse(new AnnotationFilterInput());
        Assert.True(parsed.Success, parsed.Message);
        Assert.Equal(0, parsed.ActiveConditionCount);
        var all = Sample();
        Assert.Equal(3, all.Count);
        Assert.Equal(all.Count, AnnotationQueryEngine.Filter(all, parsed.Criteria).Count);
    }

    [Fact]
    public void AreaRange_FiltersSmallAndLargeRegions()
    {
        var all = Sample();
        var small = all.OrderBy(c => c.Area).First();
        var large = all.OrderByDescending(c => c.Area).First();
        Assert.True(large.Area > small.Area);

        var parsed = AnnotationFilterInputParser.Parse(new AnnotationFilterInput { MinArea = (small.Area + 1).ToString() });
        Assert.True(parsed.Success, parsed.Message);
        var filtered = AnnotationQueryEngine.Filter(all, parsed.Criteria);
        Assert.DoesNotContain(filtered, c => c.ComponentId == small.ComponentId);
        Assert.Contains(filtered, c => c.ComponentId == large.ComponentId);

        var upper = AnnotationFilterInputParser.Parse(new AnnotationFilterInput { MaxArea = small.Area.ToString() });
        Assert.True(upper.Success, upper.Message);
        var onlySmall = AnnotationQueryEngine.Filter(all, upper.Criteria);
        Assert.Single(onlySmall);
        Assert.Equal(small.ComponentId, onlySmall[0].ComponentId);
    }

    [Fact]
    public void PositionAndSizeRanges_AreAppliedTogether()
    {
        var all = Sample();
        var right = all.OrderByDescending(c => c.X).First();

        var parsed = AnnotationFilterInputParser.Parse(new AnnotationFilterInput
        {
            MinX = "50",
            MinY = "30",
            MinWidth = "10",
            MinHeight = "10"
        });
        Assert.True(parsed.Success, parsed.Message);
        Assert.Equal(4, parsed.ActiveConditionCount);
        var filtered = AnnotationQueryEngine.Filter(all, parsed.Criteria);
        Assert.Single(filtered);
        Assert.Equal(right.ComponentId, filtered[0].ComponentId);
    }

    [Fact]
    public void WidthRange_CanIsolateThinStripe()
    {
        var all = Sample();
        var stripe = all.Single(c => c.ClassId == 2);
        Assert.True(stripe.Height <= 2, $"細長條高度應很小，實際 {stripe.Height}");

        var parsed = AnnotationFilterInputParser.Parse(new AnnotationFilterInput { MaxHeight = "2", MinWidth = "15" });
        Assert.True(parsed.Success, parsed.Message);
        var filtered = AnnotationQueryEngine.Filter(all, parsed.Criteria);
        Assert.Single(filtered);
        Assert.Equal(stripe.ComponentId, filtered[0].ComponentId);
    }

    [Fact]
    public void AngleRange_UsesComponentAngle()
    {
        var all = Sample();
        foreach (var c in all)
        {
            var parsed = AnnotationFilterInputParser.Parse(new AnnotationFilterInput
            {
                MinAngle = c.AngleDeg.ToString(System.Globalization.CultureInfo.InvariantCulture),
                MaxAngle = c.AngleDeg.ToString(System.Globalization.CultureInfo.InvariantCulture)
            });
            Assert.True(parsed.Success, parsed.Message);
            Assert.Contains(AnnotationQueryEngine.Filter(all, parsed.Criteria), x => x.ComponentId == c.ComponentId);
        }

        var impossible = AnnotationFilterInputParser.Parse(new AnnotationFilterInput { MinAngle = "10000" });
        Assert.True(impossible.Success, impossible.Message);
        Assert.Empty(AnnotationQueryEngine.Filter(all, impossible.Criteria));
    }

    [Fact]
    public void ClassId_CombinesWithRanges()
    {
        var all = Sample();
        var parsed = AnnotationFilterInputParser.Parse(new AnnotationFilterInput { ClassIdText = "2", MinArea = "1" });
        Assert.True(parsed.Success, parsed.Message);
        Assert.Equal(2, parsed.ActiveConditionCount);
        var filtered = AnnotationQueryEngine.Filter(all, parsed.Criteria);
        Assert.All(filtered, c => Assert.Equal(2, c.ClassId));
        Assert.Single(filtered);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("300")]
    [InlineData("1.5")]
    public void InvalidClassId_IsReportedHonestly(string text)
    {
        var parsed = AnnotationFilterInputParser.Parse(new AnnotationFilterInput { ClassIdText = text });
        Assert.False(parsed.Success);
        Assert.Contains("類別 ID", parsed.Message);
    }

    [Fact]
    public void InvalidNumber_IsReportedHonestly_NotSilentlyIgnored()
    {
        var parsed = AnnotationFilterInputParser.Parse(new AnnotationFilterInput { MinWidth = "十二" });
        Assert.False(parsed.Success);
        Assert.Contains("寬度最小", parsed.Message);
        Assert.Contains("不是有效數字", parsed.Message);
    }

    [Fact]
    public void MinGreaterThanMax_IsRejected()
    {
        var parsed = AnnotationFilterInputParser.Parse(new AnnotationFilterInput { MinArea = "100", MaxArea = "10" });
        Assert.False(parsed.Success);
        Assert.Contains("面積最小值", parsed.Message);

        var angle = AnnotationFilterInputParser.Parse(new AnnotationFilterInput { MinAngle = "30", MaxAngle = "-30" });
        Assert.False(angle.Success);
        Assert.Contains("角度最小值", angle.Message);
    }

    [Fact]
    public void AreaMustBeNonNegativeInteger()
    {
        var frac = AnnotationFilterInputParser.Parse(new AnnotationFilterInput { MinArea = "3.5" });
        Assert.False(frac.Success);
        Assert.Contains("整數", frac.Message);

        var negative = AnnotationFilterInputParser.Parse(new AnnotationFilterInput { MaxArea = "-1" });
        Assert.False(negative.Success);
    }

    [Fact]
    public void FullWidthDigits_AreAccepted()
    {
        var parsed = AnnotationFilterInputParser.Parse(new AnnotationFilterInput { MinWidth = "１２．５", MaxArea = "９９９" });
        Assert.True(parsed.Success, parsed.Message);
        Assert.Equal(12.5, parsed.Criteria.MinWidth);
        Assert.Equal(999, parsed.Criteria.MaxArea);
    }

    [Fact]
    public void CollectionCondition_IsCounted()
    {
        var parsed = AnnotationFilterInputParser.Parse(new AnnotationFilterInput { Collection = AnnotationCollectionKind.Ng });
        Assert.True(parsed.Success, parsed.Message);
        Assert.Equal(1, parsed.ActiveConditionCount);
        Assert.Equal(AnnotationCollectionKind.Ng, parsed.Criteria.Collection);
    }

    [Fact]
    public void SegmentationWindow_ExposesRangeFilterInputs()
    {
        // 確認分割標注工作區的「標注管理」頁籤真的有位置、寬、高、角度、面積篩選輸入與清除按鈕。
        var xaml = File.ReadAllText(FindRepoFile(Path.Combine("src", "VzAiStudio.App", "Views", "SegmentationWorkspaceView.xaml")));
        foreach (var name in new[]
                 {
                     "FilterMinX", "FilterMaxX", "FilterMinY", "FilterMaxY",
                     "FilterMinWidth", "FilterMaxWidth", "FilterMinHeight", "FilterMaxHeight",
                     "FilterMinAngle", "FilterMaxAngle", "FilterMinArea", "FilterMaxArea",
                     "ResetAnnotationFilterCommand", "FilterSummary"
                 })
        {
            Assert.Contains(name, xaml);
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

        throw new FileNotFoundException("找不到 " + relative);
    }
}
