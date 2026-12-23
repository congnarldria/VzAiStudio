using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 分割標注讀寫。每個分割節點對應 labels/{nodeId}/。
/// 舊專案沒有 labels/ 時不報錯。刪除節點時封存，Undo 可還原。
/// </summary>
public sealed class SegmentationService
{
    public const string SegmentTypeId = "segment";

    public static string NodeDir(string projectRoot, string nodeId)
    {
        var safeId = ValidateId(nodeId, "分割節點識別碼");
        return PathGuard.ResolveInside(ProjectLayout.LabelsDir(projectRoot), safeId, "分割節點識別碼");
    }

    public static string DocumentPath(string projectRoot, string nodeId) =>
        Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.SegmentationDocumentFileName);

    public static string MaskPath(string projectRoot, string nodeId, string imageId, string viewId, string layerSuffix)
    {
        var image = ValidateId(imageId, "影像識別碼");
        var view = ValidateId(viewId, "視圖識別碼");
        var dir = Path.Combine(NodeDir(projectRoot, nodeId), "masks", image);
        return PathGuard.ResolveInside(dir, view + layerSuffix, "視圖遮罩檔名");
    }

    public static string DeletedArchiveDir(string projectRoot, string nodeId)
    {
        var safeId = ValidateId(nodeId, "分割節點識別碼");
        var dir = Path.Combine(ProjectLayout.TempDir(projectRoot), StudioFormat.DeletedLabelsFolderName);
        return PathGuard.ResolveInside(dir, safeId, "已刪除分割節點識別碼");
    }

    public static string ValidateId(string? id, string roleName)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new StudioException($"{roleName}不可為空白。");
        var trimmed = id.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains(':'))
        {
            throw new StudioException($"{roleName}無效，已拒絕路徑穿越：{id}");
        }

        NameRules.ValidatePathSegment(trimmed, roleName);
        return trimmed;
    }

    public SegmentationAnnotationDocument LoadOrCreate(OpenProjectState project, string nodeId)
    {
        ArgumentNullException.ThrowIfNull(project);
        RequireSegmentNode(project, nodeId);
        Directory.CreateDirectory(ProjectLayout.LabelsDir(project.RootPath));
        var path = DocumentPath(project.RootPath, nodeId);
        SegmentationAnnotationDocument document;
        if (!File.Exists(path))
        {
            document = CreateEmpty(nodeId);
        }
        else
        {
            document = JsonFileStore.Read<SegmentationAnnotationDocument>(path, "分割標注檔");
            ValidateFormat(document, path);
        }

        Normalize(document);
        SaveDocument(project.RootPath, document);
        return document;
    }

    public SegmentationAnnotationDocument PeekOrDefault(string projectRoot, string nodeId)
    {
        var path = DocumentPath(projectRoot, nodeId);
        if (!File.Exists(path))
            return CreateEmpty(nodeId);
        var document = JsonFileStore.Read<SegmentationAnnotationDocument>(path, "分割標注檔");
        ValidateFormat(document, path);
        Normalize(document);
        return document;
    }

    public static SegmentationAnnotationDocument CreateEmpty(string nodeId) => new()
    {
        Format = StudioFormat.SegmentationFormatId,
        FormatVersion = StudioFormat.CurrentFormatVersion,
        NodeId = ValidateId(nodeId, "分割節點識別碼"),
        Palette = LabelPaletteService.CreateDefault()
    };

    public static void ValidateFormat(SegmentationAnnotationDocument document, string path)
    {
        if (!string.Equals(document.Format, StudioFormat.SegmentationFormatId, StringComparison.OrdinalIgnoreCase))
            throw new StudioException($"分割標注檔格式不符：{path}");
        document.NodeId = ValidateId(document.NodeId, "分割節點識別碼");
    }

    public static void Normalize(SegmentationAnnotationDocument document)
    {
        document.Palette ??= LabelPaletteService.CreateDefault();
        LabelPaletteService.Normalize(document.Palette);
        document.Images ??= new Dictionary<string, SegmentationImageRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in document.Images)
        {
            pair.Value.ImageId = pair.Key;
            pair.Value.Views ??= new Dictionary<string, SegmentationViewRecord>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public void SaveDocument(string projectRoot, SegmentationAnnotationDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        ValidateFormat(document, DocumentPath(projectRoot, document.NodeId));
        Normalize(document);
        document.Format = StudioFormat.SegmentationFormatId;
        document.FormatVersion = StudioFormat.CurrentFormatVersion;
        Directory.CreateDirectory(NodeDir(projectRoot, document.NodeId));
        JsonFileStore.Write(DocumentPath(projectRoot, document.NodeId), document);
    }

    public MaskCanvas LoadCanvas(string projectRoot, string nodeId, string imageId, string viewId, int width, int height)
    {
        MaskLimits.EnsureSize(width, height);
        var canvas = new MaskCanvas(width, height);
        TryLoadU16(MaskPath(projectRoot, nodeId, imageId, viewId, StudioFormat.DefectMaskSuffix), canvas.Defect, width, height);
        TryLoadBytes(MaskPath(projectRoot, nodeId, imageId, viewId, StudioFormat.FocusMaskSuffix), canvas.Focus, width, height);
        TryLoadBytes(MaskPath(projectRoot, nodeId, imageId, viewId, StudioFormat.IgnoreMaskSuffix), canvas.Ignore, width, height);
        return canvas;
    }

    public void SaveCanvas(
        string projectRoot,
        SegmentationAnnotationDocument document,
        string imageId,
        string viewId,
        MaskCanvas canvas,
        SegmentationImageStatus? forcedStatus = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(canvas);
        imageId = ValidateId(imageId, "影像識別碼");
        viewId = ValidateId(viewId, "視圖識別碼");

        Directory.CreateDirectory(Path.GetDirectoryName(MaskPath(projectRoot, document.NodeId, imageId, viewId, StudioFormat.DefectMaskSuffix))!);
        AtomicFileWriter.WriteAllBytes(
            MaskPath(projectRoot, document.NodeId, imageId, viewId, StudioFormat.DefectMaskSuffix),
            MaskRleCodec.EncodeUInt16(canvas.Width, canvas.Height, canvas.Defect));
        AtomicFileWriter.WriteAllBytes(
            MaskPath(projectRoot, document.NodeId, imageId, viewId, StudioFormat.FocusMaskSuffix),
            MaskRleCodec.EncodeBytes(canvas.Width, canvas.Height, canvas.Focus));
        AtomicFileWriter.WriteAllBytes(
            MaskPath(projectRoot, document.NodeId, imageId, viewId, StudioFormat.IgnoreMaskSuffix),
            MaskRleCodec.EncodeBytes(canvas.Width, canvas.Height, canvas.Ignore));

        if (!document.Images.TryGetValue(imageId, out var image))
        {
            image = new SegmentationImageRecord { ImageId = imageId };
            document.Images[imageId] = image;
        }

        image.Views[viewId] = new SegmentationViewRecord
        {
            ViewId = viewId,
            Width = canvas.Width,
            Height = canvas.Height,
            HasDefect = canvas.HasAnyDefect(),
            HasFocusLearning = canvas.HasAny(canvas.Focus),
            HasIgnore = canvas.HasAny(canvas.Ignore)
        };
        RefreshImageFlags(image);
        if (forcedStatus is not null)
            image.Status = forcedStatus.Value;
        else if (image.Views.Values.Any(v => v.HasDefect))
            image.Status = SegmentationImageStatus.Ng;
        else if (image.Status == SegmentationImageStatus.Ng)
            image.Status = SegmentationImageStatus.Unlabeled;

        SaveDocument(projectRoot, document);
    }

    public SegmentationOperationResult SaveFocusLearning(
        string projectRoot,
        SegmentationAnnotationDocument document,
        string imageId,
        string viewId,
        MaskCanvas canvas)
    {
        if (!canvas.HasAnyDefect())
            return SegmentationOperationResult.Fail("有缺陷標注的情況下才可以保存重點學習區域。目前沒有缺陷標注，已禁止保存重點學習區。");
        SaveCanvas(projectRoot, document, imageId, viewId, canvas);
        return SegmentationOperationResult.Ok("已保存重點學習區域。");
    }

    public void SaveAsOk(
        string projectRoot,
        SegmentationAnnotationDocument document,
        string imageId,
        string viewId,
        MaskCanvas canvas)
    {
        if (canvas.HasAnyDefect())
            throw new StudioException("此圖仍有缺陷標注，無法保存為 OK 圖。請先清除缺陷標注。");
        SaveCanvas(projectRoot, document, imageId, viewId, canvas, SegmentationImageStatus.Ok);
    }

    public List<AnnotationComponentInfo> CollectComponents(
        string projectRoot,
        SegmentationAnnotationDocument document,
        IEnumerable<(string ImageId, string ViewId, int Width, int Height)> targets)
    {
        var list = new List<AnnotationComponentInfo>();
        foreach (var target in targets)
        {
            if (target.Width <= 0 || target.Height <= 0)
                continue;
            var canvas = LoadCanvas(projectRoot, document.NodeId, target.ImageId, target.ViewId, target.Width, target.Height);
            list.AddRange(ConnectedComponentEngine.Extract(canvas, target.ImageId, target.ViewId, document.Palette));
        }

        return list;
    }

    public void ArchiveDeletedNode(string projectRoot, string nodeId)
    {
        var source = NodeDir(projectRoot, nodeId);
        if (!Directory.Exists(source))
            return;
        var dest = DeletedArchiveDir(projectRoot, nodeId);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        if (Directory.Exists(dest))
            Directory.Delete(dest, recursive: true);
        Directory.Move(source, dest);
    }

    public void RestoreDeletedNode(string projectRoot, string nodeId)
    {
        var archive = DeletedArchiveDir(projectRoot, nodeId);
        if (!Directory.Exists(archive))
            return;
        Directory.CreateDirectory(ProjectLayout.LabelsDir(projectRoot));
        var dest = NodeDir(projectRoot, nodeId);
        if (Directory.Exists(dest))
            Directory.Delete(dest, recursive: true);
        Directory.Move(archive, dest);
    }

    public void SyncWithFlow(OpenProjectState project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var live = project.Flow.Nodes
            .Where(n => string.Equals(n.TypeId, SegmentTypeId, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(n.TypeId, "unsuper-segment", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(n.TypeId, "el-unsuper-segment", StringComparison.OrdinalIgnoreCase))
            .Select(n => n.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var liveOther = project.Flow.Nodes
            .Where(n => string.Equals(n.TypeId, "detection", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(n.TypeId, "classify", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(n.TypeId, "vlm-detection", StringComparison.OrdinalIgnoreCase))
            .Select(n => n.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var labelsDir = ProjectLayout.LabelsDir(project.RootPath);
        if (Directory.Exists(labelsDir))
        {
            foreach (var dir in Directory.GetDirectories(labelsDir))
            {
                var nodeId = Path.GetFileName(dir);
                if (live.Contains(nodeId) || liveOther.Contains(nodeId))
                    continue;
                // 只封存分割節點目錄，避免誤刪第 8 階段檢測／分類標注。
                if (LooksLikeSegmentLabels(dir))
                    ArchiveDeletedNode(project.RootPath, nodeId);
            }
        }

        foreach (var nodeId in live)
            RestoreDeletedNode(project.RootPath, nodeId);
    }

    private static bool LooksLikeSegmentLabels(string dir)
    {
        if (File.Exists(Path.Combine(dir, Format.StudioFormat.DetectionDocumentFileName)) ||
            File.Exists(Path.Combine(dir, Format.StudioFormat.ClassificationDocumentFileName)) ||
            File.Exists(Path.Combine(dir, Format.StudioFormat.UnsuperSegDocumentFileName)) ||
            File.Exists(Path.Combine(dir, Format.StudioFormat.UnsuperClsDocumentFileName)) ||
            File.Exists(Path.Combine(dir, Format.StudioFormat.ElUnsuperSegDocumentFileName)) ||
            File.Exists(Path.Combine(dir, Format.StudioFormat.ElClassifyDocumentFileName)) ||
            File.Exists(Path.Combine(dir, Format.StudioFormat.ElUnsuperClsDocumentFileName)) ||
            File.Exists(Path.Combine(dir, Format.StudioFormat.ElAnomalyDocumentFileName)) ||
            File.Exists(Path.Combine(dir, Format.StudioFormat.VlmDocumentFileName)))
            return false;
        return File.Exists(Path.Combine(dir, Format.StudioFormat.SegmentationDocumentFileName)) ||
               Directory.Exists(Path.Combine(dir, "masks"));
    }

    public void RemapClassOnDisk(string projectRoot, SegmentationAnnotationDocument document, byte fromId, byte toId)
    {
        foreach (var image in document.Images.Values)
        {
            foreach (var view in image.Views.Values)
            {
                if (view.Width <= 0 || view.Height <= 0)
                    continue;
                var canvas = LoadCanvas(projectRoot, document.NodeId, image.ImageId, view.ViewId, view.Width, view.Height);
                if (toId == 0)
                    canvas.ClearClass(fromId);
                else
                    canvas.RemapClass(fromId, toId);
                SaveCanvas(projectRoot, document, image.ImageId, view.ViewId, canvas);
            }
        }
    }

    private static void RefreshImageFlags(SegmentationImageRecord image)
    {
        image.HasFocusLearning = image.Views.Values.Any(v => v.HasFocusLearning);
        image.HasIgnore = image.Views.Values.Any(v => v.HasIgnore);
    }

    private static void TryLoadU16(string path, ushort[] dest, int width, int height)
    {
        if (!File.Exists(path))
            return;
        var decoded = MaskRleCodec.DecodeUInt16(File.ReadAllBytes(path), out var w, out var h);
        if (w != width || h != height)
            throw new StudioException($"缺陷遮罩尺寸與目前影像不符：{path}");
        Array.Copy(decoded, dest, dest.Length);
    }

    private static void TryLoadBytes(string path, byte[] dest, int width, int height)
    {
        if (!File.Exists(path))
            return;
        var decoded = MaskRleCodec.DecodeBytes(File.ReadAllBytes(path), out var w, out var h);
        if (w != width || h != height)
            throw new StudioException($"二值遮罩尺寸與目前影像不符：{path}");
        Array.Copy(decoded, dest, dest.Length);
    }

    private static void RequireSegmentNode(OpenProjectState project, string nodeId)
    {
        var node = FlowGraph.FindNode(project.Flow, nodeId);
        if (node is null)
            throw new StudioException("找不到指定的分割節點。");
        if (!string.Equals(node.TypeId, SegmentTypeId, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(node.TypeId, "unsuper-segment", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(node.TypeId, "el-unsuper-segment", StringComparison.OrdinalIgnoreCase))
            throw new StudioException("只有分割、非監督分割或 EL 非監督分割節點可以開啟分割標注工作區。");
    }
}
