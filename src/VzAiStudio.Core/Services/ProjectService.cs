using VzAiStudio.Core.Abstractions;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 專案資料夾的建立、開啟、重新命名、備註、縮圖、資訊與重新整理。
/// </summary>
public sealed class ProjectService
{
    private readonly IClock _clock;

    public ProjectService(IClock? clock = null)
    {
        _clock = clock ?? new SystemClock();
    }

    /// <summary>
    /// 在指定父目錄下建立新專案資料夾。
    /// </summary>
    public OpenProjectState Create(string parentDirectory, string displayName, string? notes = null)
    {
        var name = NameRules.ValidateDisplayName(displayName, "專案");
        var parent = PathGuard.NormalizeRoot(parentDirectory, "專案父目錄");
        Directory.CreateDirectory(parent);

        var folderName = NameRules.ToFolderName(name);
        var projectRoot = Path.Combine(parent, folderName);
        if (Directory.Exists(projectRoot) || File.Exists(projectRoot))
            throw new StudioException($"專案資料夾已存在，名稱重複：{projectRoot}");

        ProjectLayout.EnsureProjectFolders(projectRoot);

        var now = _clock.UtcNow;
        var document = new ProjectDocument
        {
            Format = StudioFormat.ProjectFormatId,
            FormatVersion = StudioFormat.CurrentFormatVersion,
            Id = Guid.NewGuid().ToString("N"),
            Name = name,
            FolderName = folderName,
            Notes = notes?.Trim() ?? "",
            CreatedUtc = now,
            ModifiedUtc = now,
            ThumbnailRelativePath = StudioFormat.ThumbnailFileName
        };

        var catalog = new ImageCatalogDocument
        {
            Format = StudioFormat.ImageCatalogFormatId,
            FormatVersion = StudioFormat.CurrentFormatVersion
        };

        var tags = TagService.CreateEmpty();
        var flow = Flow.FlowGraph.CreateDefault();
        SaveDocument(projectRoot, document);
        SaveCatalog(projectRoot, catalog);
        new TagService(this).Save(projectRoot, tags);
        new FlowService().Save(projectRoot, flow);

        return new OpenProjectState
        {
            RootPath = projectRoot,
            Document = document,
            Catalog = catalog,
            Tags = tags,
            Flow = flow
        };
    }

    /// <summary>
    /// 開啟專案。若存在待套用回退標記，會在此時才真正回復版本內容。
    /// </summary>
    public OpenProjectState Open(string projectRoot)
    {
        var root = RequireProjectRoot(projectRoot);
        ProjectLayout.EnsureProjectFolders(root);
        var document = LoadDocument(root);
        var tags = new TagService(this).Load(root);
        var catalog = LoadCatalog(root, tags);
        var flow = new FlowService().LoadOrCreate(root);
        RefreshCatalogAgainstDisk(root, catalog, persist: true);

        PendingRollbackDocument? pending = null;
        var pendingPath = ProjectLayout.PendingRollbackPath(root);
        if (File.Exists(pendingPath))
        {
            pending = JsonFileStore.Read<PendingRollbackDocument>(pendingPath, "待套用回退標記");
            ApplyPendingRollback(root, document, catalog, tags, pending);
            pending = null;
            document = LoadDocument(root);
            tags = new TagService(this).Load(root);
            catalog = LoadCatalog(root, tags);
            flow = new FlowService().LoadOrCreate(root);
        }

        return new OpenProjectState
        {
            RootPath = root,
            Document = document,
            Catalog = catalog,
            Tags = tags,
            Flow = flow,
            PendingRollback = pending
        };
    }

