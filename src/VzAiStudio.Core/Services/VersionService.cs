using VzAiStudio.Core.Abstractions;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 專案版本快照：儲存、列出、編輯、刪除，以及「回退後重開才生效」的待套用流程。
/// </summary>
public sealed class VersionService
{
    private readonly IClock _clock;

    public VersionService(IClock? clock = null)
    {
        _clock = clock ?? new SystemClock();
    }

    public IReadOnlyList<VersionListItem> List(string projectRoot)
    {
        var versionsDir = ProjectLayout.VersionsDir(projectRoot);
        if (!Directory.Exists(versionsDir))
            return Array.Empty<VersionListItem>();

        var items = new List<VersionListItem>();
        foreach (var dir in Directory.GetDirectories(versionsDir))
        {
            var id = Path.GetFileName(dir);
            if (id.Equals(StudioFormat.VersionBlobsFolderName, StringComparison.OrdinalIgnoreCase))
                continue;

            var descriptor = Path.Combine(dir, StudioFormat.VersionDescriptorFileName);
            if (!File.Exists(descriptor))
                continue;

            try
            {
                var doc = JsonFileStore.Read<VersionDocument>(descriptor, "版本描述檔");
                items.Add(new VersionListItem
                {
                    Id = doc.Id,
                    Name = doc.Name,
                    Notes = doc.Notes ?? "",
                    CreatedUtc = doc.CreatedUtc,
                    ImageCount = doc.Images?.Count ?? 0
                });
            }
            catch (StudioException)
            {
                items.Add(new VersionListItem
                {
                    Id = id,
                    Name = $"（損毀版本）{id}",
                    Notes = "版本描述檔無法讀取",
                    CreatedUtc = DateTimeOffset.MinValue,
                    ImageCount = 0
                });
            }
        }

        return items.OrderByDescending(i => i.CreatedUtc).ToList();
    }

    public VersionDocument Load(string projectRoot, string versionId)
    {
        var path = ProjectLayout.VersionDescriptorPath(projectRoot, versionId);
        var document = JsonFileStore.Read<VersionDocument>(path, "版本描述檔");
        if (!string.Equals(document.Format, StudioFormat.VersionFormatId, StringComparison.OrdinalIgnoreCase))
            throw new StudioException($"版本描述檔格式不符：{path}");
        document.Images ??= new List<VersionImageRecord>();
        document.LabelRelativePaths ??= new List<string>();
        document.Tags ??= new List<TagDefinition>();
        document.Notes ??= "";
        foreach (var image in document.Images)
        {
            image.TagIds ??= new List<string>();
            image.Notes ??= "";
        }
        return document;
    }

    /// <summary>
    /// 將目前工作狀態儲存為版本快照。影像以內容雜湊存入 blobs，避免重複佔空間。
    /// </summary>
    public VersionDocument SaveCurrent(OpenProjectState project, string versionName, string? notes = null)
    {
        var name = NameRules.ValidateDisplayName(versionName, "版本");
        var existing = List(project.RootPath);
        if (existing.Any(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase) && !v.Name.StartsWith("（損毀版本）", StringComparison.Ordinal)))
            throw new StudioException($"版本名稱重複：{name}");

        var versionId = Guid.NewGuid().ToString("N");
        var versionDir = ProjectLayout.VersionDir(project.RootPath, versionId);
        Directory.CreateDirectory(versionDir);
        Directory.CreateDirectory(Path.Combine(versionDir, StudioFormat.VersionLabelsFolderName));

        var snapshot = new VersionDocument
        {
            Format = StudioFormat.VersionFormatId,
            FormatVersion = StudioFormat.CurrentFormatVersion,
            Id = versionId,
            Name = name,
            Notes = notes?.Trim() ?? "",
            CreatedUtc = _clock.UtcNow,
            ProjectId = project.Document.Id,
            ProjectName = project.Document.Name,
            ProjectNotes = project.Document.Notes ?? ""
        };

