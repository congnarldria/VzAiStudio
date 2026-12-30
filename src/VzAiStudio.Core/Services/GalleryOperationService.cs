using System.Text;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 圖庫批次操作：移除、匯出、整理詳細資訊。絕不觸碰外部原始來源檔。
/// </summary>
public sealed class GalleryOperationService
{
    private readonly ProjectService _projects;

    public GalleryOperationService(ProjectService? projects = null)
    {
        _projects = projects ?? new ProjectService();
    }

    /// <summary>
    /// 從專案移除影像。deleteProjectCopies 為 true 時，只刪除專案 images/ 內的複製檔。
    /// </summary>
    public GalleryRemoveResult RemoveImages(
        OpenProjectState project,
        IEnumerable<string> imageIds,
        bool deleteProjectCopies)
    {
        ArgumentNullException.ThrowIfNull(project);
        var ids = NormalizeIds(imageIds);
        var result = new GalleryRemoveResult();
        var remaining = new List<ProjectImageRecord>();
        var removeSet = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
        var imagesDir = ProjectLayout.ImagesDir(project.RootPath);

        foreach (var image in project.Catalog.Images)
        {
            if (!removeSet.Contains(image.Id))
            {
                remaining.Add(image);
                continue;
            }

            result.RemovedIds.Add(image.Id);
            result.RemovedFileNames.Add(image.FileName);

            if (!deleteProjectCopies)
                continue;

            try
            {
                var path = ProjectService.ResolveImagePath(project.RootPath, image);
                var derivedDir = Path.Combine(project.RootPath, "derived");
                var importedPackagesDir = Path.Combine(project.RootPath, "imported-packages");
                bool insideProjectCopy =
                    PathGuard.IsInside(imagesDir, path) ||
                    PathGuard.IsInside(derivedDir, path) ||
                    PathGuard.IsInside(importedPackagesDir, path);
                if (!insideProjectCopy)
                {
                    // 位址層專案沒有 images/ 複本；絕不刪除外部原始來源。
                    result.MissingCopyCount++;
                }

                if (insideProjectCopy)
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                        result.DeletedCopyCount++;
                    }
                    else
                    {
                        result.MissingCopyCount++;
                    }
                }
            }
            catch (Exception ex)
            {
                result.FailedCount++;
                result.Messages.Add($"無法刪除專案複製檔「{image.FileName}」：{ex.Message}");
                remaining.Add(image);
                result.RemovedIds.Remove(image.Id);
                result.RemovedFileNames.Remove(image.FileName);
            }
        }

        project.Catalog.Images = remaining;
        result.RemovedCount = result.RemovedIds.Count;

        if (!string.IsNullOrWhiteSpace(project.Document.ThumbnailSourceImageId) &&
            result.RemovedIds.Any(id => string.Equals(id, project.Document.ThumbnailSourceImageId, StringComparison.OrdinalIgnoreCase)))
        {
            project.Document.ThumbnailSourceImageId = remaining.FirstOrDefault(i => !i.IsMissing)?.Id;
            result.ThumbnailSourceCleared = true;
            result.Messages.Add("已更新專案縮圖來源參照，因為原本的縮圖來源影像已被移除。");
        }

        if (result.RemovedCount > 0)
        {
            _projects.SaveCatalog(project.RootPath, project.Catalog);
            _projects.SaveDocument(project.RootPath, project.Document);
        }

        return result;
    }

    /// <summary>
    /// 匯出選取影像到指定資料夾。重名自動改名，不覆蓋外部未知檔案，也不更動專案原圖。
    /// </summary>
    public GalleryExportResult ExportImages(
        OpenProjectState project,
        IEnumerable<string> imageIds,
        string destinationFolder)
    {
        ArgumentNullException.ThrowIfNull(project);
        var destRoot = PathGuard.NormalizeRoot(destinationFolder, "匯出資料夾");
        Directory.CreateDirectory(destRoot);

        var result = new GalleryExportResult { DestinationFolder = destRoot };
        var existingNames = new HashSet<string>(PathGuard.PathComparer);
        if (Directory.Exists(destRoot))
        {
            foreach (var file in Directory.GetFiles(destRoot))
            {
                var name = Path.GetFileName(file);
                if (!string.IsNullOrWhiteSpace(name))
                    existingNames.Add(name);
            }
        }

        foreach (var id in NormalizeIds(imageIds))
        {
            var image = project.Catalog.Images.FirstOrDefault(i =>
                string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));
            if (image is null)
            {
                result.FailedCount++;
                result.Failed.Add(id);
                result.Messages.Add($"找不到影像：{id}");
                continue;
            }

            string sourcePath;
            try
            {
                sourcePath = ProjectService.ResolveImagePath(project.RootPath, image);
            }
            catch (StudioException ex)
            {
                result.FailedCount++;
                result.Failed.Add(image.FileName);
                result.Messages.Add(ex.Message);
                continue;
            }

            if (!File.Exists(sourcePath))
            {
                result.SkippedCount++;
                result.Skipped.Add(image.FileName);
                result.Messages.Add($"缺檔，已略過匯出：{image.FileName}");
                continue;
            }

            try
            {
                var safeName = NameRules.SanitizeFileName(image.FileName);
                var targetName = existingNames.Contains(safeName)
                    ? NameRules.AllocateUniqueFileName(safeName, existingNames)
                    : safeName;
                var destPath = PathGuard.ResolveInside(destRoot, targetName, "匯出檔名");
                if (File.Exists(destPath))
                {
                    result.SkippedCount++;
                    result.Skipped.Add(image.FileName);
                    result.Messages.Add($"目標已存在且不覆蓋：{targetName}");
                    continue;
                }

                AtomicFileWriter.CopyFileAtomic(sourcePath, destPath);
                existingNames.Add(targetName);
                result.SucceededCount++;
                result.Succeeded.Add(targetName);
                if (!string.Equals(targetName, safeName, StringComparison.OrdinalIgnoreCase))
                    result.Messages.Add($"重名已改為：{targetName}");
            }
            catch (Exception ex)
            {
                result.FailedCount++;
                result.Failed.Add(image.FileName);
                result.Messages.Add($"匯出失敗「{image.FileName}」：{ex.Message}");
            }
        }

        return result;
    }

    public string FormatImageDetails(
        OpenProjectState? project,
        IEnumerable<GalleryImageDetailSource> images,
        TagCatalogDocument? tags = null)
    {
        var list = images.ToList();
        if (list.Count == 0)
            return "目前沒有選取影像。";

        var tagMap = (tags?.Tags ?? project?.Tags.Tags ?? [])
            .ToDictionary(t => t.Id, t => t, StringComparer.OrdinalIgnoreCase);

        var builder = new StringBuilder();
        for (int i = 0; i < list.Count; i++)
        {
            var image = list[i];
            if (i > 0)
                builder.AppendLine().AppendLine("----------");

            builder.AppendLine($"檔名：{image.FileName}");
            builder.AppendLine($"顯示序號：#{image.DisplayIndex}");
            builder.AppendLine($"識別碼：{image.Id}");
            builder.AppendLine($"相對路徑：{image.RelativePath}");
            builder.AppendLine($"完整路徑：{image.FullPath}");
            builder.AppendLine($"缺檔：{(image.IsMissing ? "是" : "否")}");
            builder.AppendLine($"解析度：{(image.Width > 0 && image.Height > 0 ? $"{image.Width} × {image.Height}" : "尚未讀取")}");
            builder.AppendLine($"檔案大小：{FileSizeFormatter.Format(image.FileSizeBytes)}");
            builder.AppendLine($"內容雜湊：{(string.IsNullOrWhiteSpace(image.ContentHash) ? "（無）" : image.ContentHash)}");
            builder.AppendLine($"匯入時間：{image.ImportedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
            builder.AppendLine($"判定狀態：{Gallery.GalleryFilterSummary.FormatJudgment(image.JudgmentStatus)}");
            builder.AppendLine($"備註：{(string.IsNullOrWhiteSpace(image.Notes) ? "（無）" : image.Notes)}");
            builder.AppendLine($"圖像 Tag：{FormatTagNames(image.TagIds, tagMap)}");
            if (!string.IsNullOrWhiteSpace(image.OriginalSourcePath))
                builder.AppendLine($"原始來源（僅記錄，不會被刪除）：{image.OriginalSourcePath}");
        }

        return builder.ToString().TrimEnd();
    }

    public static GalleryImageDetailSource FromRecord(string projectRoot, ProjectImageRecord record)
    {
        string fullPath;
        try
        {
            fullPath = ProjectService.ResolveImagePath(projectRoot, record);
        }
        catch (StudioException)
        {
            fullPath = Path.Combine(projectRoot, StudioFormat.ImagesFolderName, record.FileName);
        }

        return new GalleryImageDetailSource
        {
            Id = record.Id,
            DisplayIndex = record.DisplayIndex,
            FileName = record.FileName,
            RelativePath = record.RelativePath,
            FullPath = fullPath,
            IsMissing = record.IsMissing || !File.Exists(fullPath),
            Width = record.Width,
            Height = record.Height,
            FileSizeBytes = record.FileSizeBytes,
            ContentHash = record.ContentHash,
            ImportedUtc = record.ImportedUtc,
            JudgmentStatus = record.JudgmentStatus,
            Notes = record.Notes ?? "",
            TagIds = record.TagIds?.ToList() ?? [],
            OriginalSourcePath = record.OriginalSourcePath
        };
    }

    private static string FormatTagNames(IEnumerable<string> tagIds, IReadOnlyDictionary<string, TagDefinition> tagMap)
    {
        var names = tagIds
            .Select(id => tagMap.TryGetValue(id, out var tag) ? tag.Name : id)
            .ToList();
        return names.Count == 0 ? "（無）" : string.Join("、", names);
    }

    private static List<string> NormalizeIds(IEnumerable<string> imageIds)
    {
        var ids = imageIds?.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            ?? [];
        if (ids.Count == 0)
            throw new StudioException("請先選取至少一張影像。");
        return ids;
    }
}

