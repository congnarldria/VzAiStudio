using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Flow;

/// <summary>
/// 專案流程圖檔 flow.vzflow.json。格式版本固定為 1。
/// </summary>
public sealed class FlowDocument
{
    public string Format { get; set; } = "vzflow";
    public int FormatVersion { get; set; } = 1;
    public List<FlowNodeRecord> Nodes { get; set; } = new();
    public List<FlowEdgeRecord> Edges { get; set; } = new();
}

/// <summary>
/// 流程節點。座標供算法畫布持久化。
/// </summary>
public sealed class FlowNodeRecord
{
    public string Id { get; set; } = "";
    public string TypeId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Notes { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public double X { get; set; }
    public double Y { get; set; }

    /// <summary>節點輸出的用途。null 表示自動（舊工程沒有此欄位）。</summary>
    public FlowNodeRole? Role { get; set; }

    /// <summary>此節點使用的影像範圍。null 表示跟隨上游；上游也沒設定時使用整個圖庫。</summary>
    public FlowNodeImageScope? ImageScope { get; set; }

    /// <summary>
    /// 分割判定方式。null 表示沿用推理參數（工作站預設 argmax）。
    /// 僅分割節點使用。
    /// </summary>
    public SegmentationLabelDecisionMode? LabelDecisionMode { get; set; }
}

/// <summary>分割類節點輸出的用途。</summary>
public enum FlowNodeRole
{
    /// <summary>找缺陷：有區域即為 NG。</summary>
    Defect = 0,
    /// <summary>定位目標：找出要檢查的個體，有區域代表找到目標，不算缺陷。</summary>
    LocateTarget = 1
}

/// <summary>
/// 有向連線。From 為上游輸出，To 為下游輸入。
/// </summary>
public sealed class FlowEdgeRecord
{
    public string Id { get; set; } = "";
    public string FromNodeId { get; set; } = "";
    public string ToNodeId { get; set; } = "";
}

/// <summary>
/// 流程操作結果。成功或失敗都回傳繁體中文訊息，方便畫面直接顯示。
/// </summary>
public sealed class FlowOperationResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public string? NodeId { get; init; }
    public IReadOnlyList<string> CreatedNodeIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RemovedNodeIds { get; init; } = Array.Empty<string>();

    public static FlowOperationResult Ok(string message, string? nodeId = null, IReadOnlyList<string>? created = null, IReadOnlyList<string>? removed = null) =>
        new()
        {
            Success = true,
            Message = message,
            NodeId = nodeId,
            CreatedNodeIds = created ?? Array.Empty<string>(),
            RemovedNodeIds = removed ?? Array.Empty<string>()
        };

    public static FlowOperationResult Fail(string message) =>
        new() { Success = false, Message = message };
}

/// <summary>
/// 流程驗證問題。
/// </summary>
public sealed class FlowValidationIssue
{
    public required FlowIssueSeverity Severity { get; init; }
    public required string Code { get; init; }
    public required string Message { get; init; }
    public string? NodeId { get; init; }
}

/// <summary>
/// 流程驗證摘要。
/// </summary>
public sealed class FlowValidationReport
{
    public IReadOnlyList<FlowValidationIssue> Issues { get; init; } = Array.Empty<FlowValidationIssue>();
    public bool HasErrors => Issues.Any(i => i.Severity == FlowIssueSeverity.Error);
    public bool HasWarnings => Issues.Any(i => i.Severity == FlowIssueSeverity.Warning);

    public string SummaryText
    {
        get
        {
            if (Issues.Count == 0)
                return "流程結構正常";
            var errors = Issues.Count(i => i.Severity == FlowIssueSeverity.Error);
            var warnings = Issues.Count(i => i.Severity == FlowIssueSeverity.Warning);
            return $"流程驗證：{errors} 項錯誤、{warnings} 項警告";
        }
    }
}

/// <summary>
/// 自動排版使用的節點尺寸常數。畫布與 Core 必須共用，避免座標重疊判斷不一致。
/// </summary>
public static class FlowLayoutMetrics
{
    public const double NodeWidth = 176;
    public const double NodeHeight = 78;
    public const double LayerGapX = 88;
    public const double NodeGapY = 28;
    public const double OriginX = 36;
    public const double OriginY = 28;
}
