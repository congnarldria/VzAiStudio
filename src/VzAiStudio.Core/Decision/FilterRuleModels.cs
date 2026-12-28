using System.Text.Json.Serialization;
using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.Decision;

/// <summary>
/// 可無限巢狀的布林規則節點。實際型別為 <see cref="FilterRuleGroup"/> 或 <see cref="FilterRuleCondition"/>。
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(FilterRuleGroup), "group")]
[JsonDerivedType(typeof(FilterRuleCondition), "condition")]
public abstract class FilterRuleNode
{
    /// <summary>節點識別碼，方便產線追蹤命中規則。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>可讀名稱。空白時求值器會自動產生說明文字。</summary>
    public string Name { get; set; } = "";

    /// <summary>節點種類。</summary>
    [JsonIgnore]
    public abstract FilterRuleNodeKind NodeKind { get; }

    /// <summary>深層複製，避免產線修改設定時互相污染。</summary>
    public abstract FilterRuleNode Clone();

    /// <summary>驗證節點結構。失敗時丟出繁體中文錯誤。</summary>
    public abstract void Validate();
}

/// <summary>AND／OR 群組，子節點可再放群組，因此可無限層級延伸。</summary>
public sealed class FilterRuleGroup : FilterRuleNode
{
    /// <summary>本層邏輯。</summary>
    public FilterRuleLogic Logic { get; set; } = FilterRuleLogic.And;

    /// <summary>子節點清單。</summary>
    public List<FilterRuleNode> Children { get; set; } = new();

    /// <inheritdoc />
    [JsonIgnore]
    public override FilterRuleNodeKind NodeKind => FilterRuleNodeKind.Group;

    /// <summary>附加子節點並回傳自身，方便鏈式呼叫。</summary>
    public FilterRuleGroup Add(FilterRuleNode child)
    {
        ArgumentNullException.ThrowIfNull(child);
        Children.Add(child);
        return this;
    }

    /// <summary>以 AND 附加子節點。若本層已是 AND 則直接加入；否則包成新的 AND 群組。</summary>
    public FilterRuleGroup And(params FilterRuleNode[] nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        if (Logic == FilterRuleLogic.And)
        {
            foreach (var node in nodes)
                Add(node);
            return this;
        }

        var wrap = FilterRule.And(this);
        foreach (var node in nodes)
            wrap.Add(node);
        return wrap;
    }

    /// <summary>以 OR 附加子節點。若本層已是 OR 則直接加入；否則包成新的 OR 群組。</summary>
    public FilterRuleGroup Or(params FilterRuleNode[] nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        if (Logic == FilterRuleLogic.Or)
        {
            foreach (var node in nodes)
                Add(node);
            return this;
        }

        var wrap = FilterRule.Or(this);
        foreach (var node in nodes)
            wrap.Add(node);
        return wrap;
    }

    /// <inheritdoc />
    public override FilterRuleNode Clone() => new FilterRuleGroup
    {
        Id = Id,
        Name = Name,
        Logic = Logic,
        Children = Children.Select(c => c.Clone()).ToList()
    };

    /// <inheritdoc />
    public override void Validate()
    {
        Children ??= new List<FilterRuleNode>();
        if (Children.Count == 0)
            throw new StudioException($"規則群組「{DisplayName()}」至少需要一個子節點。");
        foreach (var child in Children)
        {
            if (child is null)
                throw new StudioException($"規則群組「{DisplayName()}」含有空白子節點。");
            child.Validate();
        }
    }

    internal string DisplayName() => string.IsNullOrWhiteSpace(Name) ? (Logic == FilterRuleLogic.And ? "且群組" : "或群組") : Name;
}

/// <summary>單一欄位比較條件。</summary>
public sealed class FilterRuleCondition : FilterRuleNode
{
    /// <summary>要比對的欄位。</summary>
    public FilterRuleField Field { get; set; } = FilterRuleField.Area;

    /// <summary>比較運算子。</summary>
    public FilterRuleOperator Operator { get; set; } = FilterRuleOperator.GreaterOrEqual;

    /// <summary>數值比較的主值；Between 時為下限。</summary>
    public double? NumberValue { get; set; }

    /// <summary>Between 的上限。</summary>
    public double? NumberValueMax { get; set; }