public sealed class GalleryRemoveResult
{
    public int RemovedCount { get; set; }
    public int DeletedCopyCount { get; set; }
    public int MissingCopyCount { get; set; }
    public int FailedCount { get; set; }
    public bool ThumbnailSourceCleared { get; set; }
    public List<string> RemovedIds { get; } = new();
    public List<string> RemovedFileNames { get; } = new();
    public List<string> Messages { get; } = new();
}

public sealed class GalleryExportResult
{
    public string DestinationFolder { get; set; } = "";
    public int SucceededCount { get; set; }
    public int FailedCount { get; set; }
    public int SkippedCount { get; set; }
    public List<string> Succeeded { get; } = new();
    public List<string> Failed { get; } = new();
    public List<string> Skipped { get; } = new();
    public List<string> Messages { get; } = new();
}

public sealed class GalleryImageDetailSource
{
    public required string Id { get; init; }
    public int DisplayIndex { get; init; }
    public required string FileName { get; init; }
    public string RelativePath { get; init; } = "";
    public required string FullPath { get; init; }
    public bool IsMissing { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public long FileSizeBytes { get; init; }
    public string ContentHash { get; init; } = "";
    public DateTimeOffset ImportedUtc { get; init; }
    public JudgmentStatus JudgmentStatus { get; init; }
    public string Notes { get; init; } = "";
    public IReadOnlyList<string> TagIds { get; init; } = Array.Empty<string>();
    public string? OriginalSourcePath { get; init; }
}
