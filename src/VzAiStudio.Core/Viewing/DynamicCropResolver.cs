using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Runtime.Pipeline;

namespace VzAiStudio.Core.Viewing;

/// <summary>視圖轉換「依上游分割結果動態裁切」設定。</summary>
public sealed class ViewDynamicCropSettings
{
    /// <summary>是否啟用。null 表示自動：分割接分割、且沒有套用自訂視圖時啟用。</summary>
    public bool? Enabled { get; set; }
    /// <summary>四邊外擴餘量（像素）。</summary>
    public int Padding { get; set; }
    /// <summary>依個體方向旋轉轉正，預設關閉。</summary>
    public bool EnableRotation { get; set; }
    /// <summary>小於此面積的區塊不裁切。</summary>
    public int MinComponentArea { get; set; } = 1;
    /// <summary>最多裁切幾個（取面積大者）；0 表示不限。</summary>
    public int MaxComponents { get; set; }
    /// <summary>固定裁切寬高；0 表示依外框。</summary>
    public int FixedWidth { get; set; }
    public int FixedHeight { get; set; }
    /// <summary>只裁切此上游類別；0 表示全部。</summary>
    public int ClassId { get; set; }

    public void Clamp()
    {
        Padding = Math.Clamp(Padding, 0, 4096);
        MinComponentArea = Math.Max(1, MinComponentArea);
        MaxComponents = Math.Max(0, MaxComponents);
        FixedWidth = Math.Clamp(FixedWidth, 0, ViewImageCropper.MaxOutputSide);
        FixedHeight = Math.Clamp(FixedHeight, 0, ViewImageCropper.MaxOutputSide);
        ClassId = Math.Clamp(ClassId, 0, 255);
    }

    public ViewDynamicCropSettings Clone() => (ViewDynamicCropSettings)MemberwiseClone();
}

/// <summary>動態裁切找到的一個個體，矩形皆為原圖座標。</summary>
public sealed class DynamicCropInstance
{
    public string ViewId { get; set; } = "";
    public string SourceNodeId { get; set; } = "";
    public int ClassId { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int Area { get; set; }
    public double Score { get; set; }
    public int CropX { get; set; }
    public int CropY { get; set; }
    public int CropWidth { get; set; }
    public int CropHeight { get; set; }
    public ViewItem View { get; set; } = new();
}

/// <summary>一張影像的動態裁切結果。</summary>
public sealed class DynamicCropResolution
{
    /// <summary>上游是否已有推理結果。false 時 Views 必為空。</summary>
    public bool HasUpstreamResult { get; init; }
    public List<ViewItem> Views { get; init; } = [];
    /// <summary>與 Views 一一對應的個體資訊。</summary>
    public List<DynamicCropInstance> Instances { get; init; } = [];
    public string StatusNote { get; init; } = "";
}

/// <summary>
/// 工作站端的動態裁切。裁切範圍與取樣都交給產線 SDK 的 <see cref="VzCropPlanner"/>，兩邊結果一致。
/// </summary>
public static class DynamicCropResolver
{
    public static bool IsSupportedSource(string? typeId) => typeId is "segment" or "unsuper-segment" or "detection" or "location";

    /// <summary>直接接在視圖轉換前面、可提供裁切區塊的節點。</summary>
    public static FlowNodeRecord? FindSource(FlowDocument flow, string viewConverterId) =>
        FlowGraph.Incoming(flow, viewConverterId).Select(e => FlowGraph.FindNode(flow, e.FromNodeId))
            .FirstOrDefault(n => n is not null && IsSupportedSource(n.TypeId));

    /// <summary>此視圖轉換實際是否使用動態裁切（只看流程與視圖檔）。有工程路徑時請用另一個多載。</summary>
    public static bool IsActive(FlowDocument flow, string viewConverterId, ViewConverterDocument doc)
    {
        var s = doc.DynamicCrop;
        if (s?.Enabled is bool chosen) return chosen;
        if (doc.LocationAlign is { Enabled: true }) return false;
        var src = FindSource(flow, viewConverterId);
        if (src is null || src.Role == FlowNodeRole.Defect) return false;
        var down = Downstream(flow, viewConverterId);
        if (down.Count == 0) return false;
        bool byRole = src.Role == FlowNodeRole.LocateTarget;
        if (!byRole && (src.TypeId != "segment" || down.Any(n => n.TypeId != "segment"))) return false;
        return !HasCustomViews(doc);
    }

