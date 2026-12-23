using VzAiStudio.Core.Classification;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Services;

/// <summary>分類標注讀寫。整張／視圖一個類別，點標籤即可。</summary>
public sealed class ClassificationService
{
    public const string ClassifyTypeId = "classify";

    public static string NodeDir(string projectRoot, string nodeId)
    {
        var safeId = SegmentationService.ValidateId(nodeId, "分類節點識別碼");
        return PathGuard.ResolveInside(ProjectLayout.LabelsDir(projectRoot), safeId, "分類節點識別碼");
    }

    public static string DocumentPath(string projectRoot, string nodeId) =>
        Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ClassificationDocumentFileName);

    public static string IgnorePath(string projectRoot, string nodeId, string imageId, string viewId)
    {
        var image = SegmentationService.ValidateId(imageId, "影像識別碼");
        var view = SegmentationService.ValidateId(viewId, "視圖識別碼");
        var dir = Path.Combine(NodeDir(projectRoot, nodeId), "masks", image);
        return PathGuard.ResolveInside(dir, view + StudioFormat.IgnoreMaskSuffix, "不學習遮罩檔名");
    }

    public static string DeletedArchiveDir(string projectRoot, string nodeId)
    {
        var safeId = SegmentationService.ValidateId(nodeId, "分類節點識別碼");
        var dir = Path.Combine(ProjectLayout.TempDir(projectRoot), StudioFormat.DeletedLabelsFolderName);
        return PathGuard.ResolveInside(dir, safeId, "已刪除分類節點識別碼");
    }

    public ClassificationAnnotationDocument LoadOrCreate(OpenProjectState project, string nodeId)
    {
        ArgumentNullException.ThrowIfNull(project);
        RequireClassifyNode(project, nodeId);
        Directory.CreateDirectory(ProjectLayout.LabelsDir(project.RootPath));
        var path = DocumentPath(project.RootPath, nodeId);
        ClassificationAnnotationDocument document;
        if (!File.Exists(path))
            document = CreateEmpty(nodeId);
        else
        {
            document = JsonFileStore.Read<ClassificationAnnotationDocument>(path, "分類標注檔");
            if (!string.Equals(document.Format, StudioFormat.ClassificationFormatId, StringComparison.OrdinalIgnoreCase))
                throw new StudioException($"分類標注檔格式不符：{path}");
        }

        Normalize(document);
        SaveDocument(project.RootPath, document);
        return document;
    }

    public static ClassificationAnnotationDocument CreateEmpty(string nodeId) => new()
    {
        Format = StudioFormat.ClassificationFormatId,
        FormatVersion = StudioFormat.CurrentFormatVersion,
        NodeId = nodeId,
        Palette = ClassificationPaletteService.CreateDefault()
    };

    public static void Normalize(ClassificationAnnotationDocument document)
    {
        document.Palette ??= ClassificationPaletteService.CreateDefault();
        ClassificationPaletteService.Normalize(document.Palette);
        document.Images ??= new Dictionary<string, ClassificationImageRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in document.Images)
            pair.Value.ImageId = pair.Key;
    }

    public void SaveDocument(string projectRoot, ClassificationAnnotationDocument document)
    {
        document.Format = StudioFormat.ClassificationFormatId;
        document.FormatVersion = StudioFormat.CurrentFormatVersion;
        Normalize(document);
        Directory.CreateDirectory(NodeDir(projectRoot, document.NodeId));
        JsonFileStore.Write(DocumentPath(projectRoot, document.NodeId), document);
    }

    public void AssignLabel(string projectRoot, ClassificationAnnotationDocument document, string imageId, byte classId)
    {
        imageId = SegmentationService.ValidateId(imageId, "影像識別碼");
        if (document.Palette.Classes.All(c => c.Id != classId))
            throw new StudioException("指定的分類標籤不存在。");
        if (!document.Images.TryGetValue(imageId, out var image))
        {
            image = new ClassificationImageRecord { ImageId = imageId };
            document.Images[imageId] = image;
        }

        image.ClassId = classId;
        image.Status = ClassificationImageStatus.Labeled;
        SaveDocument(projectRoot, document);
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

    public void SaveIgnore(string projectRoot, ClassificationAnnotationDocument document, string imageId, string viewId, int width, int height, byte[] ignore)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(IgnorePath(projectRoot, document.NodeId, imageId, viewId))!);
        AtomicFileWriter.WriteAllBytes(
            IgnorePath(projectRoot, document.NodeId, imageId, viewId),
            MaskRleCodec.EncodeBytes(width, height, ignore));
        if (!document.Images.TryGetValue(imageId, out var image))
        {
            image = new ClassificationImageRecord { ImageId = imageId };
            document.Images[imageId] = image;
        }

        image.HasIgnore = ignore.Any(v => v != 0);
        SaveDocument(projectRoot, document);
    }

    /// <summary>訓練前把不學習區像素弱化（乘 0.15），避免模型記住該區。</summary>
    public static void WeakenIgnore(byte[] image, int width, int height, int channels, byte[] ignore)
    {
        if (ignore.Length < width * height)
            return;
        for (int i = 0; i < width * height; i++)
        {
            if (ignore[i] == 0)
                continue;
            for (int c = 0; c < channels; c++)
                image[i * channels + c] = (byte)Math.Clamp(image[i * channels + c] * 0.15, 0, 255);
        }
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
            .Where(n => string.Equals(n.TypeId, ClassifyTypeId, StringComparison.OrdinalIgnoreCase))
            .Select(n => n.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var labelsDir = ProjectLayout.LabelsDir(project.RootPath);
        if (Directory.Exists(labelsDir))
        {
            foreach (var dir in Directory.GetDirectories(labelsDir))
            {
                var nodeId = Path.GetFileName(dir);
                if (!live.Contains(nodeId) && File.Exists(Path.Combine(dir, StudioFormat.ClassificationDocumentFileName)))
                    ArchiveDeletedNode(project.RootPath, nodeId);
            }
        }

        foreach (var nodeId in live)
            RestoreDeletedNode(project.RootPath, nodeId);
    }

    private static void RequireClassifyNode(OpenProjectState project, string nodeId)
    {
        var node = FlowGraph.FindNode(project.Flow, nodeId);
        if (node is null)
            throw new StudioException("找不到指定的分類節點。");
        if (!string.Equals(node.TypeId, ClassifyTypeId, StringComparison.OrdinalIgnoreCase))
            throw new StudioException("只有分類節點可以編輯分類標注。");
    }
}
