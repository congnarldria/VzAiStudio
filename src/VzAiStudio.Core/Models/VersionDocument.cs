namespace VzAiStudio.Core.Models;

/// <summary>
/// 版本快照描述檔 versions/{id}/version.vzver.json。
/// </summary>
public sealed class VersionDocument
{
    public string Format { get; set; } = "vzver";
    public int FormatVersion { get; set; } = 1;
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Notes { get; set; } = "";
    public DateTimeOffset CreatedUtc { get; set; }
    public string ProjectId { get; set; } = "";
    public string ProjectName { get; set; } = "";
    public string ProjectNotes { get; set; } = "";
    public List<VersionImageRecord> Images { get; set; } = new();
    public List<string> LabelRelativePaths { get; set; } = new();

    /// <summary>
    /// 該版本的 Tag 定義快照。舊版本沒有此欄位時視為空清單。
    /// </summary>
    public List<TagDefinition> Tags { get; set; } = new();
}

/// <summary>
/// 版本快照中的影像參照。實際內容存放在 versions/blobs，避免重複佔空間。
/// 第 3 階段一併保存 Tag、解析度、判定與備註，避免回退後中繼資料不一致。
/// </summary>
public sealed class VersionImageRecord
{
    public string Id { get; set; } = "";
    public string FileName { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public string BlobRelativePath { get; set; } = "";
    public string? OriginalSourcePath { get; set; }
    public long FileSizeBytes { get; set; }
    public int DisplayIndex { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public List<string> TagIds { get; set; } = new();
    public JudgmentStatus JudgmentStatus { get; set; } = JudgmentStatus.Unknown;
    public string Notes { get; set; } = "";
    /// <summary>公開資料來源標記；自家影像為 null。</summary>
    public VzAiStudio.Core.ExternalData.ExternalImageTag? ExternalSource { get; set; }
    public DateTimeOffset ImportedUtc { get; set; }
}
