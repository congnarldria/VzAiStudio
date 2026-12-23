using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Services;

/// <summary>第 10 階段標注與 EL 輕量模型持久化。</summary>
public sealed class UnsupervisedSegService
{
    public const string TypeId = "unsuper-segment";

    public UnsupervisedSegAnnotationDocument LoadOrCreate(OpenProjectState project, string nodeId)
    {
        UnsupervisedSegTrainingService.RequireNode(project, nodeId, TypeId, "非監督分割");
        Directory.CreateDirectory(ProjectLayout.LabelsDir(project.RootPath));
        var path = DocumentPath(project.RootPath, nodeId);
        var doc = File.Exists(path)
            ? JsonFileStore.Read<UnsupervisedSegAnnotationDocument>(path, "非監督分割標注檔")
            : new UnsupervisedSegAnnotationDocument { NodeId = nodeId };
        doc.Images ??= new Dictionary<string, UnsupervisedImageRecord>(StringComparer.OrdinalIgnoreCase);
        Save(project.RootPath, doc);
        return doc;
    }

    public void Save(string projectRoot, UnsupervisedSegAnnotationDocument document)
    {
        document.Format = StudioFormat.UnsuperSegFormatId;
        Directory.CreateDirectory(NodeDir(projectRoot, document.NodeId));
        JsonFileStore.Write(DocumentPath(projectRoot, document.NodeId), document);
    }

    public void Mark(string projectRoot, UnsupervisedSegAnnotationDocument document, string imageId, UnsupervisedImageStatus status, bool hasDefectMask = false)
    {
        imageId = SegmentationService.ValidateId(imageId, "影像識別碼");
        if (!document.Images.TryGetValue(imageId, out var rec))
            document.Images[imageId] = rec = new UnsupervisedImageRecord { ImageId = imageId };
        rec.Status = status;
        rec.HasDefectMask = hasDefectMask;
        Save(projectRoot, document);
    }

    public void SyncWithFlow(OpenProjectState project) =>
        Phase10Sync.SyncLabels(project, TypeId, StudioFormat.UnsuperSegDocumentFileName);

    public static string NodeDir(string projectRoot, string nodeId) =>
        PathGuard.ResolveInside(ProjectLayout.LabelsDir(projectRoot), SegmentationService.ValidateId(nodeId, "非監督分割節點識別碼"), "非監督分割節點識別碼");

    public static string DocumentPath(string projectRoot, string nodeId) =>
        Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.UnsuperSegDocumentFileName);
}

public sealed class UnsupervisedClsService
{
    public const string TypeId = "unsuper-classify";

    public UnsupervisedClsAnnotationDocument LoadOrCreate(OpenProjectState project, string nodeId)
    {
        UnsupervisedSegTrainingService.RequireNode(project, nodeId, TypeId, "非監督分類");
        var path = DocumentPath(project.RootPath, nodeId);
        var doc = File.Exists(path)
            ? JsonFileStore.Read<UnsupervisedClsAnnotationDocument>(path, "非監督分類標注檔")
            : new UnsupervisedClsAnnotationDocument { NodeId = nodeId };
        doc.Images ??= new Dictionary<string, UnsupervisedImageRecord>(StringComparer.OrdinalIgnoreCase);
        Save(project.RootPath, doc);
        return doc;
    }

    public void Save(string projectRoot, UnsupervisedClsAnnotationDocument document)
    {
        document.Format = StudioFormat.UnsuperClsFormatId;
        Directory.CreateDirectory(NodeDir(projectRoot, document.NodeId));
        JsonFileStore.Write(DocumentPath(projectRoot, document.NodeId), document);
    }

    public void Mark(string projectRoot, UnsupervisedClsAnnotationDocument document, string imageId, UnsupervisedImageStatus status)
    {
        imageId = SegmentationService.ValidateId(imageId, "影像識別碼");
        if (!document.Images.TryGetValue(imageId, out var rec))
            document.Images[imageId] = rec = new UnsupervisedImageRecord { ImageId = imageId };
        rec.Status = status;
        Save(projectRoot, document);
    }

    public void SyncWithFlow(OpenProjectState project) =>
        Phase10Sync.SyncLabels(project, TypeId, StudioFormat.UnsuperClsDocumentFileName);

