using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Tooling;

namespace VzAiStudio.Core.Services;

/// <summary>第 12 階段七個傳統視覺工具的讀寫、執行、快取、刪節點封存。</summary>
public sealed class VisionToolService
{
    public static readonly HashSet<string> TypeIds = new(StringComparer.OrdinalIgnoreCase)
    {
        ToolRegistry.RegionCalcTypeId,
        ToolRegistry.ImagePreprocessTypeId,
        "blob-analysis",
        "measurement",
        "barcode",
        "camera-calibration",
        "custom-region"
    };

    private readonly VisionToolScriptEngine _scripts = new();

    public static bool IsVisionTool(string? typeId) =>
        !string.IsNullOrWhiteSpace(typeId) && TypeIds.Contains(typeId);

    public static string ToolsDir(string projectRoot) =>
        Path.Combine(projectRoot, StudioFormat.ToolsFolderName);

    public static string DocumentPath(string projectRoot, string nodeId)
    {
        var safeId = SegmentationService.ValidateId(nodeId, "傳統視覺節點識別碼");
        return PathGuard.ResolveInside(ToolsDir(projectRoot), safeId + StudioFormat.VisionToolFileSuffix, "傳統視覺設定檔名");
    }

    public static string ResultPath(string projectRoot, string nodeId, string imageId)
    {
        var safeNode = SegmentationService.ValidateId(nodeId, "傳統視覺節點識別碼");
        var safeImage = SegmentationService.ValidateId(imageId, "影像識別碼");
        var dir = Path.Combine(ToolsDir(projectRoot), safeNode, "results");
        return PathGuard.ResolveInside(dir, safeImage + StudioFormat.VisionToolResultSuffix, "傳統視覺結果檔名");
    }

    public static string CachePath(string projectRoot, string nodeId, string imageId)
    {
        var safeNode = SegmentationService.ValidateId(nodeId, "傳統視覺節點識別碼");
        var safeImage = SegmentationService.ValidateId(imageId, "影像識別碼");
        var dir = Path.Combine(ProjectLayout.CacheDir(projectRoot), StudioFormat.ToolsFolderName, safeNode);
        return PathGuard.ResolveInside(dir, safeImage + ".bmp", "傳統視覺快取檔名");
    }

    public static string DeletedArchivePath(string projectRoot, string nodeId)
    {
        var safeId = SegmentationService.ValidateId(nodeId, "傳統視覺節點識別碼");
        var dir = Path.Combine(ProjectLayout.TempDir(projectRoot), StudioFormat.DeletedToolsFolderName);
        return PathGuard.ResolveInside(dir, safeId, "已刪除傳統視覺節點識別碼");
    }

    public VisionToolDocument LoadOrCreate(OpenProjectState project, string nodeId)
    {
        var node = RequireToolNode(project, nodeId);
        Directory.CreateDirectory(ToolsDir(project.RootPath));
        var path = DocumentPath(project.RootPath, nodeId);
        VisionToolDocument doc;
        if (File.Exists(path))
        {
            doc = JsonFileStore.Read<VisionToolDocument>(path, "傳統視覺設定檔");
            Validate(doc, path);
        }
        else
        {
            doc = VisionToolDocument.CreateDefault(nodeId, node.TypeId);
        }

        Normalize(doc, node.TypeId);
        Save(project.RootPath, doc);
        return doc;
    }

    public void Save(string projectRoot, VisionToolDocument document)
    {
        Validate(document, DocumentPath(projectRoot, document.NodeId));
        Directory.CreateDirectory(ToolsDir(projectRoot));
        JsonFileStore.Write(DocumentPath(projectRoot, document.NodeId), document);
    }

    public VisionToolImageResult? TryLoadResult(string projectRoot, string nodeId, string imageId)
    {
        var path = ResultPath(projectRoot, nodeId, imageId);
        if (!File.Exists(path))
            return null;
        try
        {
            return JsonFileStore.Read<VisionToolImageResult>(path, "傳統視覺結果");
        }
        catch
        {
            return null;
        }
    }

    public RgbImageBuffer? TryLoadCache(string projectRoot, string nodeId, string imageId)
    {
        var path = CachePath(projectRoot, nodeId, imageId);
        if (!File.Exists(path))
            return null;
        try
        {
            return VisionBmpCodec.Read(path);
        }
        catch
        {
            return null;
        }
    }

