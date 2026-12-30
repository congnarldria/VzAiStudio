using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Runtime.Pipeline;

namespace VzAiStudio.Core.Viewing;

/// <summary>一張原圖在下游分割推理時實際使用的個體視圖。</summary>
public sealed class InstancePredictionRecord
{
    public string ImageId { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public List<DynamicCropInstance> Instances { get; set; } = [];
}

/// <summary>單一個體的分割結果。Regions 已換算回原圖座標。</summary>
public sealed class InstanceSegmentationResult
{
    public DynamicCropInstance Instance { get; init; } = new();
    public List<PredictedRegion> Regions { get; init; } = [];
    public bool IsNg => Regions.Count > 0;
}

/// <summary>
/// 保存並讀取下游分割「原圖＋視圖 id」的獨立推理結果。
/// 後處理在各個體的裁切圖內進行，再映回原圖，與產線 SDK 的做法相同。
/// </summary>
public static class InstancePredictionStore
{
    private const string Suffix = ".instances.json";
    private sealed record Memory(InstancePredictionRecord Record, List<ProbabilityMap> Maps);
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Memory> MemoryCache = new(StringComparer.OrdinalIgnoreCase);

    private static string RecordPath(string root, string nodeId, string imageId) =>
        Path.Combine(Path.GetDirectoryName(SegmentationTrainingService.PredictionPath(root, nodeId, imageId))!, imageId + Suffix);

    /// <summary>個體樣本識別碼。</summary>
    public static string SampleId(string imageId, string viewId) => UpstreamViewResolver.MakeSampleId(imageId, viewId);

    /// <summary>由個體樣本識別碼取回原圖識別碼。</summary>
    public static string OriginId(string sampleId)
    {
        int i = sampleId.LastIndexOf("__dyn_", StringComparison.Ordinal);
        return i > 0 ? sampleId[..i] : sampleId;
    }

