namespace VzAiStudio.Core.Models;

/// <summary>
/// 工作區資訊摘要。
/// </summary>
public sealed class WorkspaceInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string RootPath { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset ModifiedUtc { get; init; }
    public int ProjectCount { get; init; }
    public long TotalBytes { get; init; }
    public IReadOnlyList<WorkspaceProjectListItem> Projects { get; init; } = Array.Empty<WorkspaceProjectListItem>();
}

public sealed class WorkspaceProjectListItem
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string RelativePath { get; init; }
    public required string FullPath { get; init; }
    public bool IsMissing { get; init; }
    public bool DescriptorCorrupt { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// 專案資訊摘要。
/// </summary>
public sealed class ProjectInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string FolderName { get; init; }
    public required string RootPath { get; init; }
    public required string Notes { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset ModifiedUtc { get; init; }
    public int ImageCount { get; init; }
    public int MissingImageCount { get; init; }
    public int VersionCount { get; init; }
    public long TotalBytes { get; init; }
    public long CacheBytes { get; init; }
    public long TempBytes { get; init; }
    public string? ThumbnailPath { get; init; }
    public bool HasPendingRollback { get; init; }
    public string? PendingRollbackVersionName { get; init; }
}

/// <summary>
/// 版本清單項目。
/// </summary>
public sealed class VersionListItem
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Notes { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
    public int ImageCount { get; init; }
}

/// <summary>
/// 回退請求結果。呼叫端必須提示使用者重開專案後才會生效。
/// </summary>
public sealed class RollbackRequestResult
{
    public required string TargetVersionId { get; init; }
    public required string TargetVersionName { get; init; }
    public required string Message { get; init; }
}

/// <summary>
/// 匯入衝突處理策略。
/// </summary>
public enum ImportConflictPolicy
{
    /// <summary>同名但內容不同時自動改名。</summary>
    Rename = 0,

    /// <summary>同名但內容不同時略過該檔。</summary>
    Skip = 1,

    /// <summary>同名但內容不同時覆蓋目前工作影像（不刪版本 blob）。</summary>
    Replace = 2,

    /// <summary>同名衝突時直接失敗。</summary>
    Fail = 3
}

/// <summary>
/// 單次匯入結果。
/// </summary>
public sealed class ImageImportResult
{
    public int ImportedCount { get; set; }
    public int SkippedDuplicateCount { get; set; }
    public int RenamedCount { get; set; }
    public int ReplacedCount { get; set; }
    public int SkippedConflictCount { get; set; }
    public int SkippedUnsupportedCount { get; set; }
    public int MissingSourceCount { get; set; }
    public List<string> Messages { get; } = new();
    public List<ProjectImageRecord> ImportedImages { get; } = new();
}

/// <summary>
/// 專案重新整理結果。
/// </summary>
public sealed class ProjectRefreshResult
{
    public int MissingMarkedCount { get; set; }
    public int RestoredCount { get; set; }
    public int ExternallyAddedCount { get; set; }
    public int CatalogCount { get; set; }
    public List<string> Messages { get; } = new();
}

/// <summary>
/// 暫存清理結果。
/// </summary>
public sealed class CleanupResult
{
    public int DeletedFileCount { get; init; }
    public long FreedBytes { get; init; }
    public IReadOnlyList<string> DeletedRelativePaths { get; init; } = Array.Empty<string>();
}

public sealed class CleanupScanItem
{
    public required string RelativePath { get; init; }
    public long Bytes { get; init; }
    public string Kind { get; init; } = "";
}

public sealed class CleanupScanResult
{
    public IReadOnlyList<CleanupScanItem> Items { get; init; } = Array.Empty<CleanupScanItem>();
    public long TotalBytes { get; init; }
}

/// <summary>
/// 已開啟專案的執行階段狀態。
/// </summary>
public sealed class OpenProjectState
{
    public required string RootPath { get; init; }
    public required ProjectDocument Document { get; set; }
    public required ImageCatalogDocument Catalog { get; set; }
    public TagCatalogDocument Tags { get; set; } = new();
    public Flow.FlowDocument Flow { get; set; } = new();
    public PendingRollbackDocument? PendingRollback { get; set; }
}
