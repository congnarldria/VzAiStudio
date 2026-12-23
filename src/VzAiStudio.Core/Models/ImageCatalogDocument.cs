namespace VzAiStudio.Core.Models;

/// <summary>
/// 專案影像清單 images/catalog.json。
/// </summary>
public sealed class ImageCatalogDocument
{
    public string Format { get; set; } = "vzimg";
    public int FormatVersion { get; set; } = 1;
    public List<ProjectImageRecord> Images { get; set; } = new();
}

/// <summary>
/// 專案中的單張影像中繼資料。
/// </summary>
public sealed class ProjectImageRecord
{
    public string Id { get; set; } = "";
    public string FileName { get; set; } = "";
    public string RelativePath { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public string? OriginalSourcePath { get; set; }
    public long FileSizeBytes { get; set; }
    public DateTimeOffset ImportedUtc { get; set; }
    public bool IsMissing { get; set; }
}
