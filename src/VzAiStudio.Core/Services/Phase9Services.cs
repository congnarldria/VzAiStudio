using System.Text.Json;
using VzAiStudio.Core.AssemblyCheck;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.GeometricMatching;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Services;

public sealed class GeometricMatchService
{
    public const string TypeId = "geometry-match";

    public GeometricMatchDocument LoadOrCreate(OpenProjectState project, string nodeId)
    {
        LocationService.RequireNode(project, nodeId, TypeId, "幾何匹配");
        var path = Path.Combine(LocationService.NodeDir(project.RootPath, nodeId), StudioFormat.GeometricMatchDocumentFileName);
        Directory.CreateDirectory(LocationService.NodeDir(project.RootPath, nodeId));
        var doc = File.Exists(path) ? JsonFileStore.Read<GeometricMatchDocument>(path, "幾何匹配檔") : new GeometricMatchDocument { NodeId = nodeId };
        doc.Templates ??= [];
        doc.Config ??= new GeometricMatchConfig();
        doc.LastResults ??= new Dictionary<string, List<GeometricMatchHit>>(StringComparer.OrdinalIgnoreCase);
        JsonFileStore.Write(path, doc);
        return doc;
    }

    public void Save(string projectRoot, GeometricMatchDocument document)
    {
        document.Format = StudioFormat.GeometricMatchFormatId;
        JsonFileStore.Write(Path.Combine(LocationService.NodeDir(projectRoot, document.NodeId), StudioFormat.GeometricMatchDocumentFileName), document);
    }

    public List<GeometricMatchHit> Find(GeometricMatchDocument document, byte[] image, int width, int height, int channels, NativeSegmentationBridge native)
        => Find(document, image, width, height, channels, native, CancellationToken.None);

    /// <summary>可在背景執行並取消。原生實作無法中途打斷，會在它結束後丟棄結果。</summary>
    public List<GeometricMatchHit> Find(GeometricMatchDocument document, byte[] image, int width, int height, int channels, NativeSegmentationBridge native, CancellationToken cancellationToken)
    {
        document.Config.Clamp();
        cancellationToken.ThrowIfCancellationRequested();
        var nativeResult = native.GeomMatchFind(document, image, width, height, channels);
        cancellationToken.ThrowIfCancellationRequested();
        if (nativeResult.Success)
            return ParseHits(nativeResult.Json);
        return GeometricMatchEngine.Find(image, width, height, channels, document.Templates, document.Config, null, cancellationToken);
    }