    public static string NodeDir(string projectRoot, string nodeId) =>
        PathGuard.ResolveInside(ProjectLayout.LabelsDir(projectRoot), SegmentationService.ValidateId(nodeId, "非監督分類節點識別碼"), "非監督分類節點識別碼");

    public static string DocumentPath(string projectRoot, string nodeId) =>
        Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.UnsuperClsDocumentFileName);
}

public sealed class ElUnsupervisedSegDocument
{
    public string Format { get; set; } = "vzeluseg";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public ElUnsupervisedSegConfig Config { get; set; } = new();
    public Dictionary<string, UnsupervisedImageRecord> Images { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ElClassifyDocument
{
    public string Format { get; set; } = "vzelcls";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public bool RotationAugment { get; set; }
    public double ScoreThreshold { get; set; }
    public double RecommendedThreshold { get; set; }
    public Dictionary<string, ElClassifyLabel> Images { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ElClassifyLabel
{
    public string ImageId { get; set; } = "";
    public int ClassId { get; set; }
    public string ClassName { get; set; } = "";
}

public sealed class ElUnsupervisedClsDocument
{
    public string Format { get; set; } = "vzelucls";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public double NgThreshold { get; set; }
    public Dictionary<string, UnsupervisedImageRecord> Images { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ElAnomalyClsDocument
{
    public string Format { get; set; } = "vzelanom";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public double Threshold { get; set; }
    public int Grid { get; set; } = 4;
    public Dictionary<string, UnsupervisedImageRecord> Images { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ElLightweightService
{
    public const string UnsuperSegTypeId = "el-unsuper-segment";
    public const string ClassifyTypeId = "el-classify";
    public const string UnsuperClsTypeId = "el-unsuper-classify";
    public const string AnomalyTypeId = "el-anomaly-classify";

    public ElUnsupervisedSegDocument LoadUnsuperSeg(OpenProjectState project, string nodeId)
    {
        UnsupervisedSegTrainingService.RequireNode(project, nodeId, UnsuperSegTypeId, "EL 非監督分割");
        return LoadOrCreate(project, nodeId, StudioFormat.ElUnsuperSegDocumentFileName, () => new ElUnsupervisedSegDocument { NodeId = nodeId });
    }

    public ElClassifyDocument LoadClassify(OpenProjectState project, string nodeId)
    {
        UnsupervisedSegTrainingService.RequireNode(project, nodeId, ClassifyTypeId, "EL 分類");
        return LoadOrCreate(project, nodeId, StudioFormat.ElClassifyDocumentFileName, () => new ElClassifyDocument { NodeId = nodeId });
    }

    public ElUnsupervisedClsDocument LoadUnsuperCls(OpenProjectState project, string nodeId)
    {
        UnsupervisedSegTrainingService.RequireNode(project, nodeId, UnsuperClsTypeId, "EL 非監督分類");
        return LoadOrCreate(project, nodeId, StudioFormat.ElUnsuperClsDocumentFileName, () => new ElUnsupervisedClsDocument { NodeId = nodeId });
    }

    public ElAnomalyClsDocument LoadAnomaly(OpenProjectState project, string nodeId)
    {
        UnsupervisedSegTrainingService.RequireNode(project, nodeId, AnomalyTypeId, "EL 異常分類");
        return LoadOrCreate(project, nodeId, StudioFormat.ElAnomalyDocumentFileName, () => new ElAnomalyClsDocument { NodeId = nodeId });
    }

    public void SaveDocument<T>(string projectRoot, string nodeId, string fileName, T document)
    {
        Directory.CreateDirectory(LabelDir(projectRoot, nodeId));
        JsonFileStore.Write(Path.Combine(LabelDir(projectRoot, nodeId), fileName), document!);
    }

    public void SaveModel<T>(string projectRoot, string nodeId, string fileName, T model)
    {
        var dir = Path.Combine(ProjectLayout.ModelsDir(projectRoot), SegmentationService.ValidateId(nodeId, "節點識別碼"));
        Directory.CreateDirectory(dir);
        JsonFileStore.Write(Path.Combine(dir, fileName), model!);
    }

    public T? TryLoadModel<T>(string projectRoot, string nodeId, string fileName) where T : class
    {
        var path = Path.Combine(ProjectLayout.ModelsDir(projectRoot), nodeId, fileName);
        return File.Exists(path) ? JsonFileStore.Read<T>(path, "EL 輕量模型") : null;
    }

    public void SyncWithFlow(OpenProjectState project)
    {
        Phase10Sync.SyncLabels(project, UnsuperSegTypeId, StudioFormat.ElUnsuperSegDocumentFileName);
        Phase10Sync.SyncLabels(project, ClassifyTypeId, StudioFormat.ElClassifyDocumentFileName);
        Phase10Sync.SyncLabels(project, UnsuperClsTypeId, StudioFormat.ElUnsuperClsDocumentFileName);
        Phase10Sync.SyncLabels(project, AnomalyTypeId, StudioFormat.ElAnomalyDocumentFileName);
        Phase10Sync.SyncModels(project, UnsuperSegTypeId, "el-unsuper-seg-model.json");
        Phase10Sync.SyncModels(project, ClassifyTypeId, "el-classify-model.json");
        Phase10Sync.SyncModels(project, UnsuperClsTypeId, "el-unsuper-cls-model.json");
        Phase10Sync.SyncModels(project, AnomalyTypeId, "el-anomaly-cls-model.json");
    }

    private static T LoadOrCreate<T>(OpenProjectState project, string nodeId, string fileName, Func<T> factory) where T : class
    {
        Directory.CreateDirectory(LabelDir(project.RootPath, nodeId));
        var path = Path.Combine(LabelDir(project.RootPath, nodeId), fileName);
        var doc = File.Exists(path) ? JsonFileStore.Read<T>(path, "EL 標注檔") : factory();
        JsonFileStore.Write(path, doc);
        return doc;
    }

    private static string LabelDir(string projectRoot, string nodeId) =>
        PathGuard.ResolveInside(ProjectLayout.LabelsDir(projectRoot), SegmentationService.ValidateId(nodeId, "節點識別碼"), "節點識別碼");
}

internal static class Phase10Sync
{
    public static void SyncLabels(OpenProjectState project, string typeId, string marker)
    {
        var live = project.Flow.Nodes.Where(n => string.Equals(n.TypeId, typeId, StringComparison.OrdinalIgnoreCase)).Select(n => n.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var labelsDir = ProjectLayout.LabelsDir(project.RootPath);
        if (Directory.Exists(labelsDir))
        {
            foreach (var dir in Directory.GetDirectories(labelsDir))
            {
                var nodeId = Path.GetFileName(dir);
                if (!live.Contains(nodeId) && File.Exists(Path.Combine(dir, marker)))
                    LocationService.Archive(dir, Path.Combine(ProjectLayout.TempDir(project.RootPath), StudioFormat.DeletedLabelsFolderName, nodeId));
            }
        }

        foreach (var nodeId in live)
            LocationService.Restore(Path.Combine(ProjectLayout.TempDir(project.RootPath), StudioFormat.DeletedLabelsFolderName, nodeId), Path.Combine(labelsDir, nodeId), labelsDir);
    }

    public static void SyncModels(OpenProjectState project, string typeId, string marker)
    {
        var live = project.Flow.Nodes.Where(n => string.Equals(n.TypeId, typeId, StringComparison.OrdinalIgnoreCase)).Select(n => n.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var modelsDir = ProjectLayout.ModelsDir(project.RootPath);
        if (Directory.Exists(modelsDir))
        {
            foreach (var dir in Directory.GetDirectories(modelsDir))
            {
                var nodeId = Path.GetFileName(dir);
                if (!live.Contains(nodeId) && File.Exists(Path.Combine(dir, marker)))
                    LocationService.Archive(dir, Path.Combine(ProjectLayout.TempDir(project.RootPath), StudioFormat.DeletedModelsFolderName, nodeId));
            }
        }

        foreach (var nodeId in live)
            LocationService.Restore(Path.Combine(ProjectLayout.TempDir(project.RootPath), StudioFormat.DeletedModelsFolderName, nodeId), Path.Combine(ProjectLayout.ModelsDir(project.RootPath), nodeId), ProjectLayout.ModelsDir(project.RootPath));
    }
}
