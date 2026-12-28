namespace VzAiStudio.Core.Decision;

/// <summary>規則群組的布林邏輯。And 代表全部子節點成立，Or 代表任一子節點成立。</summary>
public enum FilterRuleLogic
{
    /// <summary>且：所有子節點都必須成立。</summary>
    And = 0,

    /// <summary>或：任一子節點成立即可。</summary>
    Or = 1
}

/// <summary>規則節點種類，供 JSON 判別與求值分流。</summary>
public enum FilterRuleNodeKind
{
    /// <summary>可無限巢狀的 AND／OR 群組。</summary>
    Group = 0,

    /// <summary>單一欄位比較條件。</summary>
    Condition = 1
}

/// <summary>
/// 過濾與綜合判定可使用的欄位。
/// 區域層級欄位描述單一缺陷；RegionCount／TotalArea 描述整張圖（或目前區域集合）的彙總。
/// </summary>
public enum FilterRuleField
{
    /// <summary>類別名稱。</summary>
    ClassName = 0,

    /// <summary>類別編號。</summary>
    ClassId = 1,

    /// <summary>單一區域面積（像素）。</summary>
    Area = 2,

    /// <summary>單一區域分數／信心。</summary>
    Score = 3,

    /// <summary>外接框寬度。</summary>
    Width = 4,

    /// <summary>外接框高度。</summary>
    Height = 5,

    /// <summary>短邊（寬高較小者）。</summary>
    ShortSide = 6,

    /// <summary>長邊（寬高較大者）。</summary>
    LongSide = 7,

    /// <summary>長寬比（長邊／短邊）。短邊為 0 時視為 0。</summary>
    AspectRatio = 8,

    /// <summary>區域數量（整圖或目前集合）。</summary>
    RegionCount = 9,

    /// <summary>區域總面積（整圖或目前集合）。</summary>
    TotalArea = 10
}

/// <summary>比較運算子。Between 為閉區間；In 為集合包含。</summary>
public enum FilterRuleOperator
{
    /// <summary>等於（==）。</summary>
    Equal = 0,

    /// <summary>不等於（!=）。</summary>
    NotEqual = 1,

    /// <summary>大於（&gt;）。</summary>
    GreaterThan = 2,

    /// <summary>大於等於（&gt;=）。</summary>
    GreaterOrEqual = 3,

    /// <summary>小於（&lt;）。</summary>
    LessThan = 4,

    /// <summary>小於等於（&lt;=）。</summary>
    LessOrEqual = 5,

    /// <summary>介於閉區間 [Min, Max]。</summary>
    Between = 6,

    /// <summary>屬於給定集合。</summary>
    In = 7
}

/// <summary>求值模式：區域過濾或整圖綜合判定。</summary>
public enum BooleanRuleEvaluationMode
{
    /// <summary>對單一區域求值，決定該區域是否保留。</summary>
    RegionFilter = 0,

    /// <summary>對整張圖求值，產出 OK／NG。</summary>
    ComprehensiveDecision = 1
}
