namespace VzAiStudio.Core.Flow;

/// <summary>
/// 統一功能清單中的單一項目。選單、工具目錄與流程節點外殼都只讀這份描述。
/// </summary>
public sealed class ToolDescriptor
{
    /// <summary>穩定類型識別碼，寫入 flow.vzflow.json，不可因顯示名稱改變。</summary>
    public required string TypeId { get; init; }

    /// <summary>繁體中文顯示名稱。</summary>
    public required string DisplayName { get; init; }

    /// <summary>分類。</summary>
    public required ToolCategory Category { get; init; }

    /// <summary>項目角色：流程節點或附屬能力。</summary>
    public required ToolItemRole Role { get; init; }

    /// <summary>版本來源。</summary>
    public required ToolVersionSource VersionSource { get; init; }

    /// <summary>用途說明。</summary>
    public required string Description { get; init; }

    /// <summary>原創向量圖示鍵，對應 DarkTheme 內的 Geometry。</summary>
    public required string IconKey { get; init; }

    /// <summary>輸出結果形態。</summary>
    public required FlowOutputKind OutputKind { get; init; }

    /// <summary>訓練需求。</summary>
    public required FlowTrainingKind TrainingKind { get; init; }

    /// <summary>是否支援深度學習訓練曲線。傳統／幾何／工具類必須為 false。</summary>
    public required bool SupportsTrainingCurve { get; init; }

    /// <summary>
    /// 是否強制前置視圖轉換器。
    /// 演算法與工具節點為 true；輸入、視圖轉換、綜合判定為 false。
    /// </summary>
    public required bool RequiresPrecedingViewConverter { get; init; }

    /// <summary>輸入埠數量規則。</summary>
    public required FlowPortArity InputArity { get; init; }

    /// <summary>輸出埠數量規則。</summary>
    public required FlowPortArity OutputArity { get; init; }

    /// <summary>是否為流程中唯一且不可刪除的輸入節點類型。</summary>
    public required bool IsSingletonInput { get; init; }

    /// <summary>是否允許使用者刪除。</summary>
    public required bool CanDelete { get; init; }

    /// <summary>是否允許停用（Bypass）。</summary>
    public required bool CanBypass { get; init; }

    /// <summary>預計完成演算法／設定 UI 的階段編號。</summary>
    public required int PlannedStage { get; init; }

    /// <summary>預計階段的繁中說明。</summary>
    public required string PlannedStageText { get; init; }

    /// <summary>
    /// 視圖轉換器在第 5 階段已完成；分割標注在第 6 階段已完成。其餘演算法節點的標注、訓練推理仍未完成。
    /// </summary>
    public required bool AlgorithmImplemented { get; init; }

    /// <summary>流程節點外殼是否已在第 4 階段就緒。</summary>
    public required bool ShellReady { get; init; }

    /// <summary>分類的繁中名稱。</summary>
    public string CategoryDisplayName => ToolRegistry.GetCategoryDisplayName(Category);

    /// <summary>版本來源的繁中名稱。</summary>
    public string VersionSourceDisplayName => ToolRegistry.GetVersionSourceDisplayName(VersionSource);

    /// <summary>輸出形態的繁中名稱。</summary>
    public string OutputKindDisplayName => ToolRegistry.GetOutputKindDisplayName(OutputKind);

    /// <summary>訓練需求的繁中名稱。</summary>
    public string TrainingKindDisplayName => ToolRegistry.GetTrainingKindDisplayName(TrainingKind);

    /// <summary>畫布與目錄用的完成狀態文字。</summary>
    public string ShellStatusText =>
        Role == ToolItemRole.AttachedCapability
            ? $"附屬能力，預計第 {PlannedStage} 階段"
            : AlgorithmImplemented
                ? "已完成"
                : $"外殼就緒／演算法待第 {PlannedStage} 階段";
}
