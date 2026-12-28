using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.Decision;

/// <summary>
/// 產線用流暢建構 API。可直接以程式碼串接 And(...)／Or(...) 與各欄位比較。
/// </summary>
public static class FilterRule
{
    /// <summary>建立 AND 群組。</summary>
    public static FilterRuleGroup And(params FilterRuleNode[] children) =>
        CreateGroup(FilterRuleLogic.And, children);

    /// <summary>建立 OR 群組。</summary>
    public static FilterRuleGroup Or(params FilterRuleNode[] children) =>
        CreateGroup(FilterRuleLogic.Or, children);

    /// <summary>ClassName 欄位建構器。</summary>
    public static FilterRuleFieldBuilder ClassName { get; } = new(FilterRuleField.ClassName);

    /// <summary>ClassId 欄位建構器。</summary>
    public static FilterRuleFieldBuilder ClassId { get; } = new(FilterRuleField.ClassId);

    /// <summary>Area 欄位建構器。</summary>
    public static FilterRuleFieldBuilder Area { get; } = new(FilterRuleField.Area);

    /// <summary>Score 欄位建構器。</summary>
    public static FilterRuleFieldBuilder Score { get; } = new(FilterRuleField.Score);

    /// <summary>Width 欄位建構器。</summary>
    public static FilterRuleFieldBuilder Width { get; } = new(FilterRuleField.Width);

    /// <summary>Height 欄位建構器。</summary>
    public static FilterRuleFieldBuilder Height { get; } = new(FilterRuleField.Height);

    /// <summary>ShortSide 欄位建構器。</summary>
    public static FilterRuleFieldBuilder ShortSide { get; } = new(FilterRuleField.ShortSide);

    /// <summary>LongSide 欄位建構器。</summary>
    public static FilterRuleFieldBuilder LongSide { get; } = new(FilterRuleField.LongSide);

    /// <summary>AspectRatio 欄位建構器。</summary>
    public static FilterRuleFieldBuilder AspectRatio { get; } = new(FilterRuleField.AspectRatio);

    /// <summary>RegionCount 欄位建構器。</summary>
    public static FilterRuleFieldBuilder RegionCount { get; } = new(FilterRuleField.RegionCount);

    /// <summary>TotalArea 欄位建構器。</summary>
    public static FilterRuleFieldBuilder TotalArea { get; } = new(FilterRuleField.TotalArea);

    /// <summary>依欄位取得建構器。</summary>
    public static FilterRuleFieldBuilder Field(FilterRuleField field) => new(field);

    private static FilterRuleGroup CreateGroup(FilterRuleLogic logic, FilterRuleNode[]? children)
    {
        var group = new FilterRuleGroup { Logic = logic };
        if (children is null)
            return group;
        foreach (var child in children)
        {
            if (child is null)
                throw new StudioException("規則群組不可加入空白子節點。");
            group.Children.Add(child);
        }

        return group;
    }
}

/// <summary>單一欄位的比較建構器。</summary>
public sealed class FilterRuleFieldBuilder
{
    private readonly FilterRuleField _field;

    internal FilterRuleFieldBuilder(FilterRuleField field) => _field = field;

    /// <summary>等於。</summary>
    public FilterRuleCondition Eq(string value) => Text(FilterRuleOperator.Equal, value);

    /// <summary>等於。</summary>
    public FilterRuleCondition Eq(double value) => Number(FilterRuleOperator.Equal, value);

    /// <summary>不等於。</summary>
    public FilterRuleCondition NotEq(string value) => Text(FilterRuleOperator.NotEqual, value);

    /// <summary>不等於。</summary>
    public FilterRuleCondition NotEq(double value) => Number(FilterRuleOperator.NotEqual, value);

    /// <summary>大於。</summary>
    public FilterRuleCondition GreaterThan(double value) => Number(FilterRuleOperator.GreaterThan, value);

    /// <summary>大於等於。</summary>
    public FilterRuleCondition GreaterOrEqual(double value) => Number(FilterRuleOperator.GreaterOrEqual, value);

    /// <summary>小於。</summary>
    public FilterRuleCondition LessThan(double value) => Number(FilterRuleOperator.LessThan, value);

    /// <summary>小於等於。</summary>
    public FilterRuleCondition LessOrEqual(double value) => Number(FilterRuleOperator.LessOrEqual, value);

    /// <summary>閉區間 Between。</summary>
    public FilterRuleCondition Between(double min, double max)
    {
        var node = Number(FilterRuleOperator.Between, min);
        node.NumberValueMax = max;
        node.Validate();
        return node;
    }

    /// <summary>字串集合 In。</summary>
    public FilterRuleCondition In(params string[] values)
    {
        if (_field != FilterRuleField.ClassName)
            throw new StudioException($"欄位 {_field} 的 In 請改用數值集合。");
        if (values is null || values.Length == 0)
            throw new StudioException("In 運算必須提供至少一個字串值。");
        var node = new FilterRuleCondition
        {
            Field = _field,
            Operator = FilterRuleOperator.In,
            StringList = values.ToList()
        };
        node.Validate();
        return node;
    }

    /// <summary>數值集合 In。</summary>
    public FilterRuleCondition In(params double[] values)
    {
        if (_field == FilterRuleField.ClassName)
            throw new StudioException("欄位 ClassName 的 In 請改用字串集合。");
        if (values is null || values.Length == 0)
            throw new StudioException("In 運算必須提供至少一個數值。");
        var node = new FilterRuleCondition
        {
            Field = _field,
            Operator = FilterRuleOperator.In,
            NumberList = values.ToList()
        };
        node.Validate();
        return node;
    }

    private FilterRuleCondition Text(FilterRuleOperator op, string value)
    {
        if (_field != FilterRuleField.ClassName)
            throw new StudioException($"欄位 {_field} 請使用數值比較。");
        var node = new FilterRuleCondition
        {
            Field = _field,
            Operator = op,
            StringValue = value
        };
        node.Validate();
        return node;
    }

    private FilterRuleCondition Number(FilterRuleOperator op, double value)
    {
        if (_field == FilterRuleField.ClassName)
            throw new StudioException("欄位 ClassName 請使用字串比較。");
        var node = new FilterRuleCondition
        {
            Field = _field,
            Operator = op,
            NumberValue = value
        };
        if (op != FilterRuleOperator.Between)
            node.Validate();
        return node;
    }
}