    public VisionToolImageResult Execute(
        OpenProjectState project,
        VisionToolDocument document,
        string imageId,
        RgbImageBuffer image,
        VisionScriptView? view = null)
    {
        Normalize(document, document.TypeId);
        view ??= new VisionScriptView
        {
            ViewId = "full",
            Cx = image.Width * 0.5,
            Cy = image.Height * 0.5,
            Width = image.Width,
            Height = image.Height
        };

        VisionToolImageResult result;
        RgbImageBuffer? outputImage = null;
        switch (document.TypeId)
        {
            case ToolRegistry.RegionCalcTypeId:
                result = RegionCalcEngine.Run(document, CollectUpstream(project, document, imageId), image.Width, image.Height, imageId);
                break;
            case ToolRegistry.ImagePreprocessTypeId:
                outputImage = ImagePreprocessEngine.Apply(image, document.PreprocessSteps);
                var cacheRel = Path.GetRelativePath(project.RootPath, CachePath(project.RootPath, document.NodeId, imageId)).Replace('\\', '/');
                result = ImagePreprocessEngine.Run(document, image, imageId, cacheRel);
                break;
            case "blob-analysis":
                result = BlobAnalysisEngine.Run(document, image, imageId, view, _scripts);
                break;
            case "measurement":
                result = MeasurementEngine.Run(document, image, imageId, _scripts);
                break;
            case "barcode":
                result = BarcodeEngine.Run(document, image, imageId);
                break;
            case "camera-calibration":
                result = RunCalibration(document, image, imageId, out outputImage);
                break;
            case "custom-region":
                result = RunCustomRegion(document, image, imageId, view);
                break;
            default:
                throw new StudioException("不是第 12 階段傳統視覺工具：" + document.TypeId);
        }

        if (outputImage is not null)
        {
            var cachePath = CachePath(project.RootPath, document.NodeId, imageId);
            VisionBmpCodec.Write(cachePath, outputImage);
            result.CacheRelativePath = Path.GetRelativePath(project.RootPath, cachePath).Replace('\\', '/');
            result.OutputWidth = outputImage.Width;
            result.OutputHeight = outputImage.Height;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(ResultPath(project.RootPath, document.NodeId, imageId))!);
        JsonFileStore.Write(ResultPath(project.RootPath, document.NodeId, imageId), result);
        document.LastResults[imageId] = result;
        Save(project.RootPath, document);
        return result;
    }