    /// <summary>
    /// 只讀取專案，不套用待回退標記。供資訊顯示或測試檢查「尚未重開」狀態。
    /// </summary>
    public OpenProjectState Peek(string projectRoot)
    {
        var root = RequireProjectRoot(projectRoot);
        var document = LoadDocument(root);
        var tags = new TagService(this).Load(root);
        var catalog = LoadCatalog(root, tags);
        var flow = new FlowService().PeekOrDefault(root);
        RefreshCatalogAgainstDisk(root, catalog, persist: false);

        PendingRollbackDocument? pending = null;
        var pendingPath = ProjectLayout.PendingRollbackPath(root);
        if (File.Exists(pendingPath))
            pending = JsonFileStore.TryRead<PendingRollbackDocument>(pendingPath, "待套用回退標記", out _);

        return new OpenProjectState
        {
            RootPath = root,
            Document = document,
            Catalog = catalog,
            Tags = tags,
            Flow = flow,
            PendingRollback = pending
        };
    }

    public ProjectDocument LoadDocument(string projectRoot)
    {
        var path = ProjectLayout.ProjectDescriptorPath(projectRoot);
        var document = JsonFileStore.Read<ProjectDocument>(path, "專案描述檔");
        ProjectLayout.ValidateProjectDocument(document, path);
        return document;
    }

    public ImageCatalogDocument LoadCatalog(string projectRoot, TagCatalogDocument? tags = null)
    {
        var path = ProjectLayout.CatalogPath(projectRoot);
        if (!File.Exists(path))
        {
            var empty = new ImageCatalogDocument
            {
                Format = StudioFormat.ImageCatalogFormatId,
                FormatVersion = StudioFormat.CurrentFormatVersion
            };
            SaveCatalog(projectRoot, empty);
            return empty;
        }

        var catalog = JsonFileStore.Read<ImageCatalogDocument>(path, "影像清單");
        ProjectLayout.ValidateCatalog(catalog, path);
        CatalogNormalizer.NormalizeCatalog(catalog, tags);
        return catalog;
    }

    public void SaveDocument(string projectRoot, ProjectDocument document)
    {
        document.ModifiedUtc = _clock.UtcNow;
        JsonFileStore.Write(ProjectLayout.ProjectDescriptorPath(projectRoot), document);
    }

    public void SaveCatalog(string projectRoot, ImageCatalogDocument catalog)
    {
        JsonFileStore.Write(ProjectLayout.CatalogPath(projectRoot), catalog);
    }

    public void UpdateNotes(OpenProjectState project, string? notes)
    {
        project.Document.Notes = notes?.Trim() ?? "";
        SaveDocument(project.RootPath, project.Document);
    }

    /// <summary>
    /// 重新命名專案。顯示名稱與資料夾名稱會同步更新，並檢查衝突。
    /// </summary>
    public string Rename(OpenProjectState project, string newDisplayName)
    {
        var name = NameRules.ValidateDisplayName(newDisplayName, "專案");
        var newFolderName = NameRules.ToFolderName(name);
        var parent = Directory.GetParent(project.RootPath)?.FullName
            ?? throw new StudioException("無法判斷專案所在的父目錄。");
        var newRoot = Path.Combine(parent, newFolderName);

        if (!PathGuard.PathEquals(project.RootPath, newRoot))
        {
            if (Directory.Exists(newRoot) || File.Exists(newRoot))
                throw new StudioException($"重新命名失敗，目標資料夾已存在：{newRoot}");

            Directory.Move(project.RootPath, newRoot);
        }

        project.Document.Name = name;
        project.Document.FolderName = newFolderName;
        SaveDocument(newRoot, project.Document);
        return newRoot;
    }

