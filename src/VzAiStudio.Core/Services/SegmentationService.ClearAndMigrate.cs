using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Services;

/// <summary>「清空此節點全部標注」的結果。</summary>
public sealed class ClearAllAnnotationsResult
{
    public int ClearedImageCount { get; init; }
    public string BackupDirectory { get; init; } = "";
}

public sealed partial class SegmentationService
{
    /// <summary>工程內存放標注備份的資料夾名稱。</summary>
    public const string BackupFolderName = "backup";

    /// <summary>開啟工程時，把各分割節點仍是舊預設紅色的類別遷移成綠色並寫回。單一節點失敗只記錄，不阻擋開啟。</summary>
    public int MigrateLegacyColors(OpenProjectState project, StudioLogService? log = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        int migrated = 0;
        foreach (var node in project.Flow.Nodes)
        {
            if (node.TypeId is not (SegmentTypeId or "unsuper-segment" or "el-unsuper-segment"))
                continue;
            try
            {
                var path = DocumentPath(project.RootPath, node.Id);
                if (!File.Exists(path))
                    continue;
                var document = JsonFileStore.Read<SegmentationAnnotationDocument>(path, "分割標注檔");
                ValidateFormat(document, path);
                if (document.Palette is null || !LabelPaletteService.MigrateLegacyColors(document.Palette))
                    continue;
                SaveDocument(project.RootPath, document);
                migrated++;
                log?.Info($"分割標籤顏色遷移：節點 {node.Id} 的舊預設紅色 {LabelPaletteService.LegacyDefaultDefectColor} 已改為綠色並寫回工程。");
            }
            catch (Exception ex)
            {
                log?.Warn($"分割標籤顏色遷移略過節點 {node.Id}：{ex.Message}");
            }
        }
        return migrated;
    }

    /// <summary>修改類別顏色並立即寫回工程的標籤設定。</summary>
    public void ChangeLabelColor(string projectRoot, SegmentationAnnotationDocument document, byte classId, string color)
    {
        ArgumentNullException.ThrowIfNull(document);
        LabelPaletteService.ChangeColor(document.Palette, classId, color);
        SaveDocument(projectRoot, document);
    }

