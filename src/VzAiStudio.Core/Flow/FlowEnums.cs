namespace VzAiStudio.Core.Flow;

/// <summary>
/// 註冊表項目角色。流程節點可加入算法畫布；附屬能力只出現在工具目錄，不能當成獨立節點。
/// </summary>
public enum ToolItemRole
{
    /// <summary>可加入流程圖的節點。</summary>
    FlowNode = 0,

    /// <summary>附屬能力（例如智能標注、AI Agent），不可作為獨立流程節點。</summary>
    AttachedCapability = 1
}

/// <summary>
/// 工具／節點分類，供選單與選擇對話框分組。
/// </summary>
public enum ToolCategory
{
    /// <summary>輸入、視圖轉換、綜合判定。</summary>
    Structure = 0,

    /// <summary>3.1 八大核心模組。</summary>
    Core31 = 1,

    /// <summary>EL 輕量工具。</summary>
    ElLightweight = 2,

    /// <summary>傳統演算法與前處理工具。</summary>
    TraditionalPreprocess = 3,

    /// <summary>大模型與自訂區域。</summary>
    LargeModelCustom = 4,

    /// <summary>不作為獨立流程節點的附屬能力。</summary>
    AttachedCapability = 5
}

/// <summary>
/// 版本來源，對照交接計劃的公開版本。
/// </summary>
public enum ToolVersionSource
{
    V31 = 0,
    V32 = 1,
    V33 = 2,
    V34 = 3,
    Sdk = 4
}

/// <summary>
/// 節點輸出結果形態。
/// </summary>
public enum FlowOutputKind
{
    None = 0,
    Region = 1,
    Box = 2,
    Point = 3,
    Character = 4,
    Classification = 5,
    Image = 6,
    Numeric = 7,
    Judgment = 8,
    Mixed = 9
}

/// <summary>
/// 訓練需求。深度學習與輕量建模、免訓練工具必須分開標示，避免後續誤套訓練曲線。
/// </summary>
public enum FlowTrainingKind
{
    /// <summary>結構節點，沒有訓練面板。</summary>
    None = 0,

    /// <summary>深度學習，後續階段會有訓練曲線。</summary>
    DeepLearning = 1,

    /// <summary>EL 等輕量建模，樣本少、建模快，仍有訓練／閾值面板。</summary>
    LightweightModeling = 2,

    /// <summary>傳統／幾何／工具類，不硬套深度學習訓練曲線。</summary>
    TrainingFree = 3
}

/// <summary>
/// 輸入埠數量規則。
/// </summary>
public enum FlowPortArity
{
    None = 0,
    Single = 1,
    Multiple = 2
}

/// <summary>
/// 刪除節點時如何處理下游。
/// </summary>
public enum FlowDeleteMode
{
    /// <summary>只刪除此節點，並斷開其上下游連線。若會留下非法狀態則拒絕。</summary>
    DisconnectDownstream = 0,

    /// <summary>刪除此節點，以及刪除後無法再從輸入節點到達的下游子樹。</summary>
    DeleteSubtree = 1
}

/// <summary>
/// 流程驗證問題嚴重度。
/// </summary>
public enum FlowIssueSeverity
{
    Warning = 0,
    Error = 1
}