    public static void Save(SegmentationTrainingService svc, string root, string nodeId, InstancePredictionRecord record, IReadOnlyList<ProbabilityMap> maps, bool toDisk)
    {
        if (record.Instances.Count != maps.Count) throw new ArgumentException("個體數量與推理結果數量不符。");
        string path = RecordPath(root, nodeId, record.ImageId);
        if (!toDisk)
        {
            lock (Gate)
            {
                if (MemoryCache.Count > 64) MemoryCache.Clear();
                MemoryCache[path] = new Memory(record, maps.ToList());
            }
            return;
        }
        Clear(root, nodeId, record.ImageId);
        for (int i = 0; i < maps.Count; i++)
            svc.SavePrediction(root, nodeId, SampleId(record.ImageId, record.Instances[i].ViewId), maps[i]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        JsonFileStore.Write(path, record);
    }

    public static void Clear(string root, string nodeId, string imageId)
    {
        if (imageId.Contains("__")) return;
        string path = RecordPath(root, nodeId, imageId);
        lock (Gate) MemoryCache.Remove(path);
        if (!File.Exists(path)) return;
        var old = JsonFileStore.TryRead<InstancePredictionRecord>(path, "個體推理紀錄", out _);
        foreach (var inst in old?.Instances ?? [])
        {
            var f = SegmentationTrainingService.PredictionPath(root, nodeId, SampleId(imageId, inst.ViewId));
            if (File.Exists(f)) File.Delete(f);
        }
        File.Delete(path);
    }

    internal static void ClearNode(string root, string nodeId)
    {
        var dir = Path.GetDirectoryName(RecordPath(root, nodeId, "x"))!;
        lock (Gate)
            foreach (var k in MemoryCache.Keys.Where(k => k.StartsWith(dir, StringComparison.OrdinalIgnoreCase)).ToList()) MemoryCache.Remove(k);
        if (Directory.Exists(dir))
            foreach (var f in Directory.EnumerateFiles(dir, "*" + Suffix)) File.Delete(f);
    }

    /// <summary>讀取該影像的個體推理紀錄與各裁切機率圖；沒有或不完整時回傳 null。</summary>
    public static (InstancePredictionRecord Record, IReadOnlyList<ProbabilityMap> Maps)? TryLoad(SegmentationTrainingService svc, string root, string nodeId, string imageId)
    {
        if (imageId.Contains("__")) return null;
        string path = RecordPath(root, nodeId, imageId);
        lock (Gate)
            if (MemoryCache.TryGetValue(path, out var m)) return (m.Record, m.Maps);
        if (!File.Exists(path) || !File.Exists(SegmentationTrainingService.PredictionPath(root, nodeId, imageId))) return null;
        var rec = JsonFileStore.TryRead<InstancePredictionRecord>(path, "個體推理紀錄", out _);
        if (rec?.Instances is null) return null;
        var maps = new List<ProbabilityMap>(rec.Instances.Count);
        foreach (var inst in rec.Instances)
        {
            var map = svc.TryLoadPrediction(root, nodeId, SampleId(imageId, inst.ViewId));
            if (map is null) return null;
            maps.Add(map);
        }
        return (rec, maps);
    }

    /// <summary>個體各自套用後處理，回傳原圖尺寸的彙總結果；沒有個體紀錄時回傳 null。</summary>
    public static ThresholdApplyResult? TryApply(SegmentationTrainingService svc, string root, string nodeId, string imageId, SegmentationInferConfig infer, byte[]? gray = null)
    {
        if (TryLoad(svc, root, nodeId, imageId) is not { } loaded) return null;
        return Apply(root, loaded.Record, loaded.Maps, infer, gray, null);
    }

    public static List<InstanceSegmentationResult>? TryApplyEach(SegmentationTrainingService svc, string root, string nodeId, string imageId, SegmentationInferConfig infer, byte[]? gray = null)
    {
        if (TryLoad(svc, root, nodeId, imageId) is not { } loaded) return null;
        var each = new List<InstanceSegmentationResult>();
        Apply(root, loaded.Record, loaded.Maps, infer, gray, each);
        return each;
    }

    public static ThresholdApplyResult Apply(string root, InstancePredictionRecord rec, IReadOnlyList<ProbabilityMap> maps, SegmentationInferConfig infer, byte[]? gray, List<InstanceSegmentationResult>? each)
    {
        int W = rec.Width, H = rec.Height;
        if (infer.MinBackgroundGrayDiff > 0 && (gray is null || gray.Length != W * H))
            gray = SegmentationPostProcessor.TryLoadGray(root, rec.ImageId, W, H);
        var total = new ThresholdApplyResult { Mask = new ushort[W * H] };
        for (int i = 0; i < rec.Instances.Count; i++)
        {
            var inst = rec.Instances[i];
            var t = DynamicCropResolver.ToTransform(W, H, inst.View);
            var one = SegmentationThresholdEngine.Apply(maps[i], infer, CropGray(gray, W, H, t));
            total.BackgroundGrayDiffSkipped |= one.BackgroundGrayDiffSkipped;
            var toOrigin = BuildLookup(t, W, H);
            for (int o = 0; o < toOrigin.Length; o++)
            {
                int v = toOrigin[o].View;
                if (v < one.Mask.Length && one.Mask[v] != 0) total.Mask[toOrigin[o].Origin] = one.Mask[v];
            }
            var regions = one.Regions.Select(r => MapRegion(r, t, W, H, toOrigin)).ToList();
            total.Regions.AddRange(regions);
            total.FilteredRegions.AddRange(one.FilteredRegions.Select(r => MapRegion(r, t, W, H, toOrigin)));
            each?.Add(new InstanceSegmentationResult { Instance = inst, Regions = regions });
        }
        return total;
    }

    internal static byte[]? CropGray(byte[]? gray, int W, int H, VzViewTransform t) =>
        gray is not null && gray.Length == W * H ? VzCropPlanner.Extract(gray, W, H, 1, t) : null;

    private static (int Origin, int View)[] BuildLookup(VzViewTransform t, int W, int H)
    {
        var r = t.MapRect(0, 0, t.Width, t.Height, W, H);
        var list = new List<(int, int)>(Math.Max(0, r.Width * r.Height));
        for (int y = r.Y; y < r.Bottom; y++)
            for (int x = r.X; x < r.Right; x++)
            {
                t.ToView(x + 0.5, y + 0.5, out double vx, out double vy);
                int ix = (int)Math.Floor(vx), iy = (int)Math.Floor(vy);
                if (ix >= 0 && iy >= 0 && ix < t.Width && iy < t.Height) list.Add((y * W + x, iy * t.Width + ix));
            }
        return list.ToArray();
    }

    private static PredictedRegion MapRegion(PredictedRegion r, VzViewTransform t, int W, int H, (int Origin, int View)[] lookup)
    {
        var set = r.PixelIndices.ToHashSet();
        var pixels = new List<int>(set.Count);
        foreach (var (o, v) in lookup) if (set.Contains(v)) pixels.Add(o);
        var rect = t.MapRect(r.MinX, r.MinY, r.MaxX - r.MinX + 1, r.MaxY - r.MinY + 1, W, H);
        int x0 = rect.X, y0 = rect.Y, x1 = rect.Right - 1, y1 = rect.Bottom - 1;
        if (!t.IsAxisAligned && pixels.Count > 0)
        {
            x0 = W; y0 = H; x1 = -1; y1 = -1;
            foreach (int p in pixels) { int x = p % W, y = p / W; x0 = Math.Min(x0, x); y0 = Math.Min(y0, y); x1 = Math.Max(x1, x); y1 = Math.Max(y1, y); }
        }
        return new PredictedRegion
        {
            ClassId = r.ClassId, Area = r.Area, LongSide = r.LongSide, ShortSide = r.ShortSide, Score = r.Score,
            MinX = x0, MinY = y0, MaxX = x1, MaxY = y1, PixelIndices = pixels, AspectRatio = r.AspectRatio,
            MeanGray = r.MeanGray, BackgroundGrayDiff = r.BackgroundGrayDiff, FilterReason = r.FilterReason
        };
    }
}

/// <summary>下游分割以「原圖＋視圖 id」為單位建立訓練與評估樣本。</summary>
public static class InstanceSampleBuilder
{
    /// <summary>訓練樣本。labels 為原圖座標的標注。</summary>
    public static List<SegmentationTrainSample> BuildTrain(string imageId, RgbImageBuffer image, MaskCanvas labels, IReadOnlyList<ViewItem> views) =>
        DynamicCropResolver.CropSamples(new SegmentationTrainSample
        {
            ImageId = imageId, Width = image.Width, Height = image.Height, Channels = image.ModelChannels, Image = image.ModelBytes,
            Label = labels.Defect, Focus = labels.Focus, Ignore = labels.Ignore
        }, views);

