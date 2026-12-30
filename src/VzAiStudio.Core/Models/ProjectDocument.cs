namespace VzAiStudio.Core.Models;

/// <summary>
/// 專案描述檔 project.vzproj.json。
/// </summary>
public sealed class ProjectDocument
{
    public string Format { get; set; } = "vzproj";
    public int FormatVersion { get; set; } = 1;
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string FolderName { get; set; } = "";
    public string Notes { get; set; } = "";
    public DateTimeOffset CreatedUtc { get; set; }
    public DateTimeOffset ModifiedUtc { get; set; }
    public string ThumbnailRelativePath { get; set; } = "thumbnail.png";
    public string? CurrentVersionId { get; set; }
    public string? ThumbnailSourceImageId { get; set; }

    /// <summary>本工程是否已同意把影像送到雲端預標端點。舊工程沒有此欄位時視為尚未同意。</summary>
    public VzAiStudio.Core.AutoLabeling.CloudPrelabelConsent? CloudPrelabelConsent { get; set; }
}