    public VisionToolBatchResult ExecuteBatch(
        OpenProjectState project,
        VisionToolDocument document,
        IReadOnlyList<(string ImageId, RgbImageBuffer Image)> images)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var batch = new VisionToolBatchResult();
        foreach (var item in images)
            batch.Images.Add(Execute(project, document, item.ImageId, item.Image));
        sw.Stop();
        batch.TotalElapsedMs = sw.Elapsed.TotalMilliseconds;
        batch.RegionCount = batch.Images.Sum(i => i.Regions.Count);
        batch.TotalArea = batch.Images.Sum(i => i.TotalArea);
        batch.Message = $"批次完成 {batch.Images.Count} 張，區域 {batch.RegionCount}，總面積 {batch.TotalArea:0}，耗時 {batch.TotalElapsedMs:0.00} ms。";
        return batch;
    }

    public NativePluginStatus InspectNativePlugin(string? path)
    {
        var status = new NativePluginStatus { Path = path ?? "" };
        if (string.IsNullOrWhiteSpace(path))
        {
            status.Message = "尚未設定 C/C++ 原生插件路徑。本階段不自動載入任何第三方 DLL。";
            return status;
        }

        status.FileExists = File.Exists(path);
        status.AutoLoaded = false;
        status.Message = status.FileExists
            ? "已找到插件檔，但本階段不自動載入未驗證的第三方 DLL。請確認 ABI 簽章後再由後續流程啟用。"
            : "找不到指定的原生插件檔。本階段不會嘗試載入。";
        return status;
    }

    public void ArchiveDeletedNode(string projectRoot, string nodeId)
    {
        var sourceDoc = DocumentPath(projectRoot, nodeId);
        var sourceDir = Path.Combine(ToolsDir(projectRoot), SegmentationService.ValidateId(nodeId, "傳統視覺節點識別碼"));
        var dest = DeletedArchivePath(projectRoot, nodeId);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        if (Directory.Exists(dest))
            Directory.Delete(dest, recursive: true);
        Directory.CreateDirectory(dest);
        if (File.Exists(sourceDoc))
            File.Move(sourceDoc, Path.Combine(dest, Path.GetFileName(sourceDoc)));
        if (Directory.Exists(sourceDir))
        {
            var destResults = Path.Combine(dest, "node");
            Directory.Move(sourceDir, destResults);
        }
    }

    public void RestoreDeletedNode(string projectRoot, string nodeId)
    {
        var archive = DeletedArchivePath(projectRoot, nodeId);
        if (!Directory.Exists(archive))
            return;
        Directory.CreateDirectory(ToolsDir(projectRoot));
        var archivedDoc = Path.Combine(archive, nodeId + StudioFormat.VisionToolFileSuffix);
        var destDoc = DocumentPath(projectRoot, nodeId);
        if (File.Exists(archivedDoc))
        {
            if (File.Exists(destDoc))
                File.Delete(destDoc);
            File.Move(archivedDoc, destDoc);
        }

        var archivedDir = Path.Combine(archive, "node");
        var destDir = Path.Combine(ToolsDir(projectRoot), nodeId);
        if (Directory.Exists(archivedDir))
        {
            if (Directory.Exists(destDir))
                Directory.Delete(destDir, recursive: true);
            Directory.Move(archivedDir, destDir);
        }

        try { Directory.Delete(archive, recursive: true); } catch { /* 封存殘檔可忽略 */ }
    }

    public void SyncWithFlow(OpenProjectState project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var live = project.Flow.Nodes
            .Where(n => IsVisionTool(n.TypeId))
            .Select(n => n.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var dir = ToolsDir(project.RootPath);
        if (Directory.Exists(dir))
        {
            foreach (var file in Directory.GetFiles(dir, "*" + StudioFormat.VisionToolFileSuffix))
            {
                var name = Path.GetFileName(file);
                var nodeId = name[..^StudioFormat.VisionToolFileSuffix.Length];
                if (!live.Contains(nodeId))
                    ArchiveDeletedNode(project.RootPath, nodeId);
            }
        }

        foreach (var nodeId in live)
            RestoreDeletedNode(project.RootPath, nodeId);
    }

    public static void Validate(VisionToolDocument document, string path)
    {
        if (!string.Equals(document.Format, StudioFormat.VisionToolFormatId, StringComparison.OrdinalIgnoreCase))
            throw new StudioException($"傳統視覺設定檔格式不符：{path}");
        document.NodeId = SegmentationService.ValidateId(document.NodeId, "傳統視覺節點識別碼");
    }

    public static void Normalize(VisionToolDocument document, string typeId)
    {
        document.Format = StudioFormat.VisionToolFormatId;
        document.FormatVersion = StudioFormat.CurrentFormatVersion;
        document.TypeId = string.IsNullOrWhiteSpace(document.TypeId) ? typeId : document.TypeId;
        document.SourceNodeIds ??= [];
        document.ManualRegions ??= [];
        document.PreprocessSteps ??= VisionToolDocument.CreateDefaultPreprocessSteps();
        document.MorphSteps ??= [];
        document.BlobFilter ??= new BlobFeatureFilter();
        document.MeasurementItems ??= [];
        document.ManualCorrespondences ??= [];
        document.LastResults ??= new Dictionary<string, VisionToolImageResult>(StringComparer.OrdinalIgnoreCase);
        document.CustomTrainState ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        document.BlobScriptSource ??= VisionToolDocument.DefaultBlobScript;
        document.MeasurementScriptSource ??= VisionToolDocument.DefaultMeasurementScript;
        document.CustomTrainScript ??= VisionToolDocument.DefaultCustomTrainScript;
        document.CustomInferScript ??= VisionToolDocument.DefaultCustomInferScript;
        document.FilterArea ??= new VisionNumericRange();
        document.FilterLongSide ??= new VisionNumericRange();
        document.FilterShortSide ??= new VisionNumericRange();
        document.FilterRoundness ??= new VisionNumericRange();
        document.FilterMinX ??= new VisionNumericRange();
        document.FilterMinY ??= new VisionNumericRange();
        document.FilterMaxX ??= new VisionNumericRange();
        document.FilterMaxY ??= new VisionNumericRange();
        document.BarcodeRoi ??= new VisionRect();
    }

    private List<IReadOnlyList<VisionRegion>> CollectUpstream(OpenProjectState project, VisionToolDocument document, string imageId)
    {
        var groups = new List<IReadOnlyList<VisionRegion>>();
        var sourceIds = document.SourceNodeIds.Count > 0
            ? document.SourceNodeIds
            : FlowGraph.Incoming(project.Flow, document.NodeId).Select(e => e.FromNodeId).ToList();

        foreach (var sourceId in sourceIds)
        {
            var node = FlowGraph.FindNode(project.Flow, sourceId);
            if (node is null)
                continue;
            if (string.Equals(node.TypeId, ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var up in FlowGraph.Incoming(project.Flow, node.Id))
                    AddRegionsFromNode(project, up.FromNodeId, imageId, groups);
                continue;
            }

            AddRegionsFromNode(project, node.Id, imageId, groups);
        }

        return groups;
    }

    private void AddRegionsFromNode(OpenProjectState project, string nodeId, string imageId, List<IReadOnlyList<VisionRegion>> groups)
    {
        var loaded = TryLoadResult(project.RootPath, nodeId, imageId);
        if (loaded is not null)
        {
            groups.Add(loaded.Regions);
            return;
        }

        var sample = Judgment.JudgmentSampleBuilder.BuildNode(
            project,
            FlowGraph.FindNode(project.Flow, nodeId) ?? new FlowNodeRecord { Id = nodeId, TypeId = "" },
            imageId,
            Judgment.JudgmentImage.Empty(1, 1));
        if (sample.Regions.Count == 0)
            return;
        groups.Add(sample.Regions.Select(r => new VisionRegion
        {
            ClassName = r.ClassName,
            SourceNodeId = nodeId,
            Area = r.Area,
            LongSide = r.LongSide,
            ShortSide = r.ShortSide,
            CentroidX = r.CenterX,
            CentroidY = r.CenterY,
            MinX = r.X,
            MinY = r.Y,
            MaxX = r.X + r.Width,
            MaxY = r.Y + r.Height,
            Contour =
            [
                new VisionPoint(r.X, r.Y),
                new VisionPoint(r.X + r.Width, r.Y),
                new VisionPoint(r.X + r.Width, r.Y + r.Height),
                new VisionPoint(r.X, r.Y + r.Height)
            ]
        }).ToList());
    }

    private static VisionToolImageResult RunCalibration(VisionToolDocument document, RgbImageBuffer image, string imageId, out RgbImageBuffer output)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        List<CalibrationCorrespondence> pairs;
        if (document.UseManualCorrespondences && document.ManualCorrespondences.Count >= 4)
            pairs = document.ManualCorrespondences;
        else
            pairs = CameraCalibrationEngine.DetectChessboard(image, document.ChessboardInnerCols, document.ChessboardInnerRows, document.ChessboardSquareMm);

        var calib = CameraCalibrationEngine.Calibrate(pairs, image.Width, image.Height);
        document.Calibration = calib;
        output = CameraCalibrationEngine.UndistortAndWarp(image, calib);
        sw.Stop();
        return new VisionToolImageResult
        {
            ImageId = imageId,
            NodeId = document.NodeId,
            TypeId = document.TypeId,
            Success = true,
            Calibration = calib,
            OutputWidth = output.Width,
            OutputHeight = output.Height,
            ElapsedMs = sw.Elapsed.TotalMilliseconds,
            Message = calib.Message + $" 耗時 {sw.Elapsed.TotalMilliseconds:0.00} ms。"
        };
    }

    private VisionToolImageResult RunCustomRegion(VisionToolDocument document, RgbImageBuffer image, string imageId, VisionScriptView view)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var plugin = InspectNativePlugin(document.NativePluginPath);
        var infer = _scripts.RunCustomInfer(document.CustomInferScript, image, view, document.CustomTrainState);
        sw.Stop();
        if (!infer.Success)
        {
            return new VisionToolImageResult
            {
                ImageId = imageId,
                NodeId = document.NodeId,
                TypeId = document.TypeId,
                Success = false,
                ElapsedMs = sw.Elapsed.TotalMilliseconds,
                Message = infer.Message + " " + plugin.Message
            };
        }

        return new VisionToolImageResult
        {
            ImageId = imageId,
            NodeId = document.NodeId,
            TypeId = document.TypeId,
            Success = true,
            Regions = infer.Regions,
            RegionCount = infer.Regions.Count,
            TotalArea = infer.Regions.Sum(r => r.Area),
            ElapsedMs = sw.Elapsed.TotalMilliseconds,
            Message = infer.Message + " " + plugin.Message
        };
    }

    public VisionScriptResult TrainCustom(VisionToolDocument document, RgbImageBuffer image)
    {
        var result = _scripts.RunCustomTrain(document.CustomTrainScript, image, document.CustomTrainState);
        if (result.Success)
            document.CustomTrainState = result.State;
        return result;
    }

    private static FlowNodeRecord RequireToolNode(OpenProjectState project, string nodeId)
    {
        var node = FlowGraph.FindNode(project.Flow, nodeId);
        if (node is null || !IsVisionTool(node.TypeId))
            throw new StudioException("找不到傳統視覺工具節點。");
        return node;
    }
}