    public ProjectInfo GetInfo(string projectRoot)
    {
        var state = Peek(projectRoot);
        var versions = new VersionService(_clock).List(state.RootPath);
        var thumbnail = ProjectLayout.ThumbnailPath(state.RootPath);

        return new ProjectInfo
        {
            Id = state.Document.Id,
            Name = state.Document.Name,
            FolderName = state.Document.FolderName,
            RootPath = state.RootPath,
            Notes = state.Document.Notes,
            CreatedUtc = state.Document.CreatedUtc,
            ModifiedUtc = state.Document.ModifiedUtc,
            ImageCount = state.Catalog.Images.Count,
            MissingImageCount = state.Catalog.Images.Count(i => i.IsMissing),
            VersionCount = versions.Count,
            TotalBytes = DirectorySize.ComputeBytes(state.RootPath),
            CacheBytes = DirectorySize.ComputeBytes(ProjectLayout.CacheDir(state.RootPath)),
            TempBytes = DirectorySize.ComputeBytes(ProjectLayout.TempDir(state.RootPath)),
            ThumbnailPath = File.Exists(thumbnail) ? thumbnail : null,
            HasPendingRollback = state.PendingRollback is not null,
            PendingRollbackVersionName = state.PendingRollback?.TargetVersionName
        };
    }

    /// <summary>
    /// 重掃 images/，標註缺檔、恢復重新出現的檔案，並收錄外部新增的支援影像。
    /// </summary>
    public ProjectRefreshResult Refresh(OpenProjectState project)
    {
        var result = new ProjectRefreshResult();
        var catalog = project.Catalog;
        var imagesDir = ProjectLayout.ImagesDir(project.RootPath);
        Directory.CreateDirectory(imagesDir);

        foreach (var image in catalog.Images)
        {
            var fullPath = ResolveImagePath(project.RootPath, image);
            bool exists = Imaging.Sources.ImagePathResolver.Exists(project.RootPath, image) &&
                          (File.Exists(fullPath) ||
                           string.Equals(image.SourceKind, "Https", StringComparison.OrdinalIgnoreCase));
            if (!exists && !image.IsMissing)
            {
                image.IsMissing = true;
                result.MissingMarkedCount++;
                result.Messages.Add($"缺檔：{image.FileName}");
            }
            else if (exists && image.IsMissing)
            {
                image.IsMissing = false;
                if (File.Exists(fullPath))
                {
                    image.FileSizeBytes = new FileInfo(fullPath).Length;
                    image.ContentHash = FileHash.ComputeSha256(fullPath);
                }
                result.RestoredCount++;
                result.Messages.Add($"已恢復：{image.FileName}");
            }
        }

        var knownNames = new HashSet<string>(catalog.Images.Select(i => i.FileName), PathGuard.PathComparer);
        foreach (var file in Directory.EnumerateFiles(imagesDir))
        {
            var fileName = Path.GetFileName(file);
            if (fileName.Equals(StudioFormat.ImageCatalogFileName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!Imaging.SupportedImageFormats.IsSupportedFile(fileName))
                continue;
            if (knownNames.Contains(fileName))
                continue;

            ImageDimensionReader.TryRead(file, out int width, out int height);
            var record = new ProjectImageRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                FileName = fileName,
                RelativePath = Path.Combine(StudioFormat.ImagesFolderName, fileName).Replace('\\', '/'),
                ContentHash = FileHash.ComputeSha256(file),
                FileSizeBytes = new FileInfo(file).Length,
                ImportedUtc = _clock.UtcNow,
                IsMissing = false,
                DisplayIndex = CatalogNormalizer.NextDisplayIndex(catalog),
                Width = width,
                Height = height,
                JudgmentStatus = JudgmentStatus.Unknown
            };
            catalog.Images.Add(record);
            knownNames.Add(fileName);
            result.ExternallyAddedCount++;
            result.Messages.Add($"發現外部新增影像：{fileName}");
        }

        SaveCatalog(project.RootPath, catalog);
        SaveDocument(project.RootPath, project.Document);
        result.CatalogCount = catalog.Images.Count;
        return result;
    }

    /// <summary>
    /// 刪除整個專案資料夾。呼叫端必須先完成二次確認，並傳入相符的專案名稱。
    /// </summary>
    public void Delete(string projectRoot, string confirmationName)
    {
        var state = Peek(projectRoot);
        if (!string.Equals(state.Document.Name, confirmationName?.Trim(), StringComparison.Ordinal))
            throw new StudioException("刪除確認名稱與專案名稱不符，已取消刪除。");

        try
        {
            Directory.Delete(state.RootPath, recursive: true);
        }
        catch (Exception ex)
        {
            throw new StudioException($"刪除專案失敗：{state.RootPath}\n{ex.Message}", ex);
        }
    }