    /// <summary>字串比較的主值（主要用於 ClassName）。</summary>
    public string? StringValue { get; set; }

    /// <summary>In 運算的字串集合。</summary>
    public List<string>? StringList { get; set; }

    /// <summary>In 運算的數值集合。</summary>
    public List<double>? NumberList { get; set; }

    /// <inheritdoc />
    [JsonIgnore]
    public override FilterRuleNodeKind NodeKind => FilterRuleNodeKind.Condition;

    /// <inheritdoc />
    public override FilterRuleNode Clone() => new FilterRuleCondition
    {
        Id = Id,
        Name = Name,
        Field = Field,
        Operator = Operator,
        NumberValue = NumberValue,
        NumberValueMax = NumberValueMax,
        StringValue = StringValue,
        StringList = StringList?.ToList(),
        NumberList = NumberList?.ToList()
    };

    /// <inheritdoc />
    public override void Validate()
    {
        bool textual = Field == FilterRuleField.ClassName;
        switch (Operator)
        {
            case FilterRuleOperator.Between:
                if (textual)
                    throw new StudioException($"條件「{DisplayName()}」的欄位 ClassName 不支援 Between。");
                if (NumberValue is null || NumberValueMax is null)
                    throw new StudioException($"條件「{DisplayName()}」的 Between 必須同時提供下限與上限。");
                if (NumberValue > NumberValueMax)
                    throw new StudioException($"條件「{DisplayName()}」的 Between 下限不可大於上限。");
                break;
            case FilterRuleOperator.In:
                if (textual)
                {
                    if (StringList is null || StringList.Count == 0)
                        throw new StudioException($"條件「{DisplayName()}」的 In 必須提供至少一個字串值。");
                }
                else if (NumberList is null || NumberList.Count == 0)
                {
                    throw new StudioException($"條件「{DisplayName()}」的 In 必須提供至少一個數值。");
                }

                break;
            default:
                if (textual)
                {
                    if (Operator is not (FilterRuleOperator.Equal or FilterRuleOperator.NotEqual))
                        throw new StudioException($"條件「{DisplayName()}」的欄位 ClassName 只支援 ==、!= 與 In。");
                    if (string.IsNullOrWhiteSpace(StringValue))
                        throw new StudioException($"條件「{DisplayName()}」缺少 ClassName 比較字串。");
                }
                else if (NumberValue is null)
                {
                    throw new StudioException($"條件「{DisplayName()}」缺少數值比較值。");
                }

                break;
        }
    }

    internal string DisplayName()
    {
        if (!string.IsNullOrWhiteSpace(Name))
            return Name;
        return $"{Field} {OperatorToSymbol(Operator)}";
    }

    internal static string OperatorToSymbol(FilterRuleOperator op) => op switch
    {
        FilterRuleOperator.Equal => "==",
        FilterRuleOperator.NotEqual => "!=",
        FilterRuleOperator.GreaterThan => ">",
        FilterRuleOperator.GreaterOrEqual => ">=",
        FilterRuleOperator.LessThan => "<",
        FilterRuleOperator.LessOrEqual => "<=",
        FilterRuleOperator.Between => "Between",
        FilterRuleOperator.In => "In",
        _ => op.ToString()
    };
}

/// <summary>單一缺陷區域的求值樣本。座標可為小圖或原圖，由呼叫端決定。</summary>
public sealed class FilterRegionSample
{
    /// <summary>區域識別碼。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>類別名稱。</summary>
    public string ClassName { get; set; } = "";

    /// <summary>類別編號。</summary>
    public int ClassId { get; set; }

    /// <summary>面積（像素）。</summary>
    public double Area { get; set; }

    /// <summary>分數／信心，範圍通常為 0～1。</summary>
    public double Score { get; set; }

    /// <summary>外接框寬。</summary>
    public double Width { get; set; }

    /// <summary>外接框高。</summary>
    public double Height { get; set; }

    /// <summary>外接框左上 X。</summary>
    public double X { get; set; }

    /// <summary>外接框左上 Y。</summary>
    public double Y { get; set; }

    /// <summary>中心 X。</summary>
    public double CenterX { get; set; }

    /// <summary>中心 Y。</summary>
    public double CenterY { get; set; }

    /// <summary>短邊。</summary>
    public double ShortSide => Math.Min(Width, Height);