    /// <summary>此視圖轉換實際是否使用動態裁切。所有呼叫端都應經過這裡判斷。</summary>
    public static bool IsActive(string projectRoot, FlowDocument flow, string viewConverterId, ViewConverterDocument doc)
    {
        if (!IsActive(flow, viewConverterId, doc)) return false;
        if (doc.DynamicCrop?.Enabled is not null) return true;
        var src = FindSource(flow, viewConverterId)!;
        if (src.Role == FlowNodeRole.LocateTarget) return true;
        // 舊工程把裁好的圖另外匯入、前後段各用不同影像時，維持原本的整張圖行為。
        return !UsesDisjointImages(projectRoot, flow, viewConverterId);
    }

    private static List<FlowNodeRecord> Downstream(FlowDocument flow, string id) =>
        FlowGraph.Outgoing(flow, id).Select(e => FlowGraph.FindNode(flow, e.ToNodeId)).Where(n => n is not null).Select(n => n!).ToList();

    /// <summary>是否已有手動或其他方式建立的靜態視圖（含尚未套用的）。</summary>
    public static bool HasCustomViews(ViewConverterDocument doc)
    {
        static bool Custom(ViewItem v) => v.Source is not (ViewSourceKind.Default or ViewSourceKind.DynamicCrop);
        var applied = doc.Applied ? (doc.LastApplied ?? []).SelectMany(a => a.Views ?? []).ToList() : [];
        if (applied.Any(Custom)) return true;
        return (doc.Images?.Values ?? Enumerable.Empty<ImageViewState>()).Any(i => (i.Views ?? []).Any(Custom));
    }

