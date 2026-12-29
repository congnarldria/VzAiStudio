using VzAiStudio.Core.Format;
using VzAiStudio.Core.GeometricMatching;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Services;

public sealed class BatchInferencePlan
{
    public List<ProjectImageRecord> Targets { get; set; } = new();
    public int SkippedAlreadyInferred { get; set; }
}

/// <summary>
/// 一鍵推理規劃。只負責找出要跑的圖；真正推理仍交給各模組服務，失敗時誠實回報。
/// </summary>
public static class BatchInferenceService
{
    public static BatchInferencePlan PlanAll(OpenProjectState project, string? nodeId = null)
    {
        var source = nodeId is null ? project.Catalog.Images : Flow.FlowNodeImageScopes.ImagesFor(project, nodeId);
        return new BatchInferencePlan
        {
            Targets = source.Where(i => !i.IsMissing).ToList()
        };
    }

    public static BatchInferencePlan PlanNewOnly(OpenProjectState project, string nodeId, string typeId)
    {
        var plan = new BatchInferencePlan();
        foreach (var image in Flow.FlowNodeImageScopes.ImagesFor(project, nodeId).Where(i => !i.IsMissing))
        {
            if (HasPrediction(project.RootPath, nodeId, image.Id, typeId))
            {
                plan.SkippedAlreadyInferred++;
                continue;
            }

            plan.Targets.Add(image);
        }

        return plan;
    }

    public static bool HasPrediction(string projectRoot, string nodeId, string imageId, string typeId)
    {
        // 七種傳統視覺工具的結果存放於 tools/<nodeId>/results/<imageId>.vztoolres.json。
        if (VisionToolService.IsVisionTool(typeId))
            return File.Exists(VisionToolService.ResultPath(projectRoot, nodeId, imageId));

        // 幾何匹配將最近一次匹配命中保存在 labels/<nodeId>/geometry-match.vzgeo.json。
        if (string.Equals(typeId, GeometricMatchService.TypeId, StringComparison.OrdinalIgnoreCase))
        {
            var geoPath = Path.Combine(LocationService.NodeDir(projectRoot, nodeId), StudioFormat.GeometricMatchDocumentFileName);
            if (File.Exists(geoPath))
            {
                try
                {
                    var doc = JsonFileStore.Read<GeometricMatchDocument>(geoPath, "幾何匹配檔");
                    if (doc.LastResults is not null && doc.LastResults.ContainsKey(imageId))
                        return true;
                }
                catch
                {
                    // 檔案損毀時視為尚未推理，避免誤略過。
                }
            }
        }

        var dir = Path.Combine(projectRoot, StudioFormat.ModelsFolderName, nodeId, StudioFormat.PredictionsFolderName);
        if (!Directory.Exists(dir))
            return false;

        string suffix = typeId switch
        {
            "segment" => StudioFormat.PredictionCacheSuffix,
            "detection" => StudioFormat.DetectionPredictionSuffix,
            "classify" => StudioFormat.ClassificationPredictionSuffix,
            "unsuper-segment" or "el-unsuper-segment" => StudioFormat.UnsuperSegPredictionSuffix,
            "unsuper-classify" => StudioFormat.UnsuperClsPredictionSuffix,
            "vlm-detection" => StudioFormat.VlmPredictionSuffix,
            "el-classify" => ".elcls.json",
            "el-unsuper-classify" => ".elucls.json",
            "el-anomaly-classify" => ".elanom.json",
            "el-ocr" => ".elocr.json",
            "el-assembly-check" => ".elasm.json",
            _ => ".json"
        };

        return File.Exists(Path.Combine(dir, imageId + suffix)) ||
               Directory.GetFiles(dir, imageId + ".*").Length > 0;
    }
}
