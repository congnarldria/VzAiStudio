using System.Security.Cryptography;
using VzAiStudio.Core.Abstractions;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Imaging.Sources;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 將影像位址記入專案清單。只保存本機路徑、UNC、https 或掛載磁碟位址，不複製進 images/。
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
                .Select(ImagePathResolver.FirstAddress)
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .Select(a => NormalizeAddress(a!)),
            StringComparer.OrdinalIgnoreCase);

        foreach (var source in expanded)
        {
            if (!ImageAddressParser.TryParse(source, out var parsed, out var parseError))
            {
                result.MissingSourceCount++;
                result.Messages.Add(parseError);
                continue;
            }

            if (!SupportedImageFormats.IsSupportedAddress(parsed.Value) &&
                !SupportedImageFormats.IsSupportedFile(parsed.FileName))
            {
                result.SkippedUnsupportedCount++;
                result.Messages.Add($"略過不支援的檔案：{parsed.FileName}");
                continue;
            }

            string sanitizedName;
            try
            {
                sanitizedName = NameRules.SanitizeFileName(parsed.FileName);
            }
            catch (StudioException ex)
            {
                result.SkippedUnsupportedCount++;
                result.Messages.Add(ex.Message);
                continue;
            }

            var addressKey = NormalizeAddress(parsed.Value);
            if (existingSources.Contains(addressKey))
            {
                result.SkippedDuplicateCount++;
                result.Messages.Add($"已匯入過相同來源，略過：{parsed.FileName}");
                continue;
            }

            string hash;
            long fileSize;
            int width = 0, height = 0;
            try
            {
                if (parsed.Kind == ImageAddressKind.Https)
                {
                    using var lease = ImagePathResolver.Factory.Create(parsed.Value).OpenPixels();
                    if (ImagePathResolver.Factory.Cache.TryGet(parsed.Value, out var cachePath) && File.Exists(cachePath))
                    {
                        hash = FileHash.ComputeSha256(cachePath);
                        fileSize = new FileInfo(cachePath).Length;
                        ImageDimensionReader.TryRead(cachePath, out width, out height);
                    }
                    else
                    {
                        hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(parsed.Value))).ToLowerInvariant();
                        fileSize = 0;
                        width = lease.Width;
                        height = lease.Height;
                    }
                }
                else
                {
                    if (!File.Exists(parsed.Value))
                    {
                        result.MissingSourceCount++;
                        result.Messages.Add($"找不到來源檔案：{parsed.Value}");
                        continue;
                    }

                    hash = FileHash.ComputeSha256(parsed.Value);
                    fileSize = new FileInfo(parsed.Value).Length;
                    ImageDimensionReader.TryRead(parsed.Value, out width, out height);
                }
            }
            catch (ImageSourceException ex)
            {
                result.MissingSourceCount++;
                result.Messages.Add(ex.Message);
                StudioLogService.Default.Warn(ex.Message);
                continue;
            }
            catch (StudioException ex)
            {
                result.MissingSourceCount++;
                result.Messages.Add(ex.Message);
                continue;
            }
            catch (Exception ex)
            {
                result.MissingSourceCount++;
                result.Messages.Add("⚠ 無法讀取影像來源：" + parsed.Value + "。" + ex.Message);
                continue;
            }

            if (existingHashes.TryGetValue(hash, out var sameContent))
            {
                result.SkippedDuplicateCount++;
                result.Messages.Add($"內容與專案內「{sameContent.FileName}」相同，略過：{parsed.FileName}");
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

            if (replacing)
            {
                var existing = project.Catalog.Images.First(i => PathGuard.PathComparer.Equals(i.FileName, targetName));
                existing.ContentHash = hash;
                existing.OriginalSourcePath = parsed.Value;
                existing.SourceAddress = parsed.Value;
                existing.SourceKind = parsed.Kind.ToString();
                existing.FileSizeBytes = fileSize;
                existing.ImportedUtc = _clock.UtcNow;
                existing.IsMissing = false;
                existing.Width = width;
                existing.Height = height;
                existingHashes[hash] = existing;
                existingSources.Add(addressKey);
                result.ReplacedCount++;
                result.ImportedImages.Add(existing);
                result.Messages.Add($"已改指向同名影像位址：{targetName}");
            }
            else
            {
                var record = new ProjectImageRecord
                {
                    Id = Guid.NewGuid().ToString("N"),
                    FileName = targetName,
                    RelativePath = Path.Combine(StudioFormat.ImagesFolderName, targetName).Replace('\\', '/'),
                    ContentHash = hash,
                    OriginalSourcePath = parsed.Value,
                    SourceAddress = parsed.Value,
                    SourceKind = parsed.Kind.ToString(),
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
                existingSources.Add(addressKey);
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

            if (ImageAddressParser.TryParse(path, out var parsed, out _) && parsed.Kind == ImageAddressKind.Https)
            {
                expanded.Add(parsed.Value);
                continue;
            }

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

    private static string NormalizeAddress(string address)
    {
        if (ImageAddressParser.TryParse(address, out var parsed, out _))
            return parsed.Value;
        return address.Trim();
    }
}