        foreach (var image in project.Catalog.Images)
        {
            var sourcePath = ProjectService.ResolveImagePath(project.RootPath, image);
            if (!File.Exists(sourcePath))
                throw new StudioException($"無法儲存版本，影像缺檔：{image.FileName}");

            var hash = string.IsNullOrWhiteSpace(image.ContentHash)
                ? FileHash.ComputeSha256(sourcePath)
                : image.ContentHash;
            var blobPath = ProjectLayout.BlobPath(project.RootPath, hash);
            Directory.CreateDirectory(Path.GetDirectoryName(blobPath)!);
            if (!File.Exists(blobPath))
                AtomicFileWriter.CopyFileAtomic(sourcePath, blobPath);

            var blobRelative = Path.GetRelativePath(project.RootPath, blobPath).Replace('\\', '/');
            snapshot.Images.Add(new VersionImageRecord
            {
                Id = image.Id,
                FileName = image.FileName,
                ContentHash = hash,
                BlobRelativePath = blobRelative,
                OriginalSourcePath = image.OriginalSourcePath,
                FileSizeBytes = image.FileSizeBytes > 0 ? image.FileSizeBytes : new FileInfo(sourcePath).Length,
                DisplayIndex = image.DisplayIndex,
                Width = image.Width,
                Height = image.Height,
                TagIds = image.TagIds?.ToList() ?? [],
                JudgmentStatus = image.JudgmentStatus,
                Notes = image.Notes ?? "",
                ExternalSource = image.ExternalSource,
                ImportedUtc = image.ImportedUtc
            });
        }

        snapshot.Tags = CloneTags(project.Tags);
        new SegmentationService().SyncWithFlow(project);
        new DetectionService().SyncWithFlow(project);
        new ClassificationService().SyncWithFlow(project);
        new LocationService().SyncWithFlow(project);
        new GeometricMatchService().SyncWithFlow(project);
        new AssemblyCheckService().SyncWithFlow(project);
        new OcrService().SyncWithFlow(project);
        new UnsupervisedSegService().SyncWithFlow(project);
        new UnsupervisedClsService().SyncWithFlow(project);
        new ElLightweightService().SyncWithFlow(project);
        new VlmDetectionService().SyncWithFlow(project);
        CopyLabelsSnapshot(project.RootPath, versionDir, snapshot);
        CopyFlowSnapshot(project, versionId);
        CopyViewsSnapshot(project, versionId);
        CopyModelsSnapshot(project, versionId);
        CopyJudgmentsSnapshot(project, versionId);
        CopyToolsSnapshot(project, versionId);
        JsonFileStore.Write(ProjectLayout.VersionTagCatalogPath(project.RootPath, versionId), new TagCatalogDocument
        {
            Format = StudioFormat.TagCatalogFormatId,
            FormatVersion = StudioFormat.CurrentFormatVersion,
            Tags = CloneTags(project.Tags)
        });
        JsonFileStore.Write(ProjectLayout.VersionDescriptorPath(project.RootPath, versionId), snapshot);

