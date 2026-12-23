using VzAiStudio.Core.Format;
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
    public static BatchInferencePlan PlanAll(OpenProjectState project)
    {
        return new BatchInferencePlan
        {
            Targets = project.Catalog.Images.Where(i => !i.IsMissing).ToList()
        };
    }

    public static BatchInferencePlan PlanNewOnly(OpenProjectState project, string nodeId, string typeId)
    {
        var plan = new BatchInferencePlan();
        foreach (var image in project.Catalog.Images.Where(i => !i.IsMissing))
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
        var dir = Path.Combine(projectRoot, StudioFormat.ModelsFolderName, nodeId, StudioFormat.PredictionsFolderName);
        if (!Directory.Exists(dir))
            return false;

        string suffix = typeId switch
        {
            "segment" => StudioFormat.PredictionCacheSuffix,
            "detection" => StudioFormat.DetectionPredictionSuffix,
            "classify" => StudioFormat.ClassificationPredictionSuffix,
            "unsuper-segment" => StudioFormat.UnsuperSegPredictionSuffix,
            "unsuper-classify" => StudioFormat.UnsuperClsPredictionSuffix,
            "vlm-detection" => StudioFormat.VlmPredictionSuffix,
            _ => ".json"
        };

        return File.Exists(Path.Combine(dir, imageId + suffix)) ||
               Directory.GetFiles(dir, imageId + ".*").Length > 0;
    }
}
