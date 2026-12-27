using VzAiStudio.Core.Flow;
using VzAiStudio.Core.GeometricMatching;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Viewing;

/// <summary>動態定位／幾何匹配對齊視圖的解析結果。</summary>
public sealed class LocationAlignmentResolution
{
    /// <summary>是否啟用了定位對齊且流程中存在對應的上游幾何匹配／定位節點。</summary>
    public bool Active { get; init; }
    public string? SourceNodeId { get; init; }
    public string? SourceTypeId { get; init; }
    public List<AlignedTargetPose> Poses { get; init; } = [];
    public List<ViewItem> Views { get; init; } = [];
    public string StatusNote { get; init; } = "";
}

/// <summary>
/// 統一解析上游「幾何匹配（geometry-match）」或「定位（location）」結果並轉成轉正對齊視圖。
/// 供主畫面一鍵推理、工廠模式、SDK 流程管線與視圖轉換器 UI 共用，確保四處行為完全一致。
/// </summary>
public static class LocationAlignmentResolver
{
    public static LocationAlignmentResolution Resolve(
        OpenProjectState project,
        string viewConverterNodeId,
        ViewConverterDocument vcDoc,
        string cacheImageId,
        string viewLookupImageId,
        RgbImageBuffer? decoded,
        GeometricMatchService geomService,
        LocationTrainingService locationTraining,
        NativeSegmentationBridge native,
        bool allowRealtimeUpstreamMatch = true)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(vcDoc);
        ArgumentNullException.ThrowIfNull(geomService);
        ArgumentNullException.ThrowIfNull(locationTraining);
        ArgumentNullException.ThrowIfNull(native);

        var align = vcDoc.LocationAlign;
        if (align is null || !align.Enabled)
            return new LocationAlignmentResolution { Active = false };

        var srcNode = LocationAlignmentEngine.FindUpstreamAlignmentSource(project.Flow, viewConverterNodeId);
        if (srcNode is null)
        {
            return new LocationAlignmentResolution
            {
                Active = false,
                StatusNote = "已勾選定位對齊，但上游找不到幾何匹配或定位節點，已回退既有視圖規則。"
            };
        }

        List<AlignedTargetPose> poses;
        if (string.Equals(srcNode.TypeId, LocationAlignmentEngine.GeometricMatchTypeId, StringComparison.OrdinalIgnoreCase))
        {
            poses = ResolveGeometricMatchPoses(
                project, srcNode, cacheImageId, viewLookupImageId, decoded,
                geomService, native, allowRealtimeUpstreamMatch);
        }
        else
        {
            poses = ResolveLocationPoses(
                project, srcNode, align, cacheImageId, viewLookupImageId, decoded,
                locationTraining, allowRealtimeUpstreamMatch);
        }

        var views = LocationAlignmentEngine.BuildAlignedViews(poses, align, $"align_{srcNode.Id}");
        string note = views.Count == 0
            ? $"上游「{srcNode.DisplayName}」未偵測到符合條件的目標（0 筆），已略過下游分割並回報空結果。"
            : $"已依上游「{srcNode.DisplayName}」偵測結果自動產生 {views.Count} 個轉正對齊視圖。";

        return new LocationAlignmentResolution
        {
            Active = true,
            SourceNodeId = srcNode.Id,
            SourceTypeId = srcNode.TypeId,
            Poses = poses,
            Views = views,
            StatusNote = note
        };
    }

    private static List<AlignedTargetPose> ResolveGeometricMatchPoses(
        OpenProjectState project,
        FlowNodeRecord srcNode,
        string cacheImageId,
        string viewLookupImageId,
        RgbImageBuffer? decoded,
        GeometricMatchService geomService,
        NativeSegmentationBridge native,
        bool allowRealtimeUpstreamMatch)
    {
        var geoDoc = geomService.LoadOrCreate(project, srcNode.Id);
        List<GeometricMatchHit>? hits = null;

        if (!string.IsNullOrWhiteSpace(cacheImageId) &&
            geoDoc.LastResults.TryGetValue(cacheImageId, out var cachedHits))
        {
            hits = cachedHits;
        }
        else if (allowRealtimeUpstreamMatch && decoded is not null && geoDoc.Templates.Count > 0)
        {
            hits = geomService.Find(geoDoc, decoded.Rgb, decoded.Width, decoded.Height, 3, native);
        }
        else if (!string.IsNullOrWhiteSpace(viewLookupImageId) &&
                 geoDoc.LastResults.TryGetValue(viewLookupImageId, out var lookupHits))
        {
            hits = lookupHits;
        }

        return LocationAlignmentEngine.ExtractFromGeometricMatch(srcNode.Id, geoDoc, hits);
    }

    private static List<AlignedTargetPose> ResolveLocationPoses(
        OpenProjectState project,
        FlowNodeRecord srcNode,
        ViewLocationAlignSettings align,
        string cacheImageId,
        string viewLookupImageId,
        RgbImageBuffer? decoded,
        LocationTrainingService locationTraining,
        bool allowRealtimeUpstreamMatch)
    {
        LocationPredictionCache? cache = null;
        if (!string.IsNullOrWhiteSpace(cacheImageId))
            cache = locationTraining.TryLoadPrediction(project.RootPath, srcNode.Id, cacheImageId);

        if (cache is null && allowRealtimeUpstreamMatch && decoded is not null)
        {
            var inferCall = locationTraining.InferImage(
                project.RootPath, srcNode.Id, cacheImageId,
                new LocationTrainConfig(), new LocationInferConfig(),
                decoded.Rgb, decoded.Width, decoded.Height, 3);
            if (inferCall.Success)
                cache = locationTraining.TryLoadPrediction(project.RootPath, srcNode.Id, cacheImageId);
        }

        if (cache is null && !string.IsNullOrWhiteSpace(viewLookupImageId) &&
            !string.Equals(viewLookupImageId, cacheImageId, StringComparison.OrdinalIgnoreCase))
        {
            cache = locationTraining.TryLoadPrediction(project.RootPath, srcNode.Id, viewLookupImageId);
        }

        return LocationAlignmentEngine.ExtractFromLocation(
            srcNode.Id, cache, align.RoiWidth, align.RoiHeight, align.PreferPoseOverRawPoints);
    }
}
