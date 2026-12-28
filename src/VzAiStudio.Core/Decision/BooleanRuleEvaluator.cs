using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.Decision;

/// <summary>
/// 布林規則求值器。
/// 區域層級過濾：逐一判斷每個缺陷是否保留。
/// 整圖綜合判定：以區域集合與彙總欄位決定 OK／NG；區域欄位採「存在任一區域符合」語意。
/// </summary>
public static class BooleanRuleEvaluator
{
    /// <summary>
    /// 區域層級過濾。規則樹為 null 時保留全部區域。
    /// </summary>
    public static RegionFilterResult FilterRegions(FilterRuleNode? tree, IReadOnlyList<FilterRegionSample> regions)
    {
        ArgumentNullException.ThrowIfNull(regions);
        tree?.Validate();

        var image = FilterImageSample.FromRegions(regions);
        var result = new RegionFilterResult();
        foreach (var region in image.Regions)
        {
            if (tree is null)
            {
                result.Kept.Add(region);
                continue;
            }

            var eval = EvaluateRegion(tree, region, image);
            if (eval.Matched)
            {
                result.Kept.Add(region);
                result.HitRuleIdsByRegion[region.Id] = eval.HitRuleIds;
            }
            else
            {
                result.Rejected.Add(region);
            }
        }

        result.Message = tree is null
            ? $"未設定區域過濾規則，保留全部 {result.Kept.Count} 個區域。"
            : $"區域過濾完成：保留 {result.Kept.Count} 個、濾除 {result.Rejected.Count} 個。";
        return result;
    }

