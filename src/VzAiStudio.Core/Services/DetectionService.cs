using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Services;

/// <summary>檢測標注讀寫。每個檢測節點對應 labels/{nodeId}/。</summary>
public sealed class DetectionService
{
    public const string DetectionTypeId = "detection";

    public static string NodeDir(string projectRoot, string nodeId)
    {
        var safeId = SegmentationService.ValidateId(nodeId, "檢測節點識別碼");
        return PathGuard.ResolveInside(ProjectLayout.LabelsDir(projectRoot), safeId, "檢測節點識別碼");
    }

    public static string DocumentPath(string projectRoot, string nodeId) =>
        Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.DetectionDocumentFileName);

    public static string BoxPath(string projectRoot, string nodeId, string imageId, string viewId)
    {
        var image = SegmentationService.ValidateId(imageId, "影像識別碼");
        var view = SegmentationService.ValidateId(viewId, "視圖識別碼");
        var dir = Path.Combine(NodeDir(projectRoot, nodeId), "boxes", image);
        return PathGuard.ResolveInside(dir, view + StudioFormat.DetectionBoxSuffix, "檢測框檔名");
    }

    public static string IgnorePath(string projectRoot, string nodeId, string imageId, string viewId)
    {
        var image = SegmentationService.ValidateId(imageId, "影像識別碼");
        var view = SegmentationService.ValidateId(viewId, "視圖識別碼");
        var dir = Path.Combine(NodeDir(projectRoot, nodeId), "masks", image);
        return PathGuard.ResolveInside(dir, view + StudioFormat.IgnoreMaskSuffix, "不學習遮罩檔名");
    }

    public static string DeletedArchiveDir(string projectRoot, string nodeId)
    {
        var safeId = SegmentationService.ValidateId(nodeId, "檢測節點識別碼");
        var dir = Path.Combine(ProjectLayout.TempDir(projectRoot), StudioFormat.DeletedLabelsFolderName);
        return PathGuard.ResolveInside(dir, safeId, "已刪除檢測節點識別碼");
    }

    public DetectionAnnotationDocument LoadOrCreate(OpenProjectState project, string nodeId)
    {
        ArgumentNullException.ThrowIfNull(project);
        RequireDetectionNode(project, nodeId);
        Directory.CreateDirectory(ProjectLayout.LabelsDir(project.RootPath));
        var path = DocumentPath(project.RootPath, nodeId);
        DetectionAnnotationDocument document;
        if (!File.Exists(path))
            document = CreateEmpty(nodeId);
        else
        {
            document = JsonFileStore.Read<DetectionAnnotationDocument>(path, "檢測標注檔");
            if (!string.Equals(document.Format, StudioFormat.DetectionFormatId, StringComparison.OrdinalIgnoreCase))
                throw new StudioException($"檢測標注檔格式不符：{path}");
        }

        Normalize(document);
        SaveDocument(project.RootPath, document);
        return document;
    }

    public static DetectionAnnotationDocument CreateEmpty(string nodeId) => new()
    {
        Format = StudioFormat.DetectionFormatId,
        FormatVersion = StudioFormat.CurrentFormatVersion,
        NodeId = nodeId,
        Palette = DetectionPaletteService.CreateDefault()
    };

    public static void Normalize(DetectionAnnotationDocument document)
    {
        document.Palette ??= DetectionPaletteService.CreateDefault();
        DetectionPaletteService.Normalize(document.Palette);
        document.Images ??= new Dictionary<string, DetectionImageRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in document.Images)
        {
            pair.Value.ImageId = pair.Key;
            pair.Value.Views ??= new Dictionary<string, DetectionViewRecord>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public void SaveDocument(string projectRoot, DetectionAnnotationDocument document)
    {
        document.Format = StudioFormat.DetectionFormatId;
        document.FormatVersion = StudioFormat.CurrentFormatVersion;
        Normalize(document);
        Directory.CreateDirectory(NodeDir(projectRoot, document.NodeId));
        JsonFileStore.Write(DocumentPath(projectRoot, document.NodeId), document);
    }

    public List<DetectionBox> LoadBoxes(string projectRoot, string nodeId, string imageId, string viewId)
    {
        var path = BoxPath(projectRoot, nodeId, imageId, viewId);
        if (!File.Exists(path))
            return [];
        var file = JsonFileStore.Read<DetectionBoxFile>(path, "檢測框檔");
        file.Boxes ??= [];
        return file.Boxes;
    }

    public byte[] LoadIgnore(string projectRoot, string nodeId, string imageId, string viewId, int width, int height)
    {
        var dest = new byte[Math.Max(0, width * height)];
        var path = IgnorePath(projectRoot, nodeId, imageId, viewId);
        if (!File.Exists(path) || dest.Length == 0)
            return dest;
        var decoded = MaskRleCodec.DecodeBytes(File.ReadAllBytes(path), out var w, out var h);
        if (w == width && h == height && decoded.Length >= dest.Length)
            Buffer.BlockCopy(decoded, 0, dest, 0, dest.Length);
        return dest;
    }

    public void SaveView(
        string projectRoot,
        DetectionAnnotationDocument document,
        string imageId,
        string viewId,
        int width,
        int height,
        IReadOnlyList<DetectionBox> boxes,
        byte[] ignore,
        DetectionImageStatus? forcedStatus = null)
    {
        imageId = SegmentationService.ValidateId(imageId, "影像識別碼");
        viewId = SegmentationService.ValidateId(viewId, "視圖識別碼");
        Directory.CreateDirectory(Path.GetDirectoryName(BoxPath(projectRoot, document.NodeId, imageId, viewId))!);
        JsonFileStore.Write(BoxPath(projectRoot, document.NodeId, imageId, viewId), new DetectionBoxFile
        {
            ImageId = imageId,
            ViewId = viewId,
            Width = width,
            Height = height,
            Boxes = boxes.Select(b => b.Clone()).ToList()
        });
        Directory.CreateDirectory(Path.GetDirectoryName(IgnorePath(projectRoot, document.NodeId, imageId, viewId))!);
        AtomicFileWriter.WriteAllBytes(
            IgnorePath(projectRoot, document.NodeId, imageId, viewId),
            MaskRleCodec.EncodeBytes(width, height, ignore));

        if (!document.Images.TryGetValue(imageId, out var image))
        {
            image = new DetectionImageRecord { ImageId = imageId };
            document.Images[imageId] = image;
        }

        bool hasIgnore = ignore.Any(v => v != 0);
        image.Views[viewId] = new DetectionViewRecord
        {
            ViewId = viewId,
            Width = width,
            Height = height,
            Boxes = boxes.Select(b => b.Clone()).ToList(),
            HasIgnore = hasIgnore
        };
        image.HasIgnore = image.Views.Values.Any(v => v.HasIgnore);
        if (forcedStatus is not null)
            image.Status = forcedStatus.Value;
        else if (image.Views.Values.Any(v => v.Boxes.Count > 0))
            image.Status = DetectionImageStatus.Ng;
        else if (image.Status == DetectionImageStatus.Ng)
            image.Status = DetectionImageStatus.Unlabeled;

        SaveDocument(projectRoot, document);
    }

    public DetectionOperationResult SaveAsOkAndJumpReady(
        string projectRoot,
        DetectionAnnotationDocument document,
        string imageId,
        string viewId,
        int width,
        int height,
        byte[] ignore)
    {
        SaveView(projectRoot, document, imageId, viewId, width, height, [], ignore, DetectionImageStatus.Ok);
        return DetectionOperationResult.Ok("已保存為 OK 圖。");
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
            .Where(n => string.Equals(n.TypeId, DetectionTypeId, StringComparison.OrdinalIgnoreCase))
            .Select(n => n.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var labelsDir = ProjectLayout.LabelsDir(project.RootPath);
        if (Directory.Exists(labelsDir))
        {
            foreach (var dir in Directory.GetDirectories(labelsDir))
            {
                var nodeId = Path.GetFileName(dir);
                if (!live.Contains(nodeId) && File.Exists(Path.Combine(dir, StudioFormat.DetectionDocumentFileName)))
                    ArchiveDeletedNode(project.RootPath, nodeId);
            }
        }

        foreach (var nodeId in live)
            RestoreDeletedNode(project.RootPath, nodeId);
    }

    private static void RequireDetectionNode(OpenProjectState project, string nodeId)
    {
        var node = FlowGraph.FindNode(project.Flow, nodeId);
        if (node is null)
            throw new StudioException("找不到指定的檢測節點。");
        if (!string.Equals(node.TypeId, DetectionTypeId, StringComparison.OrdinalIgnoreCase))
            throw new StudioException("只有檢測節點可以編輯檢測標注。");
    }
}
