namespace VzAiStudio.Core.Judgment;

/// <summary>綜合判定執行模式。條件 UI 與 C# 腳本嚴格二選一。</summary>
public enum JudgmentMode
{
    /// <summary>使用結構化條件 UI。</summary>
    UiConditions = 0,

    /// <summary>使用 C# 腳本。</summary>
    CSharpScript = 1
}

/// <summary>條件之間或屬性之間的邏輯。</summary>
public enum JudgmentLogic
{
    /// <summary>且（AND）。條件內屬性與條件之間預設皆為此值。</summary>
    And = 0,

    /// <summary>或（OR）。</summary>
    Or = 1
}

/// <summary>模組條件的存在性。支援明確的「存在／非」。</summary>
public enum JudgmentExistence
{
    /// <summary>模組檢出符合條件的結果時成立。</summary>
    Exists = 0,

    /// <summary>模組沒有符合條件的結果時成立（非／取反）。</summary>
    NotExists = 1
}

/// <summary>數值比較方式。</summary>
public enum JudgmentCompareOp
{
    GreaterThan = 0,
    GreaterOrEqual = 1,
    LessThan = 2,
    LessOrEqual = 3,
    Equal = 4,
    Between = 5,
    Outside = 6
}

/// <summary>位置條件：落入或重疊。</summary>
public enum JudgmentPositionMode
{
    /// <summary>缺陷中心或代表點落入任一區域。</summary>
    Inside = 0,

    /// <summary>缺陷外接範圍與任一區域重疊。</summary>
    Overlap = 1
}

/// <summary>14 種條件欄位。</summary>
public enum JudgmentFieldKind
{
    Module = 1,
    Class = 2,
    Area = 3,
    LongSide = 4,
    ShortSide = 5,
    Count = 6,
    Angle = 7,
    Score = 8,
    Gray = 9,
    Position = 10,
    Cluster = 11,
    Contrast = 12,
    RelativeGray = 13,
    Roundness = 14
}

/// <summary>位置／聚集度繪製工具。</summary>
public enum JudgmentDrawTool
{
    Pen = 0,
    Pencil = 1,
    TwoPointCircle = 2,
    MagicWand = 3,
    QuickLabel = 4
}

/// <summary>AI Agent 目前模式。未設定端點時必須誠實標示離線規則產生器。</summary>
public enum JudgmentAiAgentMode
{
    OfflineRuleGenerator = 0,
    OpenAiCompatible = 1
}

/// <summary>同一張原圖有多個個體時的合成方式。</summary>
public enum JudgmentAggregation
{
    /// <summary>自動：沒有任何條件時「任一個體有缺陷即 NG」，有條件時整張圖套用條件。</summary>
    Auto = 0,
    /// <summary>整張圖一起套用條件。</summary>
    WholeImage = 1,
    /// <summary>不看條件：任一個體有缺陷或找不到個體即 NG。</summary>
    AnyInstanceDefect = 2,
    /// <summary>每個個體各自套用條件，任一個體成立即採用該類別。</summary>
    PerInstanceRules = 3
}
