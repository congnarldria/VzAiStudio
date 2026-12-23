using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Services;

/// <summary>定位標注讀寫。每個定位節點對應 labels/{nodeId}/。</summary>
public sealed class LocationService
{
    public const string TypeId = "location";

    public static string NodeDir(string projectRoot, string nodeId) =>
        PathGuard.ResolveInside(ProjectLayout.LabelsDir(projectRoot), SegmentationService.ValidateId(nodeId, "定位節點識別碼"), "定位節點識別碼");

    public static string DocumentPath(string projectRoot, string nodeId) =>
        Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.LocationDocumentFileName);

    public static string PointPath(string projectRoot, string nodeId, string imageId, string viewId)
    {
        var dir = Path.Combine(NodeDir(projectRoot, nodeId), "points", SegmentationService.ValidateId(imageId, "影像識別碼"));
        return PathGuard.ResolveInside(dir, SegmentationService.ValidateId(viewId, "視圖識別碼") + StudioFormat.LocationPointSuffix, "定位點檔名");
    }

    public static string IgnorePath(string projectRoot, string nodeId, string imageId, string viewId)
    {
        var dir = Path.Combine(NodeDir(projectRoot, nodeId), "masks", SegmentationService.ValidateId(imageId, "影像識別碼"));
        return PathGuard.ResolveInside(dir, SegmentationService.ValidateId(viewId, "視圖識別碼") + StudioFormat.IgnoreMaskSuffix, "不學習遮罩檔名");
    }

    public LocationAnnotationDocument LoadOrCreate(OpenProjectState project, string nodeId)
    {
        RequireNode(project, nodeId, TypeId, "定位");
        Directory.CreateDirectory(ProjectLayout.LabelsDir(project.RootPath));
        var path = DocumentPath(project.RootPath, nodeId);
        var document = File.Exists(path)
            ? JsonFileStore.Read<LocationAnnotationDocument>(path, "定位標注檔")
            : new LocationAnnotationDocument { NodeId = nodeId, Palette = LocationPaletteService.CreateDefault() };
        document.Palette ??= LocationPaletteService.CreateDefault();
        LocationPaletteService.Normalize(document.Palette);
        document.Images ??= new Dictionary<string, LocationImageRecord>(StringComparer.OrdinalIgnoreCase);
        document.NodeTemplates ??= [];
        SaveDocument(project.RootPath, document);
        return document;
    }

    public void SaveDocument(string projectRoot, LocationAnnotationDocument document)
    {
        document.Format = StudioFormat.LocationFormatId;
        Directory.CreateDirectory(NodeDir(projectRoot, document.NodeId));
        JsonFileStore.Write(DocumentPath(projectRoot, document.NodeId), document);
    }

    public List<LocationPoint> LoadPoints(string projectRoot, string nodeId, string imageId, string viewId)
    {
        var path = PointPath(projectRoot, nodeId, imageId, viewId);
        if (!File.Exists(path))
            return [];
        return JsonFileStore.Read<LocationPointFile>(path, "定位點檔").Points ?? [];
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

    public void SaveView(string projectRoot, LocationAnnotationDocument document, string imageId, string viewId, int width, int height, IReadOnlyList<LocationPoint> points, byte[] ignore, LocationImageStatus? forced = null)
    {
        JsonFileStore.Write(PointPath(projectRoot, document.NodeId, imageId, viewId), new LocationPointFile
        {
            ImageId = imageId, ViewId = viewId, Width = width, Height = height, Points = points.Select(p => p.Clone()).ToList()
        });
        Directory.CreateDirectory(Path.GetDirectoryName(IgnorePath(projectRoot, document.NodeId, imageId, viewId))!);
        AtomicFileWriter.WriteAllBytes(IgnorePath(projectRoot, document.NodeId, imageId, viewId), MaskRleCodec.EncodeBytes(width, height, ignore));
        if (!document.Images.TryGetValue(imageId, out var image))
            document.Images[imageId] = image = new LocationImageRecord { ImageId = imageId };
        image.Views[viewId] = new LocationViewRecord { ViewId = viewId, Width = width, Height = height, Points = points.Select(p => p.Clone()).ToList(), HasIgnore = ignore.Any(v => v != 0) };
        image.HasIgnore = image.Views.Values.Any(v => v.HasIgnore);
        image.Status = forced ?? (points.Count > 0 ? LocationImageStatus.Ng : image.Status);
        SaveDocument(projectRoot, document);
    }

    public void ArchiveDeletedNode(string projectRoot, string nodeId) =>
        Archive(NodeDir(projectRoot, nodeId), Path.Combine(ProjectLayout.TempDir(projectRoot), StudioFormat.DeletedLabelsFolderName, SegmentationService.ValidateId(nodeId, "定位節點識別碼")));

    public void RestoreDeletedNode(string projectRoot, string nodeId) =>
        Restore(Path.Combine(ProjectLayout.TempDir(projectRoot), StudioFormat.DeletedLabelsFolderName, SegmentationService.ValidateId(nodeId, "定位節點識別碼")), NodeDir(projectRoot, nodeId), ProjectLayout.LabelsDir(projectRoot));

    public void SyncWithFlow(OpenProjectState project)
    {
        var live = project.Flow.Nodes.Where(n => string.Equals(n.TypeId, TypeId, StringComparison.OrdinalIgnoreCase)).Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var labelsDir = ProjectLayout.LabelsDir(project.RootPath);
        if (Directory.Exists(labelsDir))
        {
            foreach (var dir in Directory.GetDirectories(labelsDir))
            {
                var nodeId = Path.GetFileName(dir);
                if (!live.Contains(nodeId) && File.Exists(Path.Combine(dir, StudioFormat.LocationDocumentFileName)))
                    ArchiveDeletedNode(project.RootPath, nodeId);
            }
        }

        foreach (var nodeId in live)
            RestoreDeletedNode(project.RootPath, nodeId);
    }

    internal static void RequireNode(OpenProjectState project, string nodeId, string typeId, string name)
    {
        var node = FlowGraph.FindNode(project.Flow, nodeId) ?? throw new StudioException($"找不到指定的{name}節點。");
        if (!string.Equals(node.TypeId, typeId, StringComparison.OrdinalIgnoreCase))
            throw new StudioException($"只有{name}節點可以編輯此標注。");
    }

    internal static void Archive(string source, string dest)
    {
        if (!Directory.Exists(source)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        if (Directory.Exists(dest)) Directory.Delete(dest, true);
        Directory.Move(source, dest);
    }

    internal static void Restore(string archive, string dest, string parent)
    {
        if (!Directory.Exists(archive)) return;
        Directory.CreateDirectory(parent);
        if (Directory.Exists(dest)) Directory.Delete(dest, true);
        Directory.Move(archive, dest);
    }
}