    /// <summary>對單一區域求值。</summary>
    public static BooleanRuleEvaluationResult EvaluateRegion(
        FilterRuleNode tree,
        FilterRegionSample region,
        FilterImageSample? image = null)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(region);
        tree.Validate();
        image ??= FilterImageSample.FromRegions([region]);
        var hits = new HitCollector();
        bool matched = EvaluateNode(tree, BooleanRuleEvaluationMode.RegionFilter, region, image, hits);
        return new BooleanRuleEvaluationResult
        {
            Matched = matched,
            Mode = BooleanRuleEvaluationMode.RegionFilter,
            HitRuleIds = hits.Ids,
            HitRuleNames = hits.Names,
            Message = matched ? "此區域符合過濾規則，予以保留。" : "此區域不符合過濾規則，予以濾除。"
        };
    }

    /// <summary>
    /// 整圖綜合判定。規則樹成立視為 NG；未設定規則時，只要還有區域就判 NG，否則 OK。
    /// </summary>
    public static ComprehensiveDecisionResult EvaluateComprehensive(
        FilterRuleNode? tree,
        FilterImageSample image)
    {
        ArgumentNullException.ThrowIfNull(image);
        image.Regions ??= new List<FilterRegionSample>();
        tree?.Validate();

        if (tree is null)
        {
            bool ng = image.Regions.Count > 0;
            return new ComprehensiveDecisionResult
            {
                IsNg = ng,
                Regions = image.Regions.Select(r => r.Clone()).ToList(),
                Message = ng
                    ? $"未設定綜合判定規則，因仍有 {image.Regions.Count} 個區域，判定為 NG。"
                    : "未設定綜合判定規則，且沒有缺陷區域，判定為 OK。"
            };
        }

        var hits = new HitCollector();
        bool matched = EvaluateNode(tree, BooleanRuleEvaluationMode.ComprehensiveDecision, region: null, image, hits);
        return new ComprehensiveDecisionResult
        {
            IsNg = matched,
            HitRuleIds = hits.Ids,
            HitRuleNames = hits.Names,
            Regions = image.Regions.Select(r => r.Clone()).ToList(),
            Message = matched
                ? $"綜合判定規則成立，判定為 NG。命中 {hits.Ids.Count} 條規則。"
                : "綜合判定規則不成立，判定為 OK。"
        };
    }

    /// <summary>先做區域過濾，再以保留區域做綜合判定。</summary>
    public static ComprehensiveDecisionResult FilterThenDecide(
        FilterRuleNode? regionFilter,
        FilterRuleNode? comprehensive,
        IReadOnlyList<FilterRegionSample> regions,
        int imageWidth = 0,
        int imageHeight = 0)
    {
        var filtered = FilterRegions(regionFilter, regions);
        var image = FilterImageSample.FromRegions(filtered.Kept, imageWidth, imageHeight);
        var decision = EvaluateComprehensive(comprehensive, image);
        decision.Message = filtered.Message + " " + decision.Message;
        return decision;
    }

    private static bool EvaluateNode(
        FilterRuleNode node,
        BooleanRuleEvaluationMode mode,
        FilterRegionSample? region,
        FilterImageSample image,
        HitCollector hits)
    {
        switch (node)
        {
            case FilterRuleGroup group:
                return EvaluateGroup(group, mode, region, image, hits);
            case FilterRuleCondition condition:
                return EvaluateCondition(condition, mode, region, image, hits);
            default:
                throw new StudioException("無法辨識的規則節點型別。");
        }
    }

    private static bool EvaluateGroup(
        FilterRuleGroup group,
        BooleanRuleEvaluationMode mode,
        FilterRegionSample? region,
        FilterImageSample image,
        HitCollector hits)
    {
        if (group.Children.Count == 0)
            throw new StudioException($"規則群組「{group.DisplayName()}」沒有子節點，無法求值。");

        if (group.Logic == FilterRuleLogic.And)
        {
            var nested = new HitCollector();
            foreach (var child in group.Children)
            {
                if (!EvaluateNode(child, mode, region, image, nested))
                    return false;
            }

            hits.Merge(nested);
            hits.Add(group.Id, group.DisplayName());
            return true;
        }

        foreach (var child in group.Children)
        {
            var nested = new HitCollector();
            if (EvaluateNode(child, mode, region, image, nested))
            {
                hits.Merge(nested);
                hits.Add(group.Id, group.DisplayName());
                return true;
            }
        }

        return false;
    }

    private static bool EvaluateCondition(
        FilterRuleCondition condition,
        BooleanRuleEvaluationMode mode,
        FilterRegionSample? region,
        FilterImageSample image,
        HitCollector hits)
    {
        condition.Validate();
        bool matched;
        if (IsAggregateField(condition.Field))
        {
            matched = CompareNumber(ReadAggregate(condition.Field, image), condition);
        }
        else if (mode == BooleanRuleEvaluationMode.RegionFilter)
        {
            if (region is null)
                throw new StudioException("區域過濾缺少目前區域樣本。");
            matched = CompareRegionField(condition, region);
        }
        else
        {
            // 綜合判定時，區域欄位只要任一區域符合即成立。
            matched = image.Regions.Any(r => CompareRegionField(condition, r));
        }

        if (matched)
            hits.Add(condition.Id, condition.DisplayName());
        return matched;
    }

    private static bool IsAggregateField(FilterRuleField field) =>
        field is FilterRuleField.RegionCount or FilterRuleField.TotalArea;

    private static double ReadAggregate(FilterRuleField field, FilterImageSample image) => field switch
    {
        FilterRuleField.RegionCount => image.RegionCount,
        FilterRuleField.TotalArea => image.TotalArea,
        _ => throw new StudioException($"欄位 {field} 不是整圖彙總欄位。")
    };

    private static bool CompareRegionField(FilterRuleCondition condition, FilterRegionSample region)
    {
        if (condition.Field == FilterRuleField.ClassName)
            return CompareText(region.ClassName, condition);

        double value = condition.Field switch
        {
            FilterRuleField.ClassId => region.ClassId,
            FilterRuleField.Area => region.Area,
            FilterRuleField.Score => region.Score,
            FilterRuleField.Width => region.Width,
            FilterRuleField.Height => region.Height,
            FilterRuleField.ShortSide => region.ShortSide,
            FilterRuleField.LongSide => region.LongSide,
            FilterRuleField.AspectRatio => region.AspectRatio,
            _ => throw new StudioException($"區域求值不支援欄位 {condition.Field}。")
        };
        return CompareNumber(value, condition);
    }

    private static bool CompareText(string actual, FilterRuleCondition condition)
    {
        actual ??= "";
        return condition.Operator switch
        {
            FilterRuleOperator.Equal => string.Equals(actual, condition.StringValue, StringComparison.OrdinalIgnoreCase),
            FilterRuleOperator.NotEqual => !string.Equals(actual, condition.StringValue, StringComparison.OrdinalIgnoreCase),
            FilterRuleOperator.In => (condition.StringList ?? []).Any(v =>
                string.Equals(actual, v, StringComparison.OrdinalIgnoreCase)),
            _ => throw new StudioException($"欄位 ClassName 不支援運算子 {condition.Operator}。")
        };
    }

    private static bool CompareNumber(double actual, FilterRuleCondition condition)
    {
        const double eps = 1e-9;
        return condition.Operator switch
        {
            FilterRuleOperator.Equal => Math.Abs(actual - RequireNumber(condition)) <= eps,
            FilterRuleOperator.NotEqual => Math.Abs(actual - RequireNumber(condition)) > eps,
            FilterRuleOperator.GreaterThan => actual > RequireNumber(condition),
            FilterRuleOperator.GreaterOrEqual => actual + eps >= RequireNumber(condition),
            FilterRuleOperator.LessThan => actual < RequireNumber(condition),
            FilterRuleOperator.LessOrEqual => actual <= RequireNumber(condition) + eps,
            FilterRuleOperator.Between => actual + eps >= condition.NumberValue && actual <= condition.NumberValueMax + eps,
            FilterRuleOperator.In => (condition.NumberList ?? []).Any(v => Math.Abs(actual - v) <= eps),
            _ => throw new StudioException($"無法辨識的比較運算子：{condition.Operator}。")
        };
    }

    private static double RequireNumber(FilterRuleCondition condition)
    {
        if (condition.NumberValue is null)
            throw new StudioException($"條件「{condition.DisplayName()}」缺少數值比較值。");
        return condition.NumberValue.Value;
    }

    private sealed class HitCollector
    {
        public List<string> Ids { get; } = new();
        public List<string> Names { get; } = new();

        public void Add(string id, string name)
        {
            if (Ids.Contains(id, StringComparer.Ordinal))
                return;
            Ids.Add(id);
            Names.Add(name);
        }

        public void Merge(HitCollector other)
        {
            for (int i = 0; i < other.Ids.Count; i++)
                Add(other.Ids[i], other.Names[i]);
        }
    }
}
