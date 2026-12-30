using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Flow;

/// <summary>
/// 判斷流程節點目前能不能從流程列開始訓練或推論。只讀專案真實資料，不改檔。
/// </summary>
public static class FlowNodeJobReadiness
{
    /// <summary>此類型是否在流程列顯示訓練／推論圖示。</summary>
    public static bool ShowsJobIcons(string? typeId)
    {
        if (string.IsNullOrWhiteSpace(typeId))
            return false;
        if (!ToolRegistry.TryGet(typeId, out var descriptor))
            return false;
        return descriptor.TrainingKind is FlowTrainingKind.DeepLearning or FlowTrainingKind.LightweightModeling;
    }

    /// <summary>流程列捷徑目前已接上既有指令的類型。先完整支援分割。</summary>
    public static bool SupportsStripJobs(string? typeId) =>
        string.Equals(typeId, "segment", StringComparison.OrdinalIgnoreCase);

    /// <summary>計算分割節點已標成 OK 或 NG 的影像張數。</summary>
    public static int CountLabeledSegmentationImages(SegmentationAnnotationDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        int count = 0;
        foreach (var image in document.Images.Values)
        {
            if (image.Status is SegmentationImageStatus.Ok or SegmentationImageStatus.Ng)
                count++;
        }

        return count;
    }

    /// <summary>分割節點是否已有可推論的權重與模型描述。</summary>
    public static bool HasSegmentationModel(string projectRoot, string nodeId)
    {
        var metaPath = SegmentationTrainingService.MetaPath(projectRoot, nodeId);
        var weights = SegmentationTrainingService.WeightsPath(projectRoot, nodeId);
        return File.Exists(metaPath) && File.Exists(weights);
    }

    /// <summary>讀取上次訓練／推論留下的真實耗時；沒有紀錄時各欄為 0。</summary>
    public static SegmentationTimingSnapshot ReadSegmentationTiming(SegmentationTrainingService training, string projectRoot, string nodeId)
    {
        ArgumentNullException.ThrowIfNull(training);
        var eval = training.TryLoadEval(projectRoot, nodeId);
        var curves = training.LoadCurvesOrDefault(projectRoot, nodeId);
        int lastEpochs = curves.Points.Count;
        return new SegmentationTimingSnapshot
        {
            TotalMs = eval?.Timing.TotalMs ?? 0,
            EpochAvgMs = eval?.Timing.EpochAvgMs ?? 0,
            ImageAvgMs = eval?.Timing.ImageAvgMs ?? 0,
            LastEpochs = lastEpochs
        };
    }
}

/// <summary>分割節點上次作業留下的真實耗時。</summary>
public sealed class SegmentationTimingSnapshot
{
    public double TotalMs { get; init; }
    public double EpochAvgMs { get; init; }
    public double ImageAvgMs { get; init; }
    public int LastEpochs { get; init; }
}