    public static List<GeometricMatchHit> ParseHits(string json)
    {
        var hits = new List<GeometricMatchHit>();
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        if (!doc.RootElement.TryGetProperty("matches", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return hits;
        foreach (var m in arr.EnumerateArray())
        {
            hits.Add(new GeometricMatchHit
            {
                ClassId = (byte)(m.TryGetProperty("classId", out var c) ? c.GetInt32() : 1),
                X = m.TryGetProperty("x", out var x) ? x.GetDouble() : 0,
                Y = m.TryGetProperty("y", out var y) ? y.GetDouble() : 0,
                AngleDeg = m.TryGetProperty("angleDeg", out var a) ? a.GetDouble() : 0,
                Scale = m.TryGetProperty("scale", out var s) ? s.GetDouble() : 1,
                Score = m.TryGetProperty("score", out var sc) ? sc.GetDouble() : 0
            });
        }

        return hits;
    }

    public void SyncWithFlow(OpenProjectState project) =>
        Phase9Sync.Sync(project, TypeId, StudioFormat.GeometricMatchDocumentFileName);
}

public sealed class AssemblyCheckService
{
    public const string TypeId = "assembly-check";
    public const string ElTypeId = "el-assembly-check";

    public AssemblyAnnotationDocument LoadOrCreate(OpenProjectState project, string nodeId)
    {
        LocationService.RequireNode(project, nodeId, TypeId, "裝配檢查");
        var path = Path.Combine(LocationService.NodeDir(project.RootPath, nodeId), StudioFormat.AssemblyDocumentFileName);
        Directory.CreateDirectory(LocationService.NodeDir(project.RootPath, nodeId));
        var doc = File.Exists(path) ? JsonFileStore.Read<AssemblyAnnotationDocument>(path, "裝配檢查標注檔") : new AssemblyAnnotationDocument { NodeId = nodeId, Palette = LocationPaletteService.CreateDefault() };
        doc.Palette ??= LocationPaletteService.CreateDefault();
        LocationPaletteService.Normalize(doc.Palette);
        doc.Layouts ??= [];
        doc.Images ??= new Dictionary<string, LocationImageRecord>(StringComparer.OrdinalIgnoreCase);
        JsonFileStore.Write(path, doc);
        return doc;
    }

    public void Save(string projectRoot, AssemblyAnnotationDocument document)
    {
        document.Format = StudioFormat.AssemblyFormatId;
        JsonFileStore.Write(Path.Combine(LocationService.NodeDir(projectRoot, document.NodeId), StudioFormat.AssemblyDocumentFileName), document);
    }

    public ElAssemblyDocument LoadOrCreateEl(OpenProjectState project, string nodeId)
    {
        LocationService.RequireNode(project, nodeId, ElTypeId, "EL 裝配檢查");
        var path = Path.Combine(LocationService.NodeDir(project.RootPath, nodeId), StudioFormat.ElAssemblyDocumentFileName);
        Directory.CreateDirectory(LocationService.NodeDir(project.RootPath, nodeId));
        var doc = File.Exists(path) ? JsonFileStore.Read<ElAssemblyDocument>(path, "EL 裝配檢查檔") : new ElAssemblyDocument { NodeId = nodeId };
        doc.Rules ??= [];
        doc.Images ??= new Dictionary<string, ElAssemblyImageRecord>(StringComparer.OrdinalIgnoreCase);
        JsonFileStore.Write(path, doc);
        return doc;
    }

    public void SaveEl(string projectRoot, ElAssemblyDocument document)
    {
        document.Format = StudioFormat.ElAssemblyFormatId;
        JsonFileStore.Write(Path.Combine(LocationService.NodeDir(projectRoot, document.NodeId), StudioFormat.ElAssemblyDocumentFileName), document);
    }

    public void SaveElModel(string projectRoot, string nodeId, ElAssemblyModel model)
    {
        var dir = PathGuard.ResolveInside(ProjectLayout.ModelsDir(projectRoot), SegmentationService.ValidateId(nodeId, "EL 裝配節點識別碼"), "EL 裝配節點識別碼");
        Directory.CreateDirectory(dir);
        JsonFileStore.Write(Path.Combine(dir, "el-assembly-model.json"), model);
    }

    public ElAssemblyModel? TryLoadElModel(string projectRoot, string nodeId)
    {
        var path = Path.Combine(ProjectLayout.ModelsDir(projectRoot), nodeId, "el-assembly-model.json");
        return File.Exists(path) ? JsonFileStore.Read<ElAssemblyModel>(path, "EL 裝配模型") : null;
    }

    public void SyncWithFlow(OpenProjectState project)
    {
        Phase9Sync.Sync(project, TypeId, StudioFormat.AssemblyDocumentFileName);
        Phase9Sync.Sync(project, ElTypeId, StudioFormat.ElAssemblyDocumentFileName);
    }
}

public sealed class OcrService
{
    public const string TypeId = "ocr";
    public const string ElTypeId = "el-ocr";

    public OcrAnnotationDocument LoadOrCreate(OpenProjectState project, string nodeId)
    {
        LocationService.RequireNode(project, nodeId, TypeId, "字元識別");
        var path = Path.Combine(LocationService.NodeDir(project.RootPath, nodeId), StudioFormat.OcrDocumentFileName);
        Directory.CreateDirectory(LocationService.NodeDir(project.RootPath, nodeId));
        var doc = File.Exists(path) ? JsonFileStore.Read<OcrAnnotationDocument>(path, "OCR 標注檔") : new OcrAnnotationDocument { NodeId = nodeId, Palette = OcrPaletteService.CreateDefault() };
        doc.Palette ??= OcrPaletteService.CreateDefault();
        OcrPaletteService.Normalize(doc.Palette);
        doc.Images ??= new Dictionary<string, OcrImageRecord>(StringComparer.OrdinalIgnoreCase);
        doc.StringTemplates ??= [];
        doc.NodeTemplates ??= [];
        JsonFileStore.Write(path, doc);
        return doc;
    }

    public void Save(string projectRoot, OcrAnnotationDocument document)
    {
        document.Format = StudioFormat.OcrFormatId;
        JsonFileStore.Write(Path.Combine(LocationService.NodeDir(projectRoot, document.NodeId), StudioFormat.OcrDocumentFileName), document);
    }

    public List<OcrCharBox> LoadBoxes(string projectRoot, string nodeId, string imageId, string viewId)
    {
        var dir = Path.Combine(LocationService.NodeDir(projectRoot, nodeId), "chars", SegmentationService.ValidateId(imageId, "影像識別碼"));
        var path = PathGuard.ResolveInside(dir, SegmentationService.ValidateId(viewId, "視圖識別碼") + StudioFormat.OcrBoxSuffix, "OCR 字元檔名");
        return File.Exists(path) ? JsonFileStore.Read<OcrBoxFile>(path, "OCR 字元檔").Boxes ?? [] : [];
    }

    /// <summary>讀取 OCR 不學習遮罩；沒有檔案或尺寸不符時回傳全 0，不會改動原檔。</summary>
    public byte[] LoadIgnore(string projectRoot, string nodeId, string imageId, string viewId, int width, int height)
    {
        var dest = new byte[Math.Max(0, width * height)];
        var dir = Path.Combine(LocationService.NodeDir(projectRoot, nodeId), "masks", SegmentationService.ValidateId(imageId, "影像識別碼"));
        var path = PathGuard.ResolveInside(dir, SegmentationService.ValidateId(viewId, "視圖識別碼") + StudioFormat.IgnoreMaskSuffix, "不學習遮罩檔名");
        if (!File.Exists(path) || dest.Length == 0)
            return dest;
        var decoded = MaskRleCodec.DecodeBytes(File.ReadAllBytes(path), out var w, out var h);
        if (w == width && h == height && decoded.Length >= dest.Length)
            Buffer.BlockCopy(decoded, 0, dest, 0, dest.Length);
        return dest;
    }

    public void SaveView(string projectRoot, OcrAnnotationDocument document, string imageId, string viewId, int width, int height, IReadOnlyList<OcrCharBox> boxes, byte[] ignore, OcrImageStatus? forced = null)
    {
        var dir = Path.Combine(LocationService.NodeDir(projectRoot, document.NodeId), "chars", imageId);
        Directory.CreateDirectory(dir);
        JsonFileStore.Write(Path.Combine(dir, viewId + StudioFormat.OcrBoxSuffix), new OcrBoxFile { ImageId = imageId, ViewId = viewId, Width = width, Height = height, Boxes = boxes.Select(b => b.Clone()).ToList() });
        var maskDir = Path.Combine(LocationService.NodeDir(projectRoot, document.NodeId), "masks", imageId);
        Directory.CreateDirectory(maskDir);
        AtomicFileWriter.WriteAllBytes(Path.Combine(maskDir, viewId + StudioFormat.IgnoreMaskSuffix), MaskRleCodec.EncodeBytes(width, height, ignore));
        if (!document.Images.TryGetValue(imageId, out var image))
            document.Images[imageId] = image = new OcrImageRecord { ImageId = imageId };
        image.Views[viewId] = new OcrViewRecord
        {
            ViewId = viewId,
            Width = width,
            Height = height,
            Boxes = boxes.Select(b => b.Clone()).ToList(),
            HasIgnore = ignore.Any(v => v != 0)
        };
        image.HasIgnore = image.Views.Values.Any(v => v.HasIgnore);
        image.Status = forced ?? (image.Views.Values.Any(v => v.Boxes.Count > 0) ? OcrImageStatus.Ng : image.Status);
        Save(projectRoot, document);
    }

    public ElOcrDocument LoadOrCreateEl(OpenProjectState project, string nodeId)
    {
        LocationService.RequireNode(project, nodeId, ElTypeId, "EL 字元識別");
        var path = Path.Combine(LocationService.NodeDir(project.RootPath, nodeId), StudioFormat.ElOcrDocumentFileName);
        Directory.CreateDirectory(LocationService.NodeDir(project.RootPath, nodeId));
        var doc = File.Exists(path) ? JsonFileStore.Read<ElOcrDocument>(path, "EL OCR 檔") : new ElOcrDocument { NodeId = nodeId, Palette = OcrPaletteService.CreateDefault() };
        doc.Palette ??= OcrPaletteService.CreateDefault();
        doc.Images ??= new Dictionary<string, OcrImageRecord>(StringComparer.OrdinalIgnoreCase);
        doc.StringTemplates ??= [];
        JsonFileStore.Write(path, doc);
        return doc;
    }

    public void SaveEl(string projectRoot, ElOcrDocument document)
    {
        document.Format = StudioFormat.ElOcrFormatId;
        JsonFileStore.Write(Path.Combine(LocationService.NodeDir(projectRoot, document.NodeId), StudioFormat.ElOcrDocumentFileName), document);
    }

    public void SaveElModel(string projectRoot, string nodeId, ElOcrModel model)
    {
        var dir = Path.Combine(ProjectLayout.ModelsDir(projectRoot), nodeId);
        Directory.CreateDirectory(dir);
        JsonFileStore.Write(Path.Combine(dir, "el-ocr-model.json"), model);
    }

    public ElOcrModel? TryLoadElModel(string projectRoot, string nodeId)
    {
        var path = Path.Combine(ProjectLayout.ModelsDir(projectRoot), nodeId, "el-ocr-model.json");
        return File.Exists(path) ? JsonFileStore.Read<ElOcrModel>(path, "EL OCR 模型") : null;
    }

    public void SyncWithFlow(OpenProjectState project)
    {
        Phase9Sync.Sync(project, TypeId, StudioFormat.OcrDocumentFileName);
        Phase9Sync.Sync(project, ElTypeId, StudioFormat.ElOcrDocumentFileName);
    }
}

internal static class Phase9Sync
{
    public static void Sync(OpenProjectState project, string typeId, string marker)
    {
        var live = project.Flow.Nodes.Where(n => string.Equals(n.TypeId, typeId, StringComparison.OrdinalIgnoreCase)).Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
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
            LocationService.Restore(Path.Combine(ProjectLayout.TempDir(project.RootPath), StudioFormat.DeletedLabelsFolderName, nodeId), LocationService.NodeDir(project.RootPath, nodeId), labelsDir);
    }
}
