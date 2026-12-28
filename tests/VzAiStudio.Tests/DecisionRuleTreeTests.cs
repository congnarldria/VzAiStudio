using VzAiStudio.Core.Decision;
using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Tests;

/// <summary>無限層級 AND／OR 規則樹、流暢 API 與 JSON 往返。</summary>
public sealed class DecisionRuleTreeTests
{
    [Fact]
    public void NestedAndOrTree_RegionFilter_AndComprehensiveDecision()
    {
        var tree = FilterRule.And(
            FilterRule.ClassName.In("刮痕", "髒污"),
            FilterRule.Or(
                FilterRule.Area.GreaterThan(20),
                FilterRule.And(
                    FilterRule.Score.GreaterOrEqual(0.8),
                    FilterRule.AspectRatio.Between(1.0, 4.0))),
            FilterRule.ShortSide.GreaterOrEqual(2));

        var keep = new FilterRegionSample
        {
            Id = "r1",
            ClassName = "刮痕",
            ClassId = 1,
            Area = 36,
            Score = 0.91,
            Width = 9,
            Height = 4
        };
        var dropClass = keep.Clone();
        dropClass.Id = "r2";
        dropClass.ClassName = "背景紋";
        var dropSmall = keep.Clone();
        dropSmall.Id = "r3";
        dropSmall.Area = 8;
        dropSmall.Score = 0.4;
        dropSmall.Width = 2;
        dropSmall.Height = 2;

        var filtered = BooleanRuleEvaluator.FilterRegions(tree, [keep, dropClass, dropSmall]);
        Assert.Single(filtered.Kept);
        Assert.Equal("r1", filtered.Kept[0].Id);
        Assert.Equal(2, filtered.Rejected.Count);
        Assert.Contains("保留 1 個", filtered.Message);

        var image = FilterImageSample.FromRegions(filtered.Kept, 64, 64);
        var decisionTree = FilterRule.And(
            FilterRule.RegionCount.GreaterOrEqual(1),
            FilterRule.TotalArea.GreaterThan(10),
            FilterRule.ClassName.Eq("刮痕"));
        var decision = BooleanRuleEvaluator.EvaluateComprehensive(decisionTree, image);
        Assert.True(decision.IsNg);
        Assert.Equal("NG", decision.Verdict);
        Assert.NotEmpty(decision.HitRuleIds);

        var ok = BooleanRuleEvaluator.EvaluateComprehensive(
            FilterRule.RegionCount.GreaterThan(5),
            image);
        Assert.False(ok.IsNg);
        Assert.Equal("OK", ok.Verdict);
    }

    [Fact]
    public void JsonRoundTrip_PreservesInfiniteNesting_AndOperatorSymbols()
    {
        FilterRuleNode tree = FilterRule.And(
            FilterRule.ClassId.Eq(2),
            FilterRule.Or(
                FilterRule.Width.GreaterThan(3),
                FilterRule.Height.LessOrEqual(10),
                FilterRule.And(
                    FilterRule.LongSide.GreaterOrEqual(8),
                    FilterRule.Score.NotEq(0),
                    FilterRule.Area.In(12, 24, 36))));

        string json = FilterRuleJson.Serialize(tree);
        Assert.Contains("\"kind\": \"group\"", json);
        Assert.Contains("==", json);
        Assert.Contains("Between", FilterRuleJson.Serialize(FilterRule.Area.Between(1, 9)));

        var restored = FilterRuleJson.Deserialize(json);
        var group = Assert.IsType<FilterRuleGroup>(restored);
        Assert.Equal(FilterRuleLogic.And, group.Logic);
        Assert.Equal(2, group.Children.Count);
        var or = Assert.IsType<FilterRuleGroup>(group.Children[1]);
        Assert.Equal(FilterRuleLogic.Or, or.Logic);
        Assert.Equal(3, or.Children.Count);

        var sample = new FilterRegionSample
        {
            ClassId = 2,
            ClassName = "缺陷",
            Area = 24,
            Score = 0.7,
            Width = 6,
            Height = 4
        };
        var before = BooleanRuleEvaluator.EvaluateRegion(tree, sample);
        var after = BooleanRuleEvaluator.EvaluateRegion(restored, sample);
        Assert.Equal(before.Matched, after.Matched);
        Assert.True(after.Matched);
    }

    [Fact]
    public void FluentApi_AndOrChaining_AndInvalidCondition_ReportsChineseError()
    {
        var group = FilterRule.And(FilterRule.Area.GreaterThan(1));
        group.And(FilterRule.Score.GreaterOrEqual(0.5));
        Assert.Equal(2, group.Children.Count);

        var ex = Assert.Throws<StudioException>(() => FilterRule.ClassName.GreaterThan(1));
        Assert.Contains("字串比較", ex.Message);

        var between = Assert.Throws<StudioException>(() => FilterRule.Area.Between(9, 1));
        Assert.Contains("下限不可大於上限", between.Message);

        Assert.False(FilterRuleJson.TryDeserialize("{", out _, out var error));
        Assert.Contains("反序列化失敗", error);
    }

    [Fact]
    public void AllComparisonOperators_WorkOnNumericFields()
    {
        var region = new FilterRegionSample { Area = 10, Score = 0.5, Width = 5, Height = 2, ClassId = 3, ClassName = "A" };
        Assert.True(BooleanRuleEvaluator.EvaluateRegion(FilterRule.Area.Eq(10), region).Matched);
        Assert.True(BooleanRuleEvaluator.EvaluateRegion(FilterRule.Area.NotEq(9), region).Matched);
        Assert.True(BooleanRuleEvaluator.EvaluateRegion(FilterRule.Area.GreaterThan(9), region).Matched);
        Assert.True(BooleanRuleEvaluator.EvaluateRegion(FilterRule.Area.GreaterOrEqual(10), region).Matched);
        Assert.True(BooleanRuleEvaluator.EvaluateRegion(FilterRule.Area.LessThan(11), region).Matched);
        Assert.True(BooleanRuleEvaluator.EvaluateRegion(FilterRule.Area.LessOrEqual(10), region).Matched);
        Assert.True(BooleanRuleEvaluator.EvaluateRegion(FilterRule.Area.Between(10, 12), region).Matched);
        Assert.True(BooleanRuleEvaluator.EvaluateRegion(FilterRule.ClassId.In(1, 3, 5), region).Matched);
        Assert.True(BooleanRuleEvaluator.EvaluateRegion(FilterRule.ClassName.NotEq("B"), region).Matched);
        Assert.False(BooleanRuleEvaluator.EvaluateRegion(FilterRule.Area.GreaterThan(10), region).Matched);
    }
}
