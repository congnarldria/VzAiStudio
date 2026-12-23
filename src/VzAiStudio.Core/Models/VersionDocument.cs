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
}

/// <summary>
/// 版本快照中的影像參照。實際內容存放在 versions/blobs，避免重複佔空間。
/// </summary>
public sealed class VersionImageRecord
{
    public string Id { get; set; } = "";
    public string FileName { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public string BlobRelativePath { get; set; } = "";
    public string? OriginalSourcePath { get; set; }
    public long FileSizeBytes { get; set; }
}
