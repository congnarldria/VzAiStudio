using VzAiStudio.Core.Abstractions;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 將外部影像複製進專案 images/，並處理重複內容、同名衝突與非法檔名。
/// </summary>
public sealed class ImageImportService
{
    private readonly IClock _clock;
    private readonly ProjectService _projects;

    public ImageImportService(IClock? clock = null)
    {
        _clock = clock ?? new SystemClock();
        _projects = new ProjectService(_clock);
    }

    public ImageImportResult ImportFiles(
        OpenProjectState project,
        IEnumerable<string> sourcePaths,
        ImportConflictPolicy conflictPolicy = ImportConflictPolicy.Rename)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(sourcePaths);

        var expanded = ExpandSources(sourcePaths);
        var result = new ImageImportResult();
        var existingNames = new HashSet<string>(project.Catalog.Images.Select(i => i.FileName), PathGuard.PathComparer);
        var existingHashes = new Dictionary<string, ProjectImageRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var image in project.Catalog.Images.Where(i => !string.IsNullOrWhiteSpace(i.ContentHash)))
            existingHashes.TryAdd(image.ContentHash, image);

        var existingSources = new HashSet<string>(
            project.Catalog.Images
                .Where(i => !string.IsNullOrWhiteSpace(i.OriginalSourcePath))
                .Select(i => SafeFullPath(i.OriginalSourcePath!)),
            PathGuard.PathComparer);

        foreach (var source in expanded)
        {
            if (!File.Exists(source))
            {
                result.MissingSourceCount++;
                result.Messages.Add($"找不到來源檔案：{source}");
                continue;
            }

            if (!SupportedImageFormats.IsSupportedFile(source))
            {
                result.SkippedUnsupportedCount++;
                result.Messages.Add($"略過不支援的檔案：{Path.GetFileName(source)}");
                continue;
            }

            string sanitizedName;
            try
            {
                sanitizedName = NameRules.SanitizeFileName(Path.GetFileName(source));
            }
            catch (StudioException ex)
            {
                result.SkippedUnsupportedCount++;
                result.Messages.Add(ex.Message);
                continue;
            }

            var fullSource = PathGuard.NormalizeRoot(source, "來源影像");
            if (existingSources.Contains(fullSource))
            {
                result.SkippedDuplicateCount++;
                result.Messages.Add($"已匯入過相同來源，略過：{Path.GetFileName(source)}");
                continue;
            }

            string hash;
            try
            {
                hash = FileHash.ComputeSha256(fullSource);
            }
            catch (StudioException ex)
            {
                result.MissingSourceCount++;
                result.Messages.Add(ex.Message);
                continue;
            }

            if (existingHashes.TryGetValue(hash, out var sameContent))
            {
                result.SkippedDuplicateCount++;
                result.Messages.Add($"內容與專案內「{sameContent.FileName}」相同，略過：{Path.GetFileName(source)}");
                continue;
            }

            var targetName = sanitizedName;
            bool replacing = false;
            if (existingNames.Contains(sanitizedName))
            {
                switch (conflictPolicy)
                {
                    case ImportConflictPolicy.Skip:
                        result.SkippedConflictCount++;
                        result.Messages.Add($"同名衝突，已略過：{sanitizedName}");
                        continue;
                    case ImportConflictPolicy.Fail:
                        throw new StudioException($"匯入失敗，專案內已有同名影像：{sanitizedName}");
                    case ImportConflictPolicy.Replace:
                        replacing = true;
                        break;
                    default:
                        targetName = NameRules.AllocateUniqueFileName(sanitizedName, existingNames);
                        result.RenamedCount++;
                        result.Messages.Add($"同名衝突，已改名為：{targetName}");
                        break;
                }
            }

            var destPath = PathGuard.ResolveInside(ProjectLayout.ImagesDir(project.RootPath), targetName, "匯入目標檔名");
            AtomicFileWriter.CopyFileAtomic(fullSource, destPath);

            var fileSize = new FileInfo(destPath).Length;
            ImageDimensionReader.TryRead(destPath, out int width, out int height);
            if (replacing)
            {
                var existing = project.Catalog.Images.First(i => PathGuard.PathComparer.Equals(i.FileName, targetName));
                existing.ContentHash = hash;
                existing.OriginalSourcePath = fullSource;
                existing.FileSizeBytes = fileSize;
                existing.ImportedUtc = _clock.UtcNow;
                existing.IsMissing = false;
                existing.Width = width;
                existing.Height = height;
                existingHashes[hash] = existing;
                existingSources.Add(fullSource);
                result.ReplacedCount++;
                result.ImportedImages.Add(existing);
                result.Messages.Add($"已覆蓋同名影像：{targetName}");
            }
            else
            {
                var record = new ProjectImageRecord
                {
                    Id = Guid.NewGuid().ToString("N"),
                    FileName = targetName,
                    RelativePath = Path.Combine(StudioFormat.ImagesFolderName, targetName).Replace('\\', '/'),
                    ContentHash = hash,
                    OriginalSourcePath = fullSource,
                    FileSizeBytes = fileSize,
                    ImportedUtc = _clock.UtcNow,
                    IsMissing = false,
                    DisplayIndex = CatalogNormalizer.NextDisplayIndex(project.Catalog),
                    Width = width,
                    Height = height,
                    JudgmentStatus = JudgmentStatus.Unknown
                };
                project.Catalog.Images.Add(record);
                existingNames.Add(targetName);
                existingHashes[hash] = record;
                existingSources.Add(fullSource);
                result.ImportedCount++;
                result.ImportedImages.Add(record);
            }
        }

        if (result.ImportedCount > 0 || result.ReplacedCount > 0)
        {
            _projects.SaveCatalog(project.RootPath, project.Catalog);
            _projects.SaveDocument(project.RootPath, project.Document);
        }

        result.ImportedCount += result.ReplacedCount;
        return result;
    }

    public ImageImportResult ImportFolder(
        OpenProjectState project,
        string folderPath,
        ImportConflictPolicy conflictPolicy = ImportConflictPolicy.Rename)
    {
        var folder = PathGuard.NormalizeRoot(folderPath, "匯入資料夾");
        if (!Directory.Exists(folder))
            throw new StudioException($"找不到匯入資料夾：{folder}");

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(folder)
                .Where(SupportedImageFormats.IsSupportedFile)
                .OrderBy(f => f, PathGuard.PathComparer)
                .ToList();
        }
        catch (Exception ex)
        {
            throw new StudioException($"無法讀取匯入資料夾：{folder}\n{ex.Message}", ex);
        }

        return ImportFiles(project, files, conflictPolicy);
    }

    private static List<string> ExpandSources(IEnumerable<string> sourcePaths)
    {
        var expanded = new List<string>();
        foreach (var path in sourcePaths)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;

            if (Directory.Exists(path))
            {
                try
                {
                    expanded.AddRange(Directory.EnumerateFiles(path)
                        .Where(SupportedImageFormats.IsSupportedFile)
                        .OrderBy(f => f, PathGuard.PathComparer));
                }
                catch
                {
                    // 略過無權限資料夾，後續以訊息呈現較合適，但此處先略過以免整批失敗。
                }
            }
            else
            {
                expanded.Add(path);
            }
        }

        return expanded;
    }

    private static string SafeFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }
}