    /// <summary>
    /// 依指定影像或第一張可用影像產生縮圖。實際解碼由 thumbnailWriter 完成。
    /// </summary>
    public async Task<string?> UpdateThumbnailAsync(
        OpenProjectState project,
        IProjectThumbnailWriter thumbnailWriter,
        string? imageId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(thumbnailWriter);

        ProjectImageRecord? source = null;
        if (!string.IsNullOrWhiteSpace(imageId))
        {
            source = project.Catalog.Images.FirstOrDefault(i => i.Id == imageId);
            if (source is null)
                throw new StudioException("找不到指定的縮圖來源影像。");
        }
        else
        {
            source = project.Catalog.Images.FirstOrDefault(i => !i.IsMissing);
        }

        if (source is null)
            return File.Exists(ProjectLayout.ThumbnailPath(project.RootPath))
                ? ProjectLayout.ThumbnailPath(project.RootPath)
                : null;

        var sourcePath = ResolveImagePath(project.RootPath, source);
        if (!File.Exists(sourcePath))
            throw new StudioException($"縮圖來源影像缺檔：{source.FileName}");

        var dest = ProjectLayout.ThumbnailPath(project.RootPath);
        await thumbnailWriter.WriteThumbnailAsync(sourcePath, dest, cancellationToken).ConfigureAwait(false);

        project.Document.ThumbnailRelativePath = StudioFormat.ThumbnailFileName;
        project.Document.ThumbnailSourceImageId = source.Id;
        SaveDocument(project.RootPath, project.Document);
        return dest;
    }

    public static string ResolveImagePath(string projectRoot, ProjectImageRecord image) =>
        Imaging.Sources.ImagePathResolver.ResolveReadablePath(projectRoot, image);

    internal void RefreshCatalogAgainstDisk(string projectRoot, ImageCatalogDocument catalog, bool persist)
    {
        foreach (var image in catalog.Images)
        {
            try
            {
                var fullPath = ResolveImagePath(projectRoot, image);
                image.IsMissing = !File.Exists(fullPath);
                if (!image.IsMissing && (image.Width <= 0 || image.Height <= 0) &&
                    ImageDimensionReader.TryRead(fullPath, out int width, out int height))
                {
                    image.Width = width;
                    image.Height = height;
                }
            }
            catch (StudioException)
            {
                image.IsMissing = true;
            }
        }

        if (persist)
            SaveCatalog(projectRoot, catalog);
    }

    private void ApplyPendingRollback(
        string projectRoot,
        ProjectDocument document,
        ImageCatalogDocument catalog,
        TagCatalogDocument tags,
        PendingRollbackDocument pending)
    {
        var versions = new VersionService(_clock);
        versions.ApplySnapshotToWorkingCopy(projectRoot, pending.TargetVersionId, document, catalog, tags);
        SaveCatalog(projectRoot, catalog);
        new TagService(this).Save(projectRoot, tags);
        document.CurrentVersionId = pending.TargetVersionId;
        SaveDocument(projectRoot, document);

        var pendingPath = ProjectLayout.PendingRollbackPath(projectRoot);
        if (File.Exists(pendingPath))
            File.Delete(pendingPath);
    }

    private static string RequireProjectRoot(string projectRoot)
    {
        var root = PathGuard.NormalizeRoot(projectRoot, "專案");
        if (!Directory.Exists(root))
            throw new StudioException($"找不到專案資料夾：{root}");

        var descriptor = ProjectLayout.ProjectDescriptorPath(root);
        if (!File.Exists(descriptor))
            throw new StudioException($"此資料夾不是有效的 VzAiStudio 專案（缺少 {StudioFormat.ProjectDescriptorFileName}）：{root}");

        return root;
    }
}