    /// <summary>
    /// 評估樣本，每個個體一筆。有個體推理紀錄時使用推理當下的視圖；否則列出目前裁得出的視圖，預測視為空白。
    /// 資料劃分以原圖為單位，同一張原圖的個體不會同時落在訓練與測試集。
    /// </summary>
    public static List<EvaluationImageSample> BuildEval(OpenProjectState project, SegmentationTrainingService svc, string nodeId,
        (string Id, ViewConverterDocument Doc) crop, ProjectImageRecord image, Func<int, int, MaskCanvas> loadLabels,
        DatasetSplitDocument split, SegmentationInferConfig infer, bool detailed)
    {
        string root = project.RootPath;
        var list = new List<EvaluationImageSample>();
        var loaded = InstancePredictionStore.TryLoad(svc, root, nodeId, image.Id);
        List<ViewItem> views;
        int W, H;
        if (loaded is { } l) { views = l.Record.Instances.Select(i => i.View).ToList(); W = l.Record.Width; H = l.Record.Height; }
        else
        {
            views = DynamicCropResolver.ResolveCached(project, crop.Id, crop.Doc, image.Id, image.Width, image.Height).Views;
            W = image.Width; H = image.Height;
        }
        if (views.Count == 0 || W <= 0 || H <= 0) return list;
        var labels = loadLabels(W, H);
        byte[]? gray = infer.MinBackgroundGrayDiff > 0 ? SegmentationPostProcessor.TryLoadGray(root, image.Id, W, H) : null;
        for (int i = 0; i < views.Count; i++)
        {
            var t = DynamicCropResolver.ToTransform(W, H, views[i]);
            var map = loaded?.Maps[i];
            var g = InstancePredictionStore.CropGray(gray, W, H, t);
            var sample = new EvaluationImageSample
            {
                ImageId = InstancePredictionStore.SampleId(image.Id, views[i].ViewId),
                FileName = $"{image.FileName}｜個體 {i + 1}",
                ImageTagIds = image.TagIds?.ToList() ?? [],
                InTrainSet = split.TrainImageIds.Contains(image.Id),
                InTestSet = split.TestImageIds.Contains(image.Id),
                Width = t.Width, Height = t.Height,
                GroundTruth = DynamicCropResolver.CropLabels(labels.Defect, W, H, t),
                Ignore = DynamicCropResolver.CropLabels(labels.Ignore, W, H, t)
            };
            if (detailed) { sample.Probability = map; sample.Gray = g; }
            else sample.Prediction = map is null ? new ushort[t.Width * t.Height] : SegmentationThresholdEngine.Apply(map, infer, g).Mask;
            list.Add(sample);
        }
        return list;
    }
}
