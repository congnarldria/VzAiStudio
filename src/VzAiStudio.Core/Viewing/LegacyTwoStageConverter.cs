using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Viewing;

/// <summary>
/// 把「下游另匯入裁好的圖、前後段劃分不相交」的舊工程改成動態裁切流程。
/// 不刪除任何影像、標注或權重；下游原本的資料劃分會先備份。
/// </summary>
public static class LegacyTwoStageConverter
{
    public const string BackupSuffix = ".legacy-backup";

    public static bool CanConvert(OpenProjectState project, string viewConverterId) =>
        DynamicCropResolver.UsesDisjointImages(project.RootPath, project.Flow, viewConverterId);

    /// <summary>執行轉換並回傳說明。呼叫端負責儲存流程與傳入的視圖文件。</summary>
    public static string Convert(OpenProjectState project, string viewConverterId, ViewConverterDocument doc)
    {
        string root = project.RootPath;
        var src = DynamicCropResolver.FindSource(project.Flow, viewConverterId);
        if (src is not { TypeId: "segment" } || !CanConvert(project, viewConverterId))
            throw new StudioException("只有前後兩段分割使用完全不同的影像時才能轉換。");

        var svc = new SegmentationTrainingService();
        var origin = FlowNodeImageScopes.SplitImageIds(root, src.Id);
        var converted = new List<string>();
        var upstreamSplit = svc.LoadSplitOrDefault(root, src.Id);
        var hasOrigin = origin.ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var d in DynamicCropResolver.DownstreamNodes(project.Flow, viewConverterId).Where(n => n.TypeId == "segment"))
        {
            var mine = FlowNodeImageScopes.SplitImageIds(root, d.Id);
            if (mine.Count > 0 && mine.Any(hasOrigin.Contains)) continue;
            string path = SegmentationTrainingService.SplitPath(root, d.Id);
            string backup = path + BackupSuffix;
            if (File.Exists(path) && !File.Exists(backup)) File.Copy(path, backup);
            svc.SaveSplit(root, new DatasetSplitDocument
            {
                NodeId = d.Id, Mode = upstreamSplit.Mode, TrainRatio = upstreamSplit.TrainRatio, TrainCount = upstreamSplit.TrainCount,
                TrainImageIds = upstreamSplit.TrainImageIds.ToList(), TestImageIds = upstreamSplit.TestImageIds.ToList()
            });
            d.ImageScope = null;
            converted.Add($"「{d.DisplayName}」");
        }

        src.Role = FlowNodeRole.LocateTarget;
        src.ImageScope = new FlowNodeImageScope { ImageIds = origin };
        if (FlowGraph.FindNode(project.Flow, viewConverterId) is { } vc) vc.ImageScope = null;
        doc.DynamicCrop ??= new ViewDynamicCropSettings();
        doc.DynamicCrop.Enabled = true;

        return $"已轉為動態裁切流程。「{src.DisplayName}」設為定位目標，只使用 {origin.Count} 張原圖；{string.Join("、", converted)} 改用這些原圖與相同的資料劃分。"
            + $"原本的裁切圖與其標注都保留，舊劃分備份在下游模型資料夾的 {Path.GetFileName(SegmentationTrainingService.SplitPath(root, src.Id))}{BackupSuffix}。舊裁切圖上的標注不會自動搬到原圖，需要重新微調時請在原圖上標注。";
    }
}