    /// <summary>前後兩段分割的資料劃分完全不相交。</summary>
    public static bool UsesDisjointImages(string projectRoot, FlowDocument flow, string viewConverterId)
    {
        var src = FindSource(flow, viewConverterId);
        if (src?.TypeId != "segment") return false;
        var svc = new SegmentationTrainingService();
        HashSet<string> Ids(string id)
        {
            var split = svc.LoadSplitOrDefault(projectRoot, id);
            return split.TrainImageIds.Concat(split.TestImageIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        var up = Ids(src.Id);
        foreach (var d in Downstream(flow, viewConverterId))
            if (ScopesDisjoint(FlowNodeImageScopes.Effective(flow, src.Id), FlowNodeImageScopes.Effective(flow, d.Id))) return true;
        if (up.Count == 0) return false;
        foreach (var d in Downstream(flow, viewConverterId).Where(n => n.TypeId == "segment"))
        {
            var down = Ids(d.Id);
            if (down.Count > 0 && !down.Overlaps(up)) return true;
        }
        return false;
    }

    private static bool ScopesDisjoint(FlowNodeImageScope? a, FlowNodeImageScope? b)
    {
        if (a is null || b is null || ReferenceEquals(a, b)) return false;
        if (a.ImageIds is not null && b.ImageIds is not null && !a.ImageIds.Intersect(b.ImageIds, StringComparer.OrdinalIgnoreCase).Any()) return true;
        return !string.IsNullOrEmpty(a.FileNamePrefix) && string.Equals(a.FileNamePrefix, b.FileNamePrefix, StringComparison.OrdinalIgnoreCase) && a.ExcludePrefix != b.ExcludePrefix;
    }

    internal static List<FlowNodeRecord> DownstreamNodes(FlowDocument flow, string id) => Downstream(flow, id);

    /// <summary>找出 nodeId 上游已啟用動態裁切的視圖轉換；沒有則回傳 null。</summary>
    public static (string Id, ViewConverterDocument Doc)? FindActive(OpenProjectState project, string nodeId)
    {
        var id = UpstreamViewResolver.FindUpstreamViewConverter(project.Flow, nodeId);
        if (id is null) return null;
        var doc = new ViewConverterService().PeekOrDefault(project.RootPath, id);
        return IsActive(project.RootPath, project.Flow, id, doc) ? (id, doc) : null;
    }

    /// <summary>
    /// 分割標注畫面用的即時動態裁切視圖。未啟用回傳 null；上游沒有結果時視圖清單為空。
    /// </summary>
    public static UpstreamViewResolution? ResolveForEditor(OpenProjectState project, string nodeId, string imageId, int width, int height)
    {
        if (FindActive(project, nodeId) is not { } dc) return null;
        var res = new UpstreamViewResolution { HasUpstream = true };
        try
        {
            var crop = ResolveCached(project, dc.Id, dc.Doc, imageId, width, height);
            res.Applied = crop.HasUpstreamResult;
            res.AppliedViews.AddRange(crop.Views);
            res.StatusNote = crop.HasUpstreamResult ? crop.StatusNote : crop.StatusNote + "（可在視圖轉換「動態裁切」分頁產生全部視圖）";
        }
        catch (StudioException ex) { res.StatusNote = ex.Message; }
        return res;
    }

    internal static VzCropSpec ToSpec(ViewDynamicCropSettings s) =>
        new() { Mode = VzCropMode.Components, ClassIds = s.ClassId > 0 ? [s.ClassId] : [] };

    internal static int CountAccepted(ViewConverterDocument doc, List<(int ClassId, int Area)> regions)
    {
        var s = (doc.DynamicCrop ?? new()).Clone();
        s.Clamp();
        var cfg = new VzFlowStageConfig();
        FillConfig(s, cfg);
        return VzCropPlanner.Plan(VzViewTransform.Identity(1, 1), regions.Select(r => new VzComponent { ClassId = r.ClassId, Area = r.Area }).ToList(), ToSpec(s), cfg).Count;
    }

    internal static void FillConfig(ViewDynamicCropSettings s, VzFlowStageConfig c)
    {
        c.CropPadding = s.Padding;
        c.EnableRotationDeskew = s.EnableRotation;
        c.MinComponentArea = s.MinComponentArea;
        c.MaxComponents = s.MaxComponents;
        c.FixedCropWidth = s.FixedWidth;
        c.FixedCropHeight = s.FixedHeight;
        c.Clamp();
    }

    public static VzViewTransform ToTransform(int imageWidth, int imageHeight, ViewItem view)
    {
        var (w, h) = ViewImageCropper.GetOutputSize(view);
        return VzViewTransform.Identity(imageWidth, imageHeight).Child(view.Cx, view.Cy, w, h, view.AngleDeg);
    }

    public static byte[] Extract(byte[] pixels, int width, int height, int channels, ViewItem view) =>
        VzCropPlanner.Extract(pixels, width, height, channels, ToTransform(width, height, view));

    /// <summary>
    /// 依上游推理快取算出此影像的裁切視圖。上游沒有結果且 <paramref name="inferUpstream"/> 不為 null 時先推理上游。
    /// 沒有區塊時回傳空清單，不會退回整張圖。
    /// </summary>
    public static DynamicCropResolution Resolve(OpenProjectState project, string viewConverterId, ViewConverterDocument doc,
        string imageId, RgbImageBuffer image, Func<FlowNodeRecord, NativeCallResult>? inferUpstream = null) =>
        ResolveCore(project, viewConverterId, doc, imageId, image.Width, image.Height,
            () => JudgmentImage.FromRgb(image).GrayPixels, inferUpstream);

    /// <summary>不需要影像像素的版本，供畫面列出視圖與綜合判定使用。</summary>
    public static DynamicCropResolution ResolveCached(OpenProjectState project, string viewConverterId, ViewConverterDocument doc,
        string imageId, int width, int height, byte[]? gray = null)
    {
        // 尺寸未知時以上游推理快取為準。
        if (width <= 0 || height <= 0)
        {
            var src = FindSource(project.Flow, viewConverterId);
            var rec = project.Catalog?.Images?.FirstOrDefault(i => i.Id == imageId);
            width = rec?.Width ?? 0; height = rec?.Height ?? 0;
            if (src?.TypeId == "segment" && new SegmentationTrainingService().TryLoadPrediction(project.RootPath, src.Id, imageId) is { } m)
                (width, height) = (m.Width, m.Height);
            if ((width <= 0 || height <= 0) && rec is not null)
            {
                var path = ProjectService.ResolveImagePath(project.RootPath, rec);
                if (File.Exists(path)) { var b = Inference.OneClickInferenceService.DecodeImageFile(path); (width, height) = (b.Width, b.Height); }
            }
            if (width <= 0 || height <= 0) return new DynamicCropResolution { StatusNote = "不知道此影像的尺寸，無法計算動態裁切。" };
        }
        return ResolveCore(project, viewConverterId, doc, imageId, width, height,
            () => gray is not null && gray.Length == width * height ? gray : SegmentationPostProcessor.TryLoadGray(project.RootPath, imageId, width, height), null);
    }

    private static DynamicCropResolution ResolveCore(OpenProjectState project, string viewConverterId, ViewConverterDocument doc,
        string imageId, int width, int height, Func<byte[]?> loadGray, Func<FlowNodeRecord, NativeCallResult>? inferUpstream)
    {
        var src = FindSource(project.Flow, viewConverterId)
            ?? throw new StudioException("動態裁切需要在視圖轉換前直接接上分割、非監督分割、檢測或定位模組。");
        string root = project.RootPath;
        bool Has() => src.TypeId switch
        {
            "segment" => new SegmentationTrainingService().HasPrediction(root, src.Id, imageId),
            "unsuper-segment" => new UnsupervisedSegTrainingService().TryLoadScoreCache(root, src.Id, imageId) is not null,
            "detection" => new DetectionTrainingService().TryLoadPrediction(root, src.Id, imageId) is not null,
            _ => new LocationTrainingService().TryLoadPrediction(root, src.Id, imageId) is not null
        };
        if (!Has())
        {
            if (inferUpstream is null)
                return new DynamicCropResolution { StatusNote = $"上游「{src.DisplayName}」在此影像尚無推理結果，請先推理。" };
            var call = inferUpstream(src);
            if (!call.Success)
                throw new StudioException($"動態裁切前推理上游「{src.DisplayName}」失敗：{call.Message}");
            if (!Has())
                throw new StudioException($"上游「{src.DisplayName}」沒有產生可供裁切的推理結果。");
        }

        var settings = (doc.DynamicCrop ?? new()).Clone();
        settings.Clamp();
        var spec = ToSpec(settings);
        var cfg = new VzFlowStageConfig();
        FillConfig(settings, cfg);
        var whole = VzViewTransform.Identity(width, height);
        List<VzPlannedCrop> plans;
        List<VzComponent> comps;
        List<double> scores;

        switch (src.TypeId)
        {
            case "segment":
            {
                var svc = new SegmentationTrainingService();
                var map = svc.TryLoadPrediction(root, src.Id, imageId)!;
                if (map.Width != width || map.Height != height)
                    throw new StudioException($"上游「{src.DisplayName}」的推理快取尺寸與影像不符，請重新推理。");
                var infer = svc.LoadThresholdsOrDefault(root, src.Id);
                infer.ShowFilteredRegions = false;
                var gray = infer.MinBackgroundGrayDiff > 0 ? loadGray() : null;
                var regions = SegmentationThresholdEngine.Apply(map, infer, gray).Regions;
                scores = regions.Select(r => (double)r.Score).ToList();
                comps = regions.Select(r => new VzComponent
                    { ClassId = r.ClassId, MinX = r.MinX, MinY = r.MinY, MaxX = r.MaxX, MaxY = r.MaxY, Area = r.Area, Pixels = r.PixelIndices }).ToList();
                plans = VzCropPlanner.Plan(whole, comps, spec, cfg);
                break;
            }
            case "unsuper-segment":
            {
                var svc = new UnsupervisedSegTrainingService();
                var cache = svc.TryLoadScoreCache(root, src.Id, imageId)!;
                if (cache.Width != width || cache.Height != height)
                    throw new StudioException($"上游「{src.DisplayName}」的推理快取尺寸與影像不符，請重新推理。");
                var regions = UnsupervisedSegPostProcess.Apply(cache.Scores, cache.Width, cache.Height, svc.LoadInferOrDefault(root, src.Id)).Regions;
                scores = regions.Select(r => (double)r.Score).ToList();
                comps = regions.Select(r => new VzComponent
                    { ClassId = 1, MinX = r.MinX, MinY = r.MinY, MaxX = r.MaxX, MaxY = r.MaxY, Area = r.Area, Pixels = r.PixelIndices }).ToList();
                plans = VzCropPlanner.Plan(whole, comps, spec, cfg);
                break;
            }
            default:
            {
                comps = []; scores = [];
                if (src.TypeId == "detection")
                {
                    var svc = new DetectionTrainingService();
                    var cache = svc.TryLoadPrediction(root, src.Id, imageId) ?? throw new StudioException("檢測動態裁切的上游須使用整張圖。");
                    foreach (var b in DetectionNmsEngine.Apply(cache.RawBoxes, svc.LoadThresholdsOrDefault(root, src.Id)).OrderBy(b => b.Y).ThenBy(b => b.X))
                        { scores.Add(b.Score); comps.Add(Box(b.ClassId, b.X, b.Y, b.Width, b.Height)); }
                }
                else
                {
                    var cache = new LocationTrainingService().TryLoadPrediction(root, src.Id, imageId) ?? throw new StudioException("定位動態裁切的上游須使用整張圖。");
                    foreach (var p in cache.RawPoints)
                        { scores.Add(p.Score); comps.Add(Box(p.ClassId, p.X - p.Width / 2, p.Y - p.Height / 2, p.Width, p.Height)); }
                }
                plans = VzCropPlanner.Plan(whole, comps, spec, cfg);
                break;
            }
        }

        // 識別碼依序號固定，重新套用時已存在的標注仍能對得上。
        var views = plans.Select((p, i) => new ViewItem
        {
            ViewId = $"dyn_{i + 1}",
            TransformGroupId = $"{imageId}_dyn_{i + 1}",
            Cx = p.CenterX, Cy = p.CenterY, Width = p.Width, Height = p.Height, AngleDeg = p.AngleDeg,
            Source = ViewSourceKind.DynamicCrop
        }).ToList();
        return new DynamicCropResolution
        {
            HasUpstreamResult = true, Views = views,
            Instances = plans.Select((p, i) =>
            {
                var c = comps[p.ComponentIndex];
                var r = p.Transform.MapRect(0, 0, p.Width, p.Height, width, height);
                return new DynamicCropInstance
                {
                    ViewId = views[i].ViewId, SourceNodeId = src.Id, ClassId = c.ClassId,
                    X = c.MinX, Y = c.MinY, Width = c.MaxX - c.MinX + 1, Height = c.MaxY - c.MinY + 1, Area = c.Area, Score = scores[p.ComponentIndex],
                    CropX = r.X, CropY = r.Y, CropWidth = r.Width, CropHeight = r.Height, View = views[i]
                };
            }).ToList(),
            StatusNote = views.Count == 0 ? $"上游「{src.DisplayName}」在此影像沒有可裁切的區塊。" : $"依上游「{src.DisplayName}」裁出 {views.Count} 個視圖。"
        };
    }

    private static VzComponent Box(int id, double x, double y, double w, double h)
    {
        int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
        return new VzComponent { ClassId = id, MinX = x0, MinY = y0, MaxX = Math.Max(x0, (int)Math.Ceiling(x + w) - 1), MaxY = Math.Max(y0, (int)Math.Ceiling(y + h) - 1), Area = Math.Max(1, (int)Math.Round(w * h)) };
    }

    /// <summary>把整張圖的訓練樣本（標注在原圖座標）切成各個動態裁切樣本。</summary>
    public static List<SegmentationTrainSample> CropSamples(SegmentationTrainSample full, IReadOnlyList<ViewItem> views)
    {
        var list = new List<SegmentationTrainSample>(views.Count);
        foreach (var v in views)
        {
            var t = ToTransform(full.Width, full.Height, v);
            list.Add(new SegmentationTrainSample
            {
                ImageId = UpstreamViewResolver.MakeSampleId(full.ImageId, v.ViewId),
                Width = t.Width, Height = t.Height, Channels = full.Channels,
                Image = VzCropPlanner.Extract(full.Image, full.Width, full.Height, full.Channels, t),
                Label = CropLabels(full.Label, full.Width, full.Height, t),
                Focus = CropLabels(full.Focus, full.Width, full.Height, t),
                Ignore = CropLabels(full.Ignore, full.Width, full.Height, t),
                ReferenceImage = full.ReferenceImage is { Length: > 0 } r ? VzCropPlanner.Extract(r, full.Width, full.Height, full.Channels, t) : full.ReferenceImage
            });
        }
        return list;
    }

    // 標注用最近鄰取樣，不會混出不存在的類別。
    internal static T[] CropLabels<T>(T[]? src, int width, int height, VzViewTransform t)
    {
        if (src is null || src.Length != width * height) return [];
        var dst = new T[t.Width * t.Height];
        for (int y = 0; y < t.Height; y++)
            for (int x = 0; x < t.Width; x++)
            {
                t.ToOriginal(x + 0.5, y + 0.5, out double ox, out double oy);
                int ix = (int)Math.Floor(ox), iy = (int)Math.Floor(oy);
                if (ix >= 0 && iy >= 0 && ix < width && iy < height) dst[y * t.Width + x] = src[iy * width + ix];
            }
        return dst;
    }
}
