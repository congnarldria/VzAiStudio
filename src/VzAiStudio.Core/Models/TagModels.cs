namespace VzAiStudio.Core.Models;

/// <summary>
/// Tag 類型。圖像 Tag 標識整張影像；視圖 Tag 標識個別視圖特徵。
/// </summary>
public enum TagKind
{
    /// <summary>圖像 Tag，套用在整張影像上。</summary>
    Image = 0,

    /// <summary>視圖 Tag，指派到視圖轉換器中的個別視圖。</summary>
    View = 1
}

/// <summary>
/// 影像判定狀態。第 3 階段尚未接入推理，預設誠實維持未判定。
/// </summary>
public enum JudgmentStatus
{
    /// <summary>尚未判定。</summary>
    Unknown = 0,

    /// <summary>判定為 OK。本階段不會自動寫入。</summary>
    Ok = 1,

    /// <summary>判定為 NG。本階段不會自動寫入。</summary>
    Ng = 2
}

/// <summary>
/// 專案 Tag 定義檔 tags.json。
/// </summary>
public sealed class TagCatalogDocument
{
    public string Format { get; set; } = "vztag";
    public int FormatVersion { get; set; } = 1;
    public List<TagDefinition> Tags { get; set; } = new();
}

/// <summary>
/// 單一 Tag 定義。影像以穩定的 Id 關聯，改名不會漏更新。
/// </summary>
public sealed class TagDefinition
{
    public string Id { get; set; } = "";
    public TagKind Kind { get; set; } = TagKind.Image;
    public string Name { get; set; } = "";

    /// <summary>深色介面可讀色碼，格式為 #RRGGBB。</summary>
    public string Color { get; set; } = "#3B9EFF";

    /// <summary>
    /// 圖像 Tag 快捷鍵槽位 1～9，對應 Ctrl+1～Ctrl+9。視圖 Tag 不使用。
    /// </summary>
    public int? HotkeySlot { get; set; }
}

/// <summary>
/// 刪除 Tag 定義後的影響摘要。
/// </summary>
public sealed class TagDeleteResult
{
    public required string TagId { get; init; }
    public required string TagName { get; init; }
    public TagKind Kind { get; init; }
    public int AffectedImageCount { get; init; }
    public int AffectedViewCount { get; init; }
}

/// <summary>
/// 批次套用或移除圖像 Tag 的結果。
/// </summary>
public sealed class TagBatchResult
{
    public int ImageCount { get; init; }
    public int ChangedImageCount { get; init; }
    public int AddedCount { get; init; }
    public int RemovedCount { get; init; }
}