        project.Document.CurrentVersionId = versionId;
        new ProjectService(_clock).SaveDocument(project.RootPath, project.Document);
        return snapshot;
    }

    /// <summary>
    /// 要求回到指定版本。只寫入待套用標記，不覆蓋目前工作記憶。
    /// </summary>
    public RollbackRequestResult RequestRollback(OpenProjectState project, string versionId)
    {
        var version = Load(project.RootPath, versionId);
        var pending = new PendingRollbackDocument
        {
            Format = StudioFormat.PendingRollbackFormatId,
            FormatVersion = StudioFormat.CurrentFormatVersion,
            TargetVersionId = version.Id,
            TargetVersionName = version.Name,
            RequestedUtc = _clock.UtcNow
        };
        JsonFileStore.Write(ProjectLayout.PendingRollbackPath(project.RootPath), pending);
        project.PendingRollback = pending;

        return new RollbackRequestResult
        {
            TargetVersionId = version.Id,
            TargetVersionName = version.Name,
            Message = $"已記錄回退至版本「{version.Name}」。目前工作內容尚未被覆蓋，請關閉並重新開啟專案後才會生效。"
        };
    }

    /// <summary>
    /// 回溯至最近一次儲存的版本。
    /// </summary>
    public RollbackRequestResult RequestRollbackToLatest(OpenProjectState project)
    {
        var latest = List(project.RootPath).FirstOrDefault(v => !v.Name.StartsWith("（損毀版本）", StringComparison.Ordinal));
        if (latest is null)
            throw new StudioException("目前專案沒有可回溯的版本。");
        return RequestRollback(project, latest.Id);
    }

    public void UpdateMetadata(string projectRoot, string versionId, string newName, string? notes)
    {
        var name = NameRules.ValidateDisplayName(newName, "版本");
        var document = Load(projectRoot, versionId);
        var others = List(projectRoot).Where(v => v.Id != versionId);
        if (others.Any(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new StudioException($"版本名稱重複：{name}");

        document.Name = name;
        document.Notes = notes?.Trim() ?? "";
        JsonFileStore.Write(ProjectLayout.VersionDescriptorPath(projectRoot, versionId), document);
    }

    /// <summary>
    /// 刪除指定版本資料夾。不會刪除仍被其他版本引用的 blob，也不會動到目前工作影像與標注。
    /// </summary>
    public void Delete(string projectRoot, string versionId, string confirmationName)
    {
        var document = Load(projectRoot, versionId);
        if (!string.Equals(document.Name, confirmationName?.Trim(), StringComparison.Ordinal))
            throw new StudioException("刪除確認名稱與版本名稱不符，已取消刪除。");

        var versionDir = ProjectLayout.VersionDir(projectRoot, versionId);
        Directory.Delete(versionDir, recursive: true);
        CollectUnreferencedBlobs(projectRoot);
    }

    /// <summary>
    /// 將版本快照寫回目前工作複本。僅應在重開專案套用待回退標記時呼叫。
    /// </summary>
    internal void ApplySnapshotToWorkingCopy(
        string projectRoot,
        string versionId,
        ProjectDocument document,
        ImageCatalogDocument catalog,
        TagCatalogDocument tags)
    {
        var snapshot = Load(projectRoot, versionId);
        var imagesDir = ProjectLayout.ImagesDir(projectRoot);
        Directory.CreateDirectory(imagesDir);

        var restored = new List<ProjectImageRecord>();
        var keepNames = new HashSet<string>(PathGuard.PathComparer);

        foreach (var image in snapshot.Images)
        {
            var blobPath = PathGuard.ResolveInside(projectRoot, image.BlobRelativePath, "版本 blob 相對路徑");
            if (!File.Exists(blobPath))
                throw new StudioException($"版本快照缺少影像內容，無法回復：{image.FileName}");

            var destPath = PathGuard.ResolveInside(imagesDir, image.FileName, "回復影像檔名");
            AtomicFileWriter.CopyFileAtomic(blobPath, destPath);
            keepNames.Add(image.FileName);

            restored.Add(new ProjectImageRecord
            {
                Id = image.Id,
                FileName = image.FileName,
                RelativePath = Path.Combine(StudioFormat.ImagesFolderName, image.FileName).Replace('\\', '/'),
                ContentHash = image.ContentHash,
                OriginalSourcePath = image.OriginalSourcePath,
                SourceAddress = destPath,
                SourceKind = "LocalPath",
                FileSizeBytes = image.FileSizeBytes,
                ImportedUtc = image.ImportedUtc == default ? _clock.UtcNow : image.ImportedUtc,
                IsMissing = false,
                DisplayIndex = image.DisplayIndex,
                Width = image.Width,
                Height = image.Height,
                TagIds = image.TagIds?.ToList() ?? [],
                JudgmentStatus = image.JudgmentStatus,
                Notes = image.Notes ?? "",
                ExternalSource = image.ExternalSource
            });
        }

        foreach (var file in Directory.GetFiles(imagesDir))
        {
            var fileName = Path.GetFileName(file);
            if (fileName.Equals(StudioFormat.ImageCatalogFileName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!keepNames.Contains(fileName))
                File.Delete(file);
        }

        catalog.Images = restored;
        RestoreLabelsSnapshot(projectRoot, versionId, snapshot);
        RestoreTagsSnapshot(projectRoot, versionId, snapshot, tags);
        RestoreFlowSnapshot(projectRoot, versionId);
        RestoreViewsSnapshot(projectRoot, versionId);
        RestoreModelsSnapshot(projectRoot, versionId);
        RestoreJudgmentsSnapshot(projectRoot, versionId);
        RestoreToolsSnapshot(projectRoot, versionId);
        CatalogNormalizer.NormalizeCatalog(catalog, tags);

        document.Name = string.IsNullOrWhiteSpace(snapshot.ProjectName) ? document.Name : snapshot.ProjectName;
        document.Notes = snapshot.ProjectNotes ?? "";
        document.CurrentVersionId = snapshot.Id;
    }

    /// <summary>
    /// 把目前工作流程圖寫入版本目錄。若工作複本尚無流程檔，先建立預設輸入節點再快照。
    /// </summary>
    private static void CopyFlowSnapshot(OpenProjectState project, string versionId)
    {
        var flows = new FlowService();
        var flow = project.Flow ?? flows.LoadOrCreate(project.RootPath);
        flows.Save(project.RootPath, flow);
        JsonFileStore.Write(ProjectLayout.VersionFlowPath(project.RootPath, versionId), Flow.FlowGraph.Clone(flow));
    }

    /// <summary>
    /// 回退重開時還原流程圖。舊版本若沒有流程快照，恢復成只含輸入節點的預設流程，避免沿用回退前的節點。
    /// </summary>
    private static void RestoreFlowSnapshot(string projectRoot, string versionId)
    {
        var versionFlowPath = ProjectLayout.VersionFlowPath(projectRoot, versionId);
        var flows = new FlowService();
        if (File.Exists(versionFlowPath))
        {
            var snapshot = JsonFileStore.Read<Flow.FlowDocument>(versionFlowPath, "版本流程圖快照");
            FlowService.ValidateFormat(snapshot, versionFlowPath);
            flows.Save(projectRoot, snapshot);
            return;
        }

        flows.Save(projectRoot, Flow.FlowGraph.CreateDefault());
    }

    /// <summary>
    /// 把目前工作 views/ 目錄寫入版本快照。舊專案沒有 views/ 時寫入空目錄，不報錯。
    /// </summary>
    private static void CopyViewsSnapshot(OpenProjectState project, string versionId)
    {
        var converters = new ViewConverterService();
        converters.SyncWithFlow(project);
        var sourceDir = ProjectLayout.ViewsDir(project.RootPath);
        var destDir = ProjectLayout.VersionViewsDir(project.RootPath, versionId);
        Directory.CreateDirectory(destDir);
        if (!Directory.Exists(sourceDir))
            return;

        foreach (var file in Directory.GetFiles(sourceDir, "*" + StudioFormat.ViewFileSuffix))
        {
            var dest = Path.Combine(destDir, Path.GetFileName(file));
            File.Copy(file, dest, overwrite: true);
        }
    }

    /// <summary>
    /// 回退重開時還原 views/。舊版本若沒有視圖快照，清空目前 views/，之後開啟轉換器會重建預設整張圖視圖。
    /// </summary>
    private static void RestoreViewsSnapshot(string projectRoot, string versionId)
    {
        var viewsDir = ProjectLayout.ViewsDir(projectRoot);
        if (Directory.Exists(viewsDir))
        {
            foreach (var file in Directory.GetFiles(viewsDir, "*" + StudioFormat.ViewFileSuffix))
                File.Delete(file);
        }
        else
        {
            Directory.CreateDirectory(viewsDir);
        }

        var snapshotDir = ProjectLayout.VersionViewsDir(projectRoot, versionId);
        if (!Directory.Exists(snapshotDir))
            return;

        foreach (var file in Directory.GetFiles(snapshotDir, "*" + StudioFormat.ViewFileSuffix))
        {
            var dest = Path.Combine(viewsDir, Path.GetFileName(file));
            File.Copy(file, dest, overwrite: true);
        }
    }

    /// <summary>把目前 models/ 寫入版本快照。舊專案沒有 models/ 時寫入空目錄。</summary>
    private static void CopyModelsSnapshot(OpenProjectState project, string versionId)
    {
        var training = new Training.SegmentationTrainingService();
        training.SyncWithFlow(project);
        new DetectionService().SyncWithFlow(project);
        new ClassificationService().SyncWithFlow(project);
        new Training.DetectionTrainingService().SyncWithFlow(project);
        new Training.ClassificationTrainingService().SyncWithFlow(project);
        new LocationService().SyncWithFlow(project);
        new GeometricMatchService().SyncWithFlow(project);
        new AssemblyCheckService().SyncWithFlow(project);
        new OcrService().SyncWithFlow(project);
        new Training.LocationTrainingService().SyncWithFlow(project);
        new Training.OcrTrainingService().SyncWithFlow(project);
        new UnsupervisedSegService().SyncWithFlow(project);
        new UnsupervisedClsService().SyncWithFlow(project);
        new ElLightweightService().SyncWithFlow(project);
        new Training.UnsupervisedSegTrainingService().SyncWithFlow(project);
        new Training.UnsupervisedClsTrainingService().SyncWithFlow(project);
        new VlmDetectionService().SyncWithFlow(project);
        new Training.VlmTrainingService().SyncWithFlow(project);
        var sourceDir = ProjectLayout.ModelsDir(project.RootPath);
        var destDir = ProjectLayout.VersionModelsDir(project.RootPath, versionId);
        Directory.CreateDirectory(destDir);
        if (!Directory.Exists(sourceDir))
            return;
        CopyDirectoryContents(sourceDir, destDir);
    }

    /// <summary>把目前 judgments/ 寫入版本快照。舊專案沒有綜合判定檔時寫入空目錄。</summary>
    private static void CopyJudgmentsSnapshot(OpenProjectState project, string versionId)
    {
        new JudgmentService().SyncWithFlow(project);
        var sourceDir = JudgmentService.JudgmentsDir(project.RootPath);
        var destDir = Path.Combine(ProjectLayout.VersionDir(project.RootPath, versionId), StudioFormat.JudgmentsFolderName);
        Directory.CreateDirectory(destDir);
        if (!Directory.Exists(sourceDir))
            return;
        CopyDirectoryContents(sourceDir, destDir);
    }

    /// <summary>回退重開時還原 judgments/。舊版本沒有綜合判定快照時清空目前 judgments/。</summary>
    private static void RestoreJudgmentsSnapshot(string projectRoot, string versionId)
    {
        var judgmentsDir = JudgmentService.JudgmentsDir(projectRoot);
        if (Directory.Exists(judgmentsDir))
            Directory.Delete(judgmentsDir, recursive: true);
        Directory.CreateDirectory(judgmentsDir);

        var snapshotDir = Path.Combine(ProjectLayout.VersionDir(projectRoot, versionId), StudioFormat.JudgmentsFolderName);
        if (!Directory.Exists(snapshotDir))
            return;
        CopyDirectoryContents(snapshotDir, judgmentsDir);
    }

    /// <summary>把目前 tools/ 寫入版本快照。舊專案沒有傳統視覺設定時寫入空目錄。</summary>
    private static void CopyToolsSnapshot(OpenProjectState project, string versionId)
    {
        new VisionToolService().SyncWithFlow(project);
        var sourceDir = VisionToolService.ToolsDir(project.RootPath);
        var destDir = Path.Combine(ProjectLayout.VersionDir(project.RootPath, versionId), StudioFormat.ToolsFolderName);
        Directory.CreateDirectory(destDir);
        if (!Directory.Exists(sourceDir))
            return;
        CopyDirectoryContents(sourceDir, destDir);
    }

    /// <summary>回退重開時還原 tools/。舊版本沒有傳統視覺快照時清空目前 tools/。</summary>
    private static void RestoreToolsSnapshot(string projectRoot, string versionId)
    {
        var toolsDir = VisionToolService.ToolsDir(projectRoot);
        if (Directory.Exists(toolsDir))
            Directory.Delete(toolsDir, recursive: true);
        Directory.CreateDirectory(toolsDir);

        var snapshotDir = Path.Combine(ProjectLayout.VersionDir(projectRoot, versionId), StudioFormat.ToolsFolderName);
        if (!Directory.Exists(snapshotDir))
            return;
        CopyDirectoryContents(snapshotDir, toolsDir);
    }

    /// <summary>回退重開時還原 models/。舊版本沒有模型快照時清空目前 models/。</summary>
    private static void RestoreModelsSnapshot(string projectRoot, string versionId)
    {
        var modelsDir = ProjectLayout.ModelsDir(projectRoot);
        if (Directory.Exists(modelsDir))
        {
            if (!VzAiStudio.Runtime.StudioAppPaths.CanRecursivelyDelete(modelsDir))
                throw new StudioException("拒絕刪除使用者資料目錄中的 models：" + modelsDir);
            Directory.Delete(modelsDir, recursive: true);
        }
        Directory.CreateDirectory(modelsDir);

        var snapshotDir = ProjectLayout.VersionModelsDir(projectRoot, versionId);
        if (!Directory.Exists(snapshotDir))
            return;
        CopyDirectoryContents(snapshotDir, modelsDir);
    }

    private static void CopyDirectoryContents(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in DirectorySize.EnumerateFilesSafe(sourceDir))
        {
            var relative = Path.GetRelativePath(sourceDir, file);
            if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(s => s is "." or ".."))
                continue;
            var dest = Path.Combine(destDir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }
    }

    private static List<TagDefinition> CloneTags(TagCatalogDocument? tags)
    {
        return (tags?.Tags ?? []).Select(t => new TagDefinition
        {
            Id = t.Id,
            Kind = t.Kind,
            Name = t.Name,
            Color = t.Color,
            HotkeySlot = t.HotkeySlot
        }).ToList();
    }

    private static void RestoreTagsSnapshot(
        string projectRoot,
        string versionId,
        VersionDocument snapshot,
        TagCatalogDocument tags)
    {
        var versionTagsPath = ProjectLayout.VersionTagCatalogPath(projectRoot, versionId);
        TagCatalogDocument restored;
        if (File.Exists(versionTagsPath))
        {
            restored = JsonFileStore.Read<TagCatalogDocument>(versionTagsPath, "版本 Tag 快照");
            TagService.Validate(restored, versionTagsPath);
        }
        else
        {
            restored = TagService.CreateEmpty();
            restored.Tags = CloneTags(new TagCatalogDocument { Tags = snapshot.Tags ?? [] });
        }

        CatalogNormalizer.NormalizeTags(restored);
        tags.Format = restored.Format;
        tags.FormatVersion = restored.FormatVersion;
        tags.Tags = restored.Tags;
    }

    private static void CopyLabelsSnapshot(string projectRoot, string versionDir, VersionDocument snapshot)
    {
        var labelsDir = ProjectLayout.LabelsDir(projectRoot);
        var destDir = Path.Combine(versionDir, StudioFormat.VersionLabelsFolderName);
        Directory.CreateDirectory(destDir);
        if (!Directory.Exists(labelsDir))
            return;

        foreach (var file in DirectorySize.EnumerateFilesSafe(labelsDir))
        {
            var relative = Path.GetRelativePath(labelsDir, file);
            if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(s => s is "." or ".."))
                continue;

            var dest = Path.Combine(destDir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
            snapshot.LabelRelativePaths.Add(relative.Replace('\\', '/'));
        }
    }

    private static void RestoreLabelsSnapshot(string projectRoot, string versionId, VersionDocument snapshot)
    {
        var labelsDir = ProjectLayout.LabelsDir(projectRoot);
        if (Directory.Exists(labelsDir))
        {
            foreach (var file in Directory.GetFiles(labelsDir, "*", SearchOption.AllDirectories))
                File.Delete(file);
            foreach (var dir in Directory.GetDirectories(labelsDir))
                Directory.Delete(dir, recursive: true);
        }
        else
        {
            Directory.CreateDirectory(labelsDir);
        }

        var snapshotLabels = Path.Combine(ProjectLayout.VersionDir(projectRoot, versionId), StudioFormat.VersionLabelsFolderName);
        if (!Directory.Exists(snapshotLabels))
            return;

        foreach (var relative in snapshot.LabelRelativePaths)
        {
            var source = PathGuard.ResolveInside(snapshotLabels, relative, "版本標注相對路徑");
            if (!File.Exists(source))
                continue;
            var dest = PathGuard.ResolveInside(labelsDir, relative, "標注相對路徑");
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(source, dest, overwrite: true);
        }
    }

    private void CollectUnreferencedBlobs(string projectRoot)
    {
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in List(projectRoot))
        {
            if (item.Name.StartsWith("（損毀版本）", StringComparison.Ordinal))
                continue;
            try
            {
                var doc = Load(projectRoot, item.Id);
                foreach (var image in doc.Images)
                    referenced.Add(image.ContentHash);
            }
            catch (StudioException)
            {
                // 損毀版本不參與垃圾回收判斷，避免誤刪仍可能被修復的 blob。
                return;
            }
        }

        var blobsDir = ProjectLayout.BlobsDir(projectRoot);
        if (!Directory.Exists(blobsDir))
            return;

        foreach (var file in DirectorySize.EnumerateFilesSafe(blobsDir))
        {
            var hash = Path.GetFileName(file);
            if (!referenced.Contains(hash))
            {
                try { File.Delete(file); } catch { /* 忽略單一 blob 刪除失敗 */ }
            }
        }
    }
}
