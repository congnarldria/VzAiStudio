using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.VlmDetection;

namespace VzAiStudio.Core.Services;

/// <summary>VLM 檢測標注讀寫。每個節點對應 labels/{nodeId}/。</summary>
public sealed class VlmDetectionService
{
    public const string TypeId = "vlm-detection";

    public static string NodeDir(string projectRoot, string nodeId)
    {
        var safeId = SegmentationService.ValidateId(nodeId, "VLM 節點識別碼");
        return PathGuard.ResolveInside(ProjectLayout.LabelsDir(projectRoot), safeId, "VLM 節點識別碼");
    }

    public static string DocumentPath(string projectRoot, string nodeId) =>
        Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.VlmDocumentFileName);

    public static string BoxPath(string projectRoot, string nodeId, string imageId, string viewId)
    {
        var image = SegmentationService.ValidateId(imageId, "影像識別碼");
        var view = SegmentationService.ValidateId(viewId, "視圖識別碼");
        var dir = Path.Combine(NodeDir(projectRoot, nodeId), "boxes", image);
        return PathGuard.ResolveInside(dir, view + StudioFormat.VlmBoxSuffix, "VLM 框檔名");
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
        var safeId = SegmentationService.ValidateId(nodeId, "VLM 節點識別碼");
        var dir = Path.Combine(ProjectLayout.TempDir(projectRoot), StudioFormat.DeletedLabelsFolderName);
        return PathGuard.ResolveInside(dir, safeId, "已刪除 VLM 節點識別碼");
    }

    public VlmAnnotationDocument LoadOrCreate(OpenProjectState project, string nodeId)
    {
        ArgumentNullException.ThrowIfNull(project);
        RequireNode(project, nodeId);
        Directory.CreateDirectory(ProjectLayout.LabelsDir(project.RootPath));
        var path = DocumentPath(project.RootPath, nodeId);
        VlmAnnotationDocument document;
        if (!File.Exists(path))
            document = CreateEmpty(nodeId);
        else
        {
            document = JsonFileStore.Read<VlmAnnotationDocument>(path, "VLM 標注檔");
            if (!string.Equals(document.Format, StudioFormat.VlmFormatId, StringComparison.OrdinalIgnoreCase))
                throw new StudioException($"VLM 標注檔格式不符：{path}");
        }

        Normalize(document);
        SaveDocument(project.RootPath, document);
        return document;
    }

    public static VlmAnnotationDocument CreateEmpty(string nodeId) => new()
    {
        Format = StudioFormat.VlmFormatId,
        FormatVersion = StudioFormat.CurrentFormatVersion,
        NodeId = nodeId,
        Palette = VlmPaletteService.CreateDefault()
    };

    public static void Normalize(VlmAnnotationDocument document)
    {
        document.Palette ??= VlmPaletteService.CreateDefault();
        VlmPaletteService.Normalize(document.Palette);
        document.Images ??= new Dictionary<string, VlmImageRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in document.Images)
        {
            pair.Value.ImageId = pair.Key;
            pair.Value.Views ??= new Dictionary<string, VlmViewRecord>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public void SaveDocument(string projectRoot, VlmAnnotationDocument document)
    {
        document.Format = StudioFormat.VlmFormatId;
        document.FormatVersion = StudioFormat.CurrentFormatVersion;
        Normalize(document);
        Directory.CreateDirectory(NodeDir(projectRoot, document.NodeId));
        JsonFileStore.Write(DocumentPath(projectRoot, document.NodeId), document);
    }

    public List<VlmBox> LoadBoxes(string projectRoot, string nodeId, string imageId, string viewId)
    {
        var path = BoxPath(projectRoot, nodeId, imageId, viewId);
        if (!File.Exists(path))
            return [];
        var file = JsonFileStore.Read<VlmBoxFile>(path, "VLM 框檔");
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
        VlmAnnotationDocument document,
        string imageId,
        string viewId,
        int width,
        int height,
        IReadOnlyList<VlmBox> boxes,
        byte[] ignore,
        VlmImageStatus? forcedStatus = null)
    {
        imageId = SegmentationService.ValidateId(imageId, "影像識別碼");
        viewId = SegmentationService.ValidateId(viewId, "視圖識別碼");
        Directory.CreateDirectory(Path.GetDirectoryName(BoxPath(projectRoot, document.NodeId, imageId, viewId))!);
        JsonFileStore.Write(BoxPath(projectRoot, document.NodeId, imageId, viewId), new VlmBoxFile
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
            image = new VlmImageRecord { ImageId = imageId };
            document.Images[imageId] = image;
        }

        bool hasIgnore = ignore.Any(v => v != 0);
        image.Views[viewId] = new VlmViewRecord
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
            image.Status = VlmImageStatus.Ng;
        else if (image.Status == VlmImageStatus.Ng)
            image.Status = VlmImageStatus.Unlabeled;

        SaveDocument(projectRoot, document);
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
            .Where(n => string.Equals(n.TypeId, TypeId, StringComparison.OrdinalIgnoreCase))
            .Select(n => n.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var labelsDir = ProjectLayout.LabelsDir(project.RootPath);
        if (Directory.Exists(labelsDir))
        {
            foreach (var dir in Directory.GetDirectories(labelsDir))
            {
                var nodeId = Path.GetFileName(dir);
                if (!live.Contains(nodeId) && File.Exists(Path.Combine(dir, StudioFormat.VlmDocumentFileName)))
                    ArchiveDeletedNode(project.RootPath, nodeId);
            }
        }

        foreach (var nodeId in live)
            RestoreDeletedNode(project.RootPath, nodeId);
    }

    private static void RequireNode(OpenProjectState project, string nodeId)
    {
        var node = FlowGraph.FindNode(project.Flow, nodeId);
        if (node is null)
            throw new StudioException("找不到指定的 VLM 檢測節點。");
        if (!string.Equals(node.TypeId, TypeId, StringComparison.OrdinalIgnoreCase))
            throw new StudioException("只有 VLM 檢測節點可以編輯標注。");
    }
}