    /// <summary>長邊。</summary>
    public double LongSide => Math.Max(Width, Height);

    /// <summary>長寬比（長邊／短邊）。</summary>
    public double AspectRatio
    {
        get
        {
            double shortSide = ShortSide;
            return shortSide <= 1e-12 ? 0 : LongSide / shortSide;
        }
    }

    /// <summary>可選輪廓點，供後續顯示或座標反算。</summary>
    public List<FilterPoint> Contour { get; set; } = new();

    /// <summary>深層複製。</summary>
    public FilterRegionSample Clone() => new()
    {
        Id = Id,
        ClassName = ClassName,
        ClassId = ClassId,
        Area = Area,
        Score = Score,
        Width = Width,
        Height = Height,
        X = X,
        Y = Y,
        CenterX = CenterX,
        CenterY = CenterY,
        Contour = Contour.ToList()
    };
}

/// <summary>二維點。</summary>
public readonly record struct FilterPoint(double X, double Y);

/// <summary>整圖求值樣本，包含全部區域與彙總欄位。</summary>
public sealed class FilterImageSample
{
    /// <summary>影像寬。</summary>
    public int Width { get; set; }

    /// <summary>影像高。</summary>
    public int Height { get; set; }

    /// <summary>區域清單。</summary>
    public List<FilterRegionSample> Regions { get; set; } = new();

    /// <summary>區域數量。</summary>
    public int RegionCount => Regions.Count;

    /// <summary>區域總面積。</summary>
    public double TotalArea => Regions.Sum(r => r.Area);

    /// <summary>由區域清單建立整圖樣本，並補齊寬高與中心點。</summary>
    public static FilterImageSample FromRegions(IEnumerable<FilterRegionSample> regions, int width = 0, int height = 0)
    {
        ArgumentNullException.ThrowIfNull(regions);
        var list = regions.Select(r => r.Clone()).ToList();
        foreach (var region in list)
        {
            if (region.CenterX == 0 && region.CenterY == 0 && (region.Width > 0 || region.Height > 0))
            {
                region.CenterX = region.X + region.Width / 2.0;
                region.CenterY = region.Y + region.Height / 2.0;
            }
        }

        return new FilterImageSample
        {
            Width = width,
            Height = height,
            Regions = list
        };
    }
}

/// <summary>單一節點或整棵樹的求值結果。</summary>
public sealed class BooleanRuleEvaluationResult
{
    /// <summary>是否成立。</summary>
    public bool Matched { get; set; }

    /// <summary>求值模式。</summary>
    public BooleanRuleEvaluationMode Mode { get; set; }

    /// <summary>命中的規則識別碼（含群組與條件）。</summary>
    public List<string> HitRuleIds { get; set; } = new();

    /// <summary>命中規則的可讀說明。</summary>
    public List<string> HitRuleNames { get; set; } = new();

    /// <summary>繁體中文摘要。</summary>
    public string Message { get; set; } = "";
}

/// <summary>區域過濾結果。</summary>
public sealed class RegionFilterResult
{
    /// <summary>保留下來的區域。</summary>
    public List<FilterRegionSample> Kept { get; set; } = new();

    /// <summary>被濾除的區域。</summary>
    public List<FilterRegionSample> Rejected { get; set; } = new();

    /// <summary>各保留區域命中的規則識別碼。</summary>
    public Dictionary<string, List<string>> HitRuleIdsByRegion { get; set; } = new(StringComparer.Ordinal);

    /// <summary>繁體中文摘要。</summary>
    public string Message { get; set; } = "";
}

/// <summary>整圖綜合判定結果。</summary>
public sealed class ComprehensiveDecisionResult
{
    /// <summary>true 代表 NG。</summary>
    public bool IsNg { get; set; }

    /// <summary>OK 或 NG。</summary>
    public string Verdict => IsNg ? "NG" : "OK";

    /// <summary>命中規則識別碼。</summary>
    public List<string> HitRuleIds { get; set; } = new();

    /// <summary>命中規則名稱。</summary>
    public List<string> HitRuleNames { get; set; } = new();

    /// <summary>參與判定的區域（通常是過濾後結果）。</summary>
    public List<FilterRegionSample> Regions { get; set; } = new();

    /// <summary>繁體中文摘要。</summary>
    public string Message { get; set; } = "";
}