    /// <summary>統計此節點有標注內容（含已標為 OK）的影像張數。</summary>
    public int CountAnnotatedImages(string projectRoot, SegmentationAnnotationDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, image) in document.Images)
        {
            if (image.Status != SegmentationImageStatus.Unlabeled || image.HasFocusLearning || image.HasIgnore ||
                image.Views.Values.Any(v => v.HasDefect || v.HasFocusLearning || v.HasIgnore))
                ids.Add(id);
        }

        // 磁碟上有內容、但紀錄沒寫到的遮罩也算進去。
        var masks = Path.Combine(NodeDir(projectRoot, document.NodeId), "masks");
        if (Directory.Exists(masks))
        {
            foreach (var dir in Directory.GetDirectories(masks))
            {
                var id = Path.GetFileName(dir);
                if (ids.Contains(id))
                    continue;
                foreach (var file in Directory.GetFiles(dir))
                {
                    if (!IsMaskFile(file))
                        continue;
                    bool hasContent;
                    try { hasContent = InspectLayer(file, file.EndsWith(StudioFormat.DefectMaskSuffix, StringComparison.OrdinalIgnoreCase)) is { Blank: false }; }
                    catch (Exception) { hasContent = true; }
                    if (hasContent) { ids.Add(id); break; }
                }
            }
        }
        return ids.Count;
    }

    /// <summary>
    /// 先把整個 labels/{節點} 資料夾備份到 {工程}/backup/labels-{節點}-{時間}/，確認備份完整後才清空全部影像標注。
    /// 類別定義與顏色保留。備份失敗會擲出例外，不刪除任何內容。
    /// </summary>
    public ClearAllAnnotationsResult ClearAllAnnotations(string projectRoot, SegmentationAnnotationDocument document, StudioLogService? log = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        var nodeId = ValidateId(document.NodeId, "分割節點識別碼");
        int count = CountAnnotatedImages(projectRoot, document);
        SaveDocument(projectRoot, document);

        var source = NodeDir(projectRoot, nodeId);
        var backup = AllocateBackupDirectory(projectRoot, nodeId);

        CopyAndVerify(source, backup);

        try
        {
            var masks = Path.Combine(source, "masks");
            if (Directory.Exists(masks))
            {
                foreach (var file in Directory.GetFiles(masks, "*", SearchOption.AllDirectories))
                    if (IsMaskFile(file))
                        File.Delete(file);
                foreach (var dir in Directory.GetDirectories(masks))
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                        Directory.Delete(dir);
            }

            foreach (var image in document.Images.Values)
            {
                image.Status = SegmentationImageStatus.Unlabeled;
                image.HasFocusLearning = false;
                image.HasIgnore = false;
                image.Views.Clear();
            }
            SaveDocument(projectRoot, document);
        }
        catch (Exception ex)
        {
            log?.Error("清空全部標注", $"節點 {nodeId} 清空時發生錯誤，清空前的備份在 {backup}", ex);
            throw new StudioException($"清空標注時發生錯誤：{ex.Message}。清空前的備份在 {backup}");
        }

        log?.Info($"清空全部標注：工程 {projectRoot}，節點 {nodeId}，共清空 {count} 張影像的標注。備份位置：{backup}");
        return new ClearAllAnnotationsResult { ClearedImageCount = count, BackupDirectory = backup };
    }

    /// <summary>
    /// 先把整個 labels/{節點} 備份到 {工程}/backup/labels-{節點}-{時間}/（與清空全部相同機制與位置），
    /// 確認備份完整後才清除指定影像的標注。未列入的影像保持不變。
    /// </summary>
    public ClearAllAnnotationsResult ClearSelectedAnnotations(
        string projectRoot,
        SegmentationAnnotationDocument document,
        IReadOnlyList<string> imageIds,
        StudioLogService? log = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(imageIds);
        var nodeId = ValidateId(document.NodeId, "分割節點識別碼");
        var ids = imageIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => ValidateId(id, "影像識別碼"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (ids.Count == 0)
            throw new StudioException("沒有選取任何影像，無法清除標注。");

        SaveDocument(projectRoot, document);
        var source = NodeDir(projectRoot, nodeId);
        var backup = AllocateBackupDirectory(projectRoot, nodeId);
        CopyAndVerify(source, backup);

        try
        {
            foreach (var imageId in ids)
                ClearOneImageAnnotations(projectRoot, document, imageId);
            SaveDocument(projectRoot, document);
        }
        catch (Exception ex)
        {
            log?.Error("清除選中圖片標注", $"節點 {nodeId} 清除時發生錯誤，清除前的備份在 {backup}", ex);
            throw new StudioException($"清除選中圖片標注時發生錯誤：{ex.Message}。清除前的備份在 {backup}");
        }

        log?.Info($"清除選中圖片標注：工程 {projectRoot}，節點 {nodeId}，共清除 {ids.Count} 張影像的標注。備份位置：{backup}");
        return new ClearAllAnnotationsResult { ClearedImageCount = ids.Count, BackupDirectory = backup };
    }

    /// <summary>從清除前的 backup 資料夾還原指定影像的標注與遮罩。其他影像不改動。</summary>
    public void RestoreSelectedAnnotationsFromBackup(
        string projectRoot,
        SegmentationAnnotationDocument document,
        string backupDirectory,
        IReadOnlyList<string> imageIds,
        StudioLogService? log = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(imageIds);
        if (string.IsNullOrWhiteSpace(backupDirectory) || !Directory.Exists(backupDirectory))
            throw new StudioException("找不到清除前的標注備份，無法還原。");

        var backupDocPath = Path.Combine(backupDirectory, StudioFormat.SegmentationDocumentFileName);
        if (!File.Exists(backupDocPath))
            throw new StudioException("備份資料夾缺少分割標注檔，無法還原。");

        var backupDoc = JsonFileStore.Read<SegmentationAnnotationDocument>(backupDocPath, "備份分割標注檔");
        ValidateFormat(backupDoc, backupDocPath);

        foreach (var rawId in imageIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var imageId = ValidateId(rawId, "影像識別碼");
            var liveMaskDir = Path.Combine(NodeDir(projectRoot, document.NodeId), "masks", imageId);
            var backupMaskDir = Path.Combine(backupDirectory, "masks", imageId);
            if (Directory.Exists(liveMaskDir))
                Directory.Delete(liveMaskDir, recursive: true);
            if (Directory.Exists(backupMaskDir))
            {
                Directory.CreateDirectory(liveMaskDir);
                foreach (var file in Directory.GetFiles(backupMaskDir))
                    File.Copy(file, Path.Combine(liveMaskDir, Path.GetFileName(file)), overwrite: true);
            }

            if (backupDoc.Images.TryGetValue(imageId, out var backupImage))
                document.Images[imageId] = CloneImageRecord(backupImage);
            else
                document.Images.Remove(imageId);
        }

        SaveDocument(projectRoot, document);
        log?.Info($"已從備份還原 {imageIds.Count} 張影像的標注。備份位置：{backupDirectory}");
    }

    private string AllocateBackupDirectory(string projectRoot, string nodeId)
    {
        var baseName = Path.Combine(projectRoot, BackupFolderName, $"labels-{nodeId}-{DateTime.Now:yyyyMMdd-HHmmss}");
        var backup = baseName;
        for (int i = 2; Directory.Exists(backup); i++)
            backup = $"{baseName}-{i}";
        return backup;
    }

    private void ClearOneImageAnnotations(string projectRoot, SegmentationAnnotationDocument document, string imageId)
    {
        var maskDir = Path.Combine(NodeDir(projectRoot, document.NodeId), "masks", imageId);
        if (Directory.Exists(maskDir))
        {
            foreach (var file in Directory.GetFiles(maskDir))
            {
                if (IsMaskFile(file))
                    File.Delete(file);
            }
            if (!Directory.EnumerateFileSystemEntries(maskDir).Any())
                Directory.Delete(maskDir);
        }

        if (!document.Images.TryGetValue(imageId, out var image))
            return;
        image.Status = SegmentationImageStatus.Unlabeled;
        image.HasFocusLearning = false;
        image.HasIgnore = false;
        image.Views.Clear();
    }

    private static SegmentationImageRecord CloneImageRecord(SegmentationImageRecord source)
    {
        var clone = new SegmentationImageRecord
        {
            ImageId = source.ImageId,
            Status = source.Status,
            HasFocusLearning = source.HasFocusLearning,
            HasIgnore = source.HasIgnore
        };
        foreach (var (viewId, view) in source.Views)
        {
            clone.Views[viewId] = new SegmentationViewRecord
            {
                ViewId = view.ViewId,
                Width = view.Width,
                Height = view.Height,
                HasDefect = view.HasDefect,
                HasFocusLearning = view.HasFocusLearning,
                HasIgnore = view.HasIgnore,
                ViewCx = view.ViewCx,
                ViewCy = view.ViewCy,
                ViewWidth = view.ViewWidth,
                ViewHeight = view.ViewHeight,
                ViewAngleDeg = view.ViewAngleDeg
            };
        }
        return clone;
    }

    private static bool IsMaskFile(string file) =>
        file.EndsWith(StudioFormat.DefectMaskSuffix, StringComparison.OrdinalIgnoreCase) ||
        file.EndsWith(StudioFormat.FocusMaskSuffix, StringComparison.OrdinalIgnoreCase) ||
        file.EndsWith(StudioFormat.IgnoreMaskSuffix, StringComparison.OrdinalIgnoreCase);

    private static void CopyAndVerify(string source, string destination)
    {
        try
        {
            Directory.CreateDirectory(destination);
            foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, dir)));
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(destination, Path.GetRelativePath(source, file));
                File.Copy(file, target, overwrite: false);
                if (!File.ReadAllBytes(file).AsSpan().SequenceEqual(File.ReadAllBytes(target)))
                    throw new IOException("備份內容與原檔不一致：" + file);
            }
        }
        catch (Exception ex)
        {
            try { if (Directory.Exists(destination)) Directory.Delete(destination, true); } catch { /* 清不掉不完整的備份不影響原檔 */ }
            throw new StudioException("備份失敗，沒有清空任何標注：" + ex.Message);
        }
    }
}
