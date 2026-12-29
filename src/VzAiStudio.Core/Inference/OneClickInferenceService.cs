
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.AssemblyCheck;
using VzAiStudio.Core.Classification;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.GeometricMatching;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Tooling;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Core.VlmDetection;

namespace VzAiStudio.Core.Inference;

/// <summary>主畫面一鍵推理時，單一已裁切視圖要送進模組的輸入。</summary>
public sealed class OneClickViewInput
{
    public string ViewId { get; init; } = ViewClipBuilder.FullViewId;
    /// <summary>推理快取識別碼：只有一個執行目標時維持 imageId，多視圖時為 imageId__viewId（與各模組訓練／測試視窗一致）。</summary>
    public string CacheId { get; init; } = "";
    public ViewItem? View { get; init; }
    public RgbImageBuffer Image { get; init; } = null!;
}

/// <summary>主畫面一鍵推理前的影像準備結果：已解碼的原圖與各執行視圖。</summary>
public sealed class OneClickPreparedImage
{
    public RgbImageBuffer Original { get; init; } = null!;
    public List<OneClickViewInput> Views { get; init; } = [];
    public bool UsedUpstreamViews { get; init; }
    /// <summary>是否透過上游定位／幾何匹配自動轉正對齊產生視圖。</summary>
    public bool AlignmentActive { get; init; }
    /// <summary>上游定位／幾何匹配命中的目標數量。</summary>
    public int MatchedTargetCount { get; init; }
    /// <summary>動態裁切的個體；非動態裁切時為 null。</summary>
    public List<DynamicCropInstance>? Instances { get; init; }
    /// <summary>定位對齊狀態說明（供日誌與無目標回報使用）。</summary>
    public string AlignmentNote { get; init; } = "";
}

/// <summary>
/// 主畫面「一鍵推理」的核心流程（無 WPF 依賴，可在 CPU-only 環境測試）：
/// 1. 以 Core 解碼器把 PNG／BMP／JPEG 檔解碼成 RGB 緩衝區，絕不再把壓縮檔位元組直接交給原生引擎。
/// 2. 若模組接在已套用的上游「視圖轉換」之後，逐一依已套用視圖裁切／旋轉輸入影像。
/// 3. 呼叫各模組既有推理服務；成功時由服務寫入推理快取，供標注視窗「保存測試結果為標注」讀回。
///    分割類（分割、非監督分割）的視圖結果會映回原圖座標後再寫入快取，維持原圖尺寸。
/// 失敗（無模型、解碼失敗、原生引擎未就緒）時誠實回報，不寫入假結果。
/// </summary>
public sealed class OneClickInferenceService
{
    private readonly StudioSession _session;
    private readonly NativeSegmentationBridge _native = new();

    public OneClickInferenceService(StudioSession session) => _session = session ?? throw new ArgumentNullException(nameof(session));

    /// <summary>讀檔並解碼成 RGB 緩衝區。</summary>
    public static RgbImageBuffer DecodeImageFile(string path) => StudioImageCodec.DecodeFile(path).Buffer;

    /// <summary>解析模組對此影像的執行視圖，並依視圖裁切已解碼的原圖。</summary>
    public OneClickPreparedImage Prepare(OpenProjectState project, string nodeId, string imageId, RgbImageBuffer decoded) =>
        Prepare(project, nodeId, imageId, imageId, decoded);

    /// <summary>
    /// 解析執行視圖並裁切。cacheImageId 用於推理快取識別碼；viewLookupImageId 用於查詢上游視圖轉換的已套用快照
    /// （工廠模式影像若由常規 Input 匯入，須以其來源專案影像識別碼查詢視圖）。
    /// </summary>
    public OneClickPreparedImage Prepare(OpenProjectState project, string nodeId, string cacheImageId, string viewLookupImageId, RgbImageBuffer decoded)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(decoded);
        string imageId = cacheImageId;
        string lookupId = string.IsNullOrWhiteSpace(viewLookupImageId) ? cacheImageId : viewLookupImageId;
        var upstreamVcId = UpstreamViewResolver.FindUpstreamViewConverter(project.Flow, nodeId);
        if (upstreamVcId is not null)
        {
            var vcDoc = _session.ViewConverters.PeekOrDefault(project.RootPath, upstreamVcId);
            if (DynamicCropResolver.IsActive(project.RootPath, project.Flow, upstreamVcId, vcDoc))
            {
                // 依上游結果即時裁切；與產線 SDK 共用同一個裁切規劃器。
                var dyn = DynamicCropResolver.Resolve(project, upstreamVcId, vcDoc, imageId, decoded,
                    src => InferDecoded(project, src, imageId, lookupId, lookupId, decoded, writeProbCache: true));
                return new OneClickPreparedImage
                {
                    Original = decoded,
                    Views = dyn.Views.Select(v => new OneClickViewInput
                    {
                        ViewId = v.ViewId,
                        View = v,
                        CacheId = dyn.Views.Count == 1 ? imageId : UpstreamViewResolver.MakeSampleId(imageId, v.ViewId),
                        Image = ViewImageCropper.Crop(decoded, v)
                    }).ToList(),
                    UsedUpstreamViews = dyn.Views.Count > 0,
                    Instances = dyn.Instances,
                    AlignmentActive = true,
                    MatchedTargetCount = dyn.Views.Count,
                    AlignmentNote = dyn.StatusNote
                };
            }

            if (vcDoc.LocationAlign is { Enabled: true })
            {
                var aligned = LocationAlignmentResolver.Resolve(
                    project, upstreamVcId, vcDoc, imageId, lookupId, decoded,
                    _session.GeometricMatches, _session.LocationTraining, _native,
                    allowRealtimeUpstreamMatch: true);
                if (aligned.Active)
                {
                    var alignedViews = new List<OneClickViewInput>(aligned.Views.Count);
                    foreach (var v in aligned.Views)
                    {
                        alignedViews.Add(new OneClickViewInput
                        {
                            ViewId = v.ViewId,
                            View = v,
                            CacheId = aligned.Views.Count == 1 ? imageId : UpstreamViewResolver.MakeSampleId(imageId, v.ViewId),
                            Image = ViewImageCropper.Crop(decoded, v)
                        });
                    }

                    return new OneClickPreparedImage
                    {
                        Original = decoded,
                        Views = alignedViews,
                        UsedUpstreamViews = alignedViews.Count > 0,
                        AlignmentActive = true,
                        MatchedTargetCount = alignedViews.Count,
                        AlignmentNote = aligned.StatusNote
                    };
                }
            }
        }

        var targets = UpstreamViewResolver.ResolveExecutionTargets(
            project.Flow, nodeId, lookupId,
            vcId => _session.ViewConverters.PeekOrDefault(project.RootPath, vcId));
        var views = new List<OneClickViewInput>(targets.Count);
        foreach (var target in targets)
        {
            views.Add(new OneClickViewInput
            {
                ViewId = target.ViewId,
                View = target.View,
                CacheId = targets.Count == 1 ? imageId : UpstreamViewResolver.MakeSampleId(imageId, target.ViewId),
                Image = ViewImageCropper.Crop(decoded, target.View)
            });
        }

        return new OneClickPreparedImage
        {
            Original = decoded,
            Views = views,
            UsedUpstreamViews = targets.Any(t => t.View is not null)
        };
    }

    /// <summary>從專案影像檔準備一鍵推理輸入。</summary>
    public OneClickPreparedImage PrepareFromFile(OpenProjectState project, string nodeId, ProjectImageRecord image)
    {
        var path = ProjectService.ResolveImagePath(project.RootPath, image);
        if (!File.Exists(path))
            throw new FileNotFoundException("影像檔不存在：" + image.FileName, path);
        return Prepare(project, nodeId, image.Id, DecodeImageFile(path));
    }

    /// <summary>
    /// 標注視窗「保存測試結果為標注」讀取推理快取時應使用的快取識別碼。
    /// 多個已套用視圖時，各視圖快取存於 imageId__viewId；其餘情況為 imageId。
    /// </summary>
    public static string ResolveCacheId(string imageId, string currentViewId, int appliedViewCount)
    {
        if (appliedViewCount > 1 &&
            !string.IsNullOrWhiteSpace(currentViewId) &&
            !string.Equals(currentViewId, ViewClipBuilder.FullViewId, StringComparison.OrdinalIgnoreCase))
            return UpstreamViewResolver.MakeSampleId(imageId, currentViewId);
        return imageId;
    }

    /// <summary>對單張影像執行主畫面一鍵推理。</summary>
    /// <summary>對單張影像執行主畫面一鍵推理。writeProbCache 預設 true（寫入 predictions 磁碟快取）；產線可傳 false 免寫磁碟。</summary>
    public NativeCallResult InferImage(OpenProjectState project, FlowNodeRecord node, ProjectImageRecord image, bool writeProbCache = true)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(image);

        OneClickPreparedImage prepared;
        try
        {
            prepared = PrepareFromFile(project, node.Id, image);
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "影像解碼失敗，未送入推理引擎：" + ex.Message };
        }

        return InferPrepared(project, node, image.Id, image.Id, prepared, writeProbCache);
    }

    /// <summary>
    /// 對已解碼的影像執行與主畫面一鍵推理相同的核心流程（工廠模式等入口共用）。
    /// cacheImageId：推理快取識別碼；viewLookupImageId：查詢上游已套用視圖用的影像識別碼；
    /// annotationImageId：讀取分類不學習區用的影像識別碼。
    /// </summary>
    public NativeCallResult InferDecoded(
        OpenProjectState project,
        FlowNodeRecord node,
        string cacheImageId,
        string viewLookupImageId,
        string annotationImageId,
        RgbImageBuffer decoded,
        bool writeProbCache = true)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(decoded);
        OneClickPreparedImage prepared;
        try
        {
            prepared = Prepare(project, node.Id, cacheImageId, viewLookupImageId, decoded);
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "視圖裁切失敗，未送入推理引擎：" + ex.Message };
        }

        return InferPrepared(project, node, cacheImageId, annotationImageId, prepared, writeProbCache);
    }

    /// <summary>分割訓練畫面用：依動態裁切視圖逐一推理並映回原圖，沿用畫面上的推理參數。</summary>
    public NativeCallResult InferSegmentationInDynamicViews(OpenProjectState project, string nodeId, string imageId, RgbImageBuffer decoded, SegmentationInferConfig infer)
    {
        var node = FlowGraph.FindNode(project.Flow, nodeId) ?? throw new InvalidOperationException("找不到指定的分割節點。");
        try
        {
            var prepared = Prepare(project, nodeId, imageId, decoded);
            return InferSegmentation(project, node, imageId, prepared, writeProbCache: true, inferOverride: infer);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new NativeCallResult { Success = false, Message = "動態裁切推理失敗：" + ex.Message };
        }
    }

    internal NativeCallResult InferPrepared(OpenProjectState project, FlowNodeRecord node, string cacheImageId, string annotationImageId, OneClickPreparedImage prepared, bool writeProbCache = true)
    {
        try
        {
            return node.TypeId switch
            {
                // 分割與非監督分割寫入的最終快取識別碼須為 cacheImageId（工廠模式下才不會覆寫常規原圖快取並讓 FactoryResultMapper 找不到快取）。
                "segment" => InferSegmentation(project, node, cacheImageId, prepared, writeProbCache),
                "unsuper-segment" => InferUnsuperSeg(project, node, cacheImageId, prepared),
                "detection" => RunEachView(prepared, v =>
                {
                    var (bytes, ch) = v.Image.GetModelInput();
                    return _session.DetectionTraining.InferImage(
                        project, node.Id, v.CacheId, bytes, v.Image.Width, v.Image.Height, ch,
                        _session.DetectionTraining.LoadThresholdsOrDefault(project.RootPath, node.Id));
                }),
                "classify" => RunEachView(prepared, v =>
                {
                    var (bytes, ch) = v.Image.GetModelInput();
                    var pixels = (byte[])bytes.Clone();
                    var ignore = _session.Classifications.LoadIgnore(project.RootPath, node.Id, annotationImageId, v.ViewId, v.Image.Width, v.Image.Height);
                    ClassificationService.WeakenIgnore(pixels, v.Image.Width, v.Image.Height, ch, ignore);
                    return _session.ClassificationTraining.InferImage(
                        project, node.Id, v.CacheId, pixels, v.Image.Width, v.Image.Height, ch,
                        _session.ClassificationTraining.LoadInferOrDefault(project.RootPath, node.Id));
                }),
                "location" => RunEachView(prepared, v =>
                {
                    var (bytes, ch) = v.Image.GetModelInput();
                    return _session.LocationTraining.InferImage(
                        project.RootPath, node.Id, v.CacheId, new LocationTrainConfig(), new LocationInferConfig(),
                        bytes, v.Image.Width, v.Image.Height, ch);
                }),
                "assembly-check" => InferAssembly(project, node, prepared),
                "ocr" => InferOcr(project, node, prepared),
                "unsuper-classify" => RunEachView(prepared, v =>
                {
                    var (bytes, ch) = v.Image.GetModelInput();
                    return _session.UnsuperClsTraining.InferImage(
                        project, node.Id, v.CacheId, bytes, v.Image.Width, v.Image.Height, ch,
                        _session.UnsuperClsTraining.LoadInferOrDefault(project.RootPath, node.Id));
                }),
                "vlm-detection" => InferVlm(project, node, prepared),
                "geometry-match" => InferGeometricMatch(project, node, cacheImageId, prepared),
                "el-unsuper-segment" => InferElUnsuperSeg(project, node, cacheImageId, prepared),
                "el-classify" => InferElClassify(project, node, cacheImageId, prepared),
                "el-unsuper-classify" => InferElUnsuperCls(project, node, cacheImageId, prepared),
                "el-anomaly-classify" => InferElAnomalyCls(project, node, cacheImageId, prepared),
                "el-ocr" => InferElOcr(project, node, cacheImageId, prepared),
                "el-assembly-check" => InferElAssembly(project, node, cacheImageId, prepared),
                ToolRegistry.RegionCalcTypeId or
                ToolRegistry.ImagePreprocessTypeId or
                ToolRegistry.BlobAnalysisTypeId or
                ToolRegistry.MeasurementTypeId or
                ToolRegistry.BarcodeTypeId or
                ToolRegistry.CameraCalibrationTypeId or
                ToolRegistry.CustomRegionTypeId
                    => InferVisionTool(project, node, cacheImageId, prepared),
                _ => new NativeCallResult { Success = false, Message = $"尚未支援的模組類型「{node.TypeId}」（{node.DisplayName}），一鍵推理已誠實略過且不產生假結果。" }
            };
        }
        catch (Exception ex)
        {
            return new NativeCallResult { Success = false, Message = "一鍵推理失敗：" + ex.Message };
        }
    }

    private static NativeCallResult RunEachView(OneClickPreparedImage prepared, Func<OneClickViewInput, NativeCallResult> infer)
    {
        NativeCallResult last = new() { Success = false, Message = "沒有可推理的視圖。" };
        foreach (var view in prepared.Views)
        {
            last = infer(view);
            if (!last.Success)
                return last;
        }

        return last;
    }

    /// <summary>裝配檢查：真實定位推論後以布局模板判定 OK／NG，不偽造點位。</summary>
    private NativeCallResult InferAssembly(OpenProjectState project, FlowNodeRecord node, OneClickPreparedImage prepared)
    {
        NativeCallResult last = new() { Success = false, Message = "沒有可推理的視圖。" };
        var allPoints = new List<LocationPoint>();
        double elapsed = 0;
        foreach (var view in prepared.Views)
        {
            var (bytes, ch) = view.Image.GetModelInput();
            last = _session.LocationTraining.InferImage(
                project.RootPath, node.Id, view.CacheId, new LocationTrainConfig(), new LocationInferConfig(),
                bytes, view.Image.Width, view.Image.Height, ch);
            if (!last.Success)
                return last;
            var cache = LocationTrainingService.ParseLocationCache(view.CacheId, last.Json);
            elapsed += cache.ElapsedMs;
            foreach (var p in cache.RawPoints)
            {
                if (prepared.UsedUpstreamViews && view.View is not null)
                {
                    var mapped = ViewImageCropper.MapBoxToOriginal(view.View, p.X, p.Y, p.Width, p.Height);
                    p.X = mapped.X;
                    p.Y = mapped.Y;
                    p.Width = mapped.Width;
                    p.Height = mapped.Height;
                }
                allPoints.Add(p);
            }
        }

        var judge = AssemblyInferenceJudge.Judge(_session, project, node.Id, allPoints);
        var pointsJson = new JsonArray();
        foreach (var p in allPoints)
        {
            pointsJson.Add(new JsonObject
            {
                ["classId"] = p.ClassId,
                ["x"] = p.X,
                ["y"] = p.Y,
                ["w"] = p.Width,
                ["h"] = p.Height,
                ["angleDeg"] = p.AngleDeg,
                ["score"] = p.Score
            });
        }

        var payload = new JsonObject
        {
            ["ok"] = judge.Ok,
            ["elapsedMs"] = elapsed,
            ["details"] = judge.Summary,
            ["points"] = pointsJson
        };
        return new NativeCallResult
        {
            Success = true,
            Message = judge.Summary,
            Json = payload.ToFiniteJsonString()
        };
    }

    private NativeCallResult InferOcr(OpenProjectState project, FlowNodeRecord node, OneClickPreparedImage prepared)
    {
        NativeCallResult last = new() { Success = false, Message = "沒有可推理的視圖。" };
        var merged = new List<System.Text.Json.Nodes.JsonObject>();
        double elapsed = 0;
        foreach (var view in prepared.Views)
        {
            var (ocrBytes, ocrCh) = view.Image.GetModelInput();
            last = _session.OcrTraining.Infer(
                project.RootPath, node.Id, new OcrTrainConfig(), new OcrInferConfig(),
                ocrBytes, view.Image.Width, view.Image.Height, ocrCh);
            if (!last.Success)
                return last;
            if (!prepared.UsedUpstreamViews)
                continue;
            try
            {
                var root = System.Text.Json.Nodes.JsonNode.Parse(string.IsNullOrWhiteSpace(last.Json) ? "{}" : last.Json) as System.Text.Json.Nodes.JsonObject;
                if (root is null)
                    continue;
                if (root["elapsedMs"] is System.Text.Json.Nodes.JsonValue ev && ev.TryGetValue<double>(out var ms))
                    elapsed += ms;
                var arr = (root["chars"] ?? root["boxes"]) as System.Text.Json.Nodes.JsonArray;
                if (arr is null)
                    continue;
                foreach (var item in arr)
                {
                    if (item is not System.Text.Json.Nodes.JsonObject obj)
                        continue;
                    double Num(string a, string b)
                    {
                        foreach (var n in new[] { a, b })
                        {
                            if (obj[n] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<double>(out var d))
                                return d;
                        }
                        return 0;
                    }
                    double x = Num("x", "x"), y = Num("y", "y");
                    double w = Num("w", "width"), h = Num("h", "height");
                    var mapped = ViewImageCropper.MapBoxToOriginal(view.View, x, y, w, h);
                    var clone = (System.Text.Json.Nodes.JsonObject)obj.DeepClone();
                    clone["x"] = mapped.X;
                    clone["y"] = mapped.Y;
                    clone["w"] = mapped.Width;
                    clone["h"] = mapped.Height;
                    merged.Add(clone);
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // JSON 無法解析時不偽造字元，保留原生回傳內容。
                return last;
            }
        }

        if (!prepared.UsedUpstreamViews)
            return last;

        var chars = new System.Text.Json.Nodes.JsonArray();
        foreach (var m in merged)
            chars.Add(m);
        var combined = new System.Text.Json.Nodes.JsonObject
        {
            ["ok"] = true,
            ["elapsedMs"] = elapsed,
            ["chars"] = chars
        };
        return new NativeCallResult
        {
            Success = true,
            Message = $"{last.Message}（已套用 {prepared.Views.Count} 個視圖並映回原圖）",
            Json = combined.ToFiniteJsonString()
        };
    }

    private NativeCallResult InferVlm(OpenProjectState project, FlowNodeRecord node, OneClickPreparedImage prepared)
    {
        var palette = _session.VlmDetections.LoadOrCreate(project, node.Id).Palette;
        var infer = _session.VlmTraining.LoadThresholdsOrDefault(project.RootPath, node.Id);
        VlmInferResult? last = null;
        foreach (var view in prepared.Views)
        {
            // 放到背景執行緒等待，避免在 UI 執行緒同步等待非同步推理時卡住。
            var current = view;
            last = Task.Run(() => _session.VlmTraining.InferImageAsync(project, node.Id, current.CacheId, current.Image, palette, infer))
                .GetAwaiter().GetResult();
            if (!last.Success)
                return new NativeCallResult { Success = false, Message = last.Message };
        }

        return new NativeCallResult { Success = last?.Success ?? false, Message = last?.Message ?? "沒有可推理的視圖。" };
    }

    private NativeCallResult InferSegmentation(OpenProjectState project, FlowNodeRecord node, string imageId, OneClickPreparedImage prepared, bool writeProbCache, SegmentationInferConfig? inferOverride = null)
    {
        var infer = inferOverride ?? _session.Training.LoadThresholdsOrDefault(project.RootPath, node.Id);
        void KeepInstances(List<ProbabilityMap> each)
        {
            if (prepared.Instances is null) { InstancePredictionStore.Clear(project.RootPath, node.Id, imageId); return; }
            InstancePredictionStore.Save(_session.Training, project.RootPath, node.Id,
                new InstancePredictionRecord { ImageId = imageId, Width = prepared.Original.Width, Height = prepared.Original.Height, Instances = prepared.Instances },
                each, writeProbCache);
        }
        if (prepared.AlignmentActive && prepared.Views.Count == 0)
        {
            int numClasses = Math.Max(2, _session.Segmentations.LoadOrCreate(project, node.Id).Palette.Classes.Count + 1);
            int plane = prepared.Original.Width * prepared.Original.Height;
            var scores = new float[numClasses * plane];
            for (int i = 0; i < plane; i++) scores[i] = 1f;
            var empty = new ProbabilityMap { Width = prepared.Original.Width, Height = prepared.Original.Height, NumClasses = numClasses, Scores = scores };
            if (writeProbCache)
                _session.Training.SavePrediction(project.RootPath, node.Id, imageId, empty);
            else
                _session.Training.StoreMemoryPrediction(project.RootPath, node.Id, imageId, empty);
            KeepInstances([]);
            return new NativeCallResult
            {
                Success = true,
                Message = string.IsNullOrWhiteSpace(prepared.AlignmentNote) ? "上游定位未偵測到目標（0 筆），回報無缺陷。" : prepared.AlignmentNote
            };
        }

        var segMeta = _session.Training.TryLoadMeta(project.RootPath, node.Id);
        int? targetSegCh = (string.Equals(segMeta?.ChannelMode, "Gray", StringComparison.OrdinalIgnoreCase) || string.Equals(segMeta?.ChannelMode, "Grayscale", StringComparison.OrdinalIgnoreCase)) ? 1 : null;
        if (!prepared.UsedUpstreamViews)
        {
            var full = prepared.Original;
            var (segBytes, segCh) = full.GetModelInput(targetSegCh);
            var whole = _session.Training.InferImage(project, node.Id, imageId, segBytes, full.Width, full.Height, segCh, infer, writeProbCache: writeProbCache);
            if (whole.Success) KeepInstances([]);
            return whole;
        }

        var maps = new List<(ViewItem View, ProbabilityMap Map)>();
        foreach (var view in prepared.Views)
        {
            // 先以視圖識別碼暫存，避免覆蓋原圖快取；全部成功後再合併映回原圖。
            var tempId = UpstreamViewResolver.MakeSampleId(imageId, view.ViewId) + "__oneclick";
            var (segBytes, segCh) = view.Image.GetModelInput(targetSegCh);
            var call = _session.Training.InferImage(project, node.Id, tempId, segBytes, view.Image.Width, view.Image.Height, segCh, infer, writeProbCache: writeProbCache);
            if (!call.Success)
            {
                DeleteSegmentationTemp(project.RootPath, node.Id, prepared, imageId);
                return call;
            }

            var map = _session.Training.TryLoadPrediction(project.RootPath, node.Id, tempId);
            if (map is null || view.View is null)
            {
                DeleteSegmentationTemp(project.RootPath, node.Id, prepared, imageId);
                return new NativeCallResult { Success = false, Message = "分割推理成功但沒有產生視圖機率圖快取。" };
            }

            maps.Add((view.View, map));
        }

        var merged = ViewPredictionMapper.MapProbabilityMapsToOriginal(maps, prepared.Original.Width, prepared.Original.Height);
        if (writeProbCache)
            _session.Training.SavePrediction(project.RootPath, node.Id, imageId, merged);
        else
            _session.Training.StoreMemoryPrediction(project.RootPath, node.Id, imageId, merged);
        KeepInstances(maps.Select(m => m.Map).ToList());
        DeleteSegmentationTemp(project.RootPath, node.Id, prepared, imageId);
        return new NativeCallResult
        {
            Success = true,
            Message = writeProbCache
                ? $"推理完成，已套用 {maps.Count} 個視圖並映回原圖，已寫入 predictions 快取。"
                : $"推理完成，已套用 {maps.Count} 個視圖並映回原圖（產線模式，未寫入 predictions 磁碟快取）。"
        };
    }

    private void DeleteSegmentationTemp(string root, string nodeId, OneClickPreparedImage prepared, string imageId)
    {
        foreach (var view in prepared.Views)
        {
            try
            {
                var tempId = UpstreamViewResolver.MakeSampleId(imageId, view.ViewId) + "__oneclick";
                var path = SegmentationTrainingService.PredictionPath(root, nodeId, tempId);
                if (File.Exists(path))
                    File.Delete(path);
                _session.Training.RemoveMemoryPrediction(root, nodeId, tempId);
            }
            catch
            {
                // 暫存清理失敗不影響推理結果。
            }
        }
    }

    private NativeCallResult InferUnsuperSeg(OpenProjectState project, FlowNodeRecord node, string imageId, OneClickPreparedImage prepared)
    {
        var infer = _session.UnsuperSegTraining.LoadInferOrDefault(project.RootPath, node.Id);
        if (prepared.AlignmentActive && prepared.Views.Count == 0)
        {
            var empty = ViewPredictionMapper.MapScoreCachesToOriginal(
                Array.Empty<(ViewItem, UnsupervisedScoreCache)>(), imageId, prepared.Original.Width, prepared.Original.Height);
            UnsupervisedSegTrainingService.SaveScoreCache(project.RootPath, node.Id, empty);
            return new NativeCallResult
            {
                Success = true,
                Message = string.IsNullOrWhiteSpace(prepared.AlignmentNote) ? "上游定位未偵測到目標（0 筆），回報無異常。" : prepared.AlignmentNote
            };
        }

        if (!prepared.UsedUpstreamViews)
        {
            var full = prepared.Original;
            return _session.UnsuperSegTraining.InferImage(project, node.Id, imageId, full.Rgb, full.Width, full.Height, 3, infer);
        }

        var maps = new List<(ViewItem View, UnsupervisedScoreCache Cache)>();
        foreach (var view in prepared.Views)
        {
            var tempId = UpstreamViewResolver.MakeSampleId(imageId, view.ViewId) + "__oneclick";
            var call = _session.UnsuperSegTraining.InferImage(project, node.Id, tempId, view.Image.Rgb, view.Image.Width, view.Image.Height, 3, infer);
            if (!call.Success)
            {
                DeleteUnsuperTemp(project.RootPath, node.Id, prepared, imageId);
                return call;
            }

            var cache = _session.UnsuperSegTraining.TryLoadScoreCache(project.RootPath, node.Id, tempId);
            if (cache is null || view.View is null)
            {
                DeleteUnsuperTemp(project.RootPath, node.Id, prepared, imageId);
                return new NativeCallResult { Success = false, Message = "非監督分割推理成功但沒有產生視圖得分快取。" };
            }

            maps.Add((view.View, cache));
        }

        var merged = ViewPredictionMapper.MapScoreCachesToOriginal(maps, imageId, prepared.Original.Width, prepared.Original.Height);
        UnsupervisedSegTrainingService.SaveScoreCache(project.RootPath, node.Id, merged);
        DeleteUnsuperTemp(project.RootPath, node.Id, prepared, imageId);
        return new NativeCallResult { Success = true, Message = $"推理完成，已套用 {maps.Count} 個視圖並映回原圖。" };
    }

    private void DeleteUnsuperTemp(string root, string nodeId, OneClickPreparedImage prepared, string imageId)
    {
        foreach (var view in prepared.Views)
        {
            try
            {
                var tempId = UpstreamViewResolver.MakeSampleId(imageId, view.ViewId) + "__oneclick";
                var path = UnsupervisedSegTrainingService.ScoreCachePath(root, nodeId, tempId);
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // 暫存清理失敗不影響推理結果。
            }
        }
    }

    private NativeCallResult InferGeometricMatch(OpenProjectState project, FlowNodeRecord node, string imageId, OneClickPreparedImage prepared)
    {
        var doc = _session.GeometricMatches.LoadOrCreate(project, node.Id);
        if (doc.Templates.Count == 0)
            return new NativeCallResult { Success = false, Message = "幾何匹配尚未建立模板，無法執行推理。" };

        var sw = Stopwatch.StartNew();
        var mergedHits = new List<GeometricMatchHit>();
        foreach (var view in prepared.Views)
        {
            var hits = _session.GeometricMatches.Find(doc, view.Image.Rgb, view.Image.Width, view.Image.Height, 3, _native);
            foreach (var hit in hits)
            {
                if (prepared.UsedUpstreamViews && view.View is not null)
                {
                    var mapped = ViewImageCropper.MapPointToOriginal(view.View, hit.X, hit.Y);
                    mergedHits.Add(new GeometricMatchHit
                    {
                        ClassId = hit.ClassId,
                        X = mapped.X,
                        Y = mapped.Y,
                        AngleDeg = ViewGeometry.NormalizeAngleDeg(hit.AngleDeg + view.View.AngleDeg),
                        Scale = hit.Scale,
                        Score = hit.Score
                    });
                }
                else
                {
                    mergedHits.Add(hit);
                }
            }
        }
        sw.Stop();

        doc.LastResults[imageId] = mergedHits;
        _session.GeometricMatches.Save(project.RootPath, doc);

        var arr = new JsonArray();
        foreach (var hit in mergedHits)
        {
            var tpl = doc.Templates.FirstOrDefault(t => t.ClassId == hit.ClassId);
            double w = tpl is not null && tpl.Width > 0 ? tpl.Width * hit.Scale : 1;
            double h = tpl is not null && tpl.Height > 0 ? tpl.Height * hit.Scale : 1;
            string name = tpl is not null && !string.IsNullOrWhiteSpace(tpl.Name) ? tpl.Name : $"類別{hit.ClassId}";
            arr.Add(new JsonObject
            {
                ["classId"] = hit.ClassId,
                ["className"] = name,
                ["x"] = hit.X,
                ["y"] = hit.Y,
                ["width"] = w,
                ["height"] = h,
                ["angleDeg"] = hit.AngleDeg,
                ["scale"] = hit.Scale,
                ["score"] = hit.Score
            });
        }

        var payload = new JsonObject
        {
            ["ok"] = true,
            ["elapsedMs"] = sw.Elapsed.TotalMilliseconds,
            ["matches"] = arr
        };
        var msg = mergedHits.Count == 0
            ? "幾何匹配推理完成，未命中模板。"
            : $"幾何匹配推理完成，命中 {mergedHits.Count} 筆。";
        return new NativeCallResult { Success = true, Message = msg, Json = payload.ToFiniteJsonString() };
    }

    private NativeCallResult InferElUnsuperSeg(OpenProjectState project, FlowNodeRecord node, string imageId, OneClickPreparedImage prepared)
    {
        var model = _session.ElLightweight.TryLoadModel<ElUnsupervisedSegModel>(project.RootPath, node.Id, "el-unsuper-seg-model.json");
        if (model is null)
            return new NativeCallResult { Success = false, Message = "EL 非監督分割尚未建模，無法執行推理。" };

        var doc = _session.ElLightweight.LoadUnsuperSeg(project, node.Id);
        var sw = Stopwatch.StartNew();
        UnsupervisedScoreCache finalCache;
        if (!prepared.UsedUpstreamViews)
        {
            var full = prepared.Original;
            var scores = ElUnsupervisedSegEngine.InferScoreMap(
                model,
                new ElImageSample { ImageId = imageId, Image = full.ModelBytes, Width = full.Width, Height = full.Height, Channels = full.ModelChannels },
                doc.Config.RegistrationError);
            sw.Stop();
            finalCache = new UnsupervisedScoreCache
            {
                ImageId = imageId,
                Width = full.Width,
                Height = full.Height,
                Scores = scores,
                ElapsedMs = sw.Elapsed.TotalMilliseconds
            };
        }
        else
        {
            var maps = new List<(ViewItem View, UnsupervisedScoreCache Cache)>();
            foreach (var view in prepared.Views)
            {
                if (view.View is null)
                    continue;
                var scores = ElUnsupervisedSegEngine.InferScoreMap(
                    model,
                    new ElImageSample { ImageId = view.CacheId, Image = view.Image.ModelBytes, Width = view.Image.Width, Height = view.Image.Height, Channels = view.Image.ModelChannels },
                    doc.Config.RegistrationError);
                maps.Add((view.View, new UnsupervisedScoreCache
                {
                    ImageId = view.CacheId,
                    Width = view.Image.Width,
                    Height = view.Image.Height,
                    Scores = scores
                }));
            }
            sw.Stop();
            finalCache = ViewPredictionMapper.MapScoreCachesToOriginal(maps, imageId, prepared.Original.Width, prepared.Original.Height);
            finalCache.ElapsedMs = sw.Elapsed.TotalMilliseconds;
        }

        UnsupervisedSegTrainingService.SaveScoreCache(project.RootPath, node.Id, finalCache);
        var post = ElUnsupervisedSegEngine.ApplyThresholds(finalCache.Scores, finalCache.Width, finalCache.Height, doc.Config);
        var regions = new JsonArray();
        foreach (var r in post.Regions)
        {
            regions.Add(new JsonObject
            {
                ["minX"] = r.MinX,
                ["minY"] = r.MinY,
                ["maxX"] = r.MaxX,
                ["maxY"] = r.MaxY,
                ["area"] = r.Area,
                ["longSide"] = r.LongSide,
                ["shortSide"] = r.ShortSide,
                ["score"] = r.Score
            });
        }

        var payload = new JsonObject
        {
            ["ok"] = true,
            ["elapsedMs"] = finalCache.ElapsedMs,
            ["isNg"] = post.IsNg,
            ["maxScore"] = post.Regions.Count > 0 ? post.Regions.Max(r => r.Score) : (finalCache.Scores.Length > 0 ? finalCache.Scores.Max() : 0.0),
            ["regions"] = regions
        };
        return new NativeCallResult
        {
            Success = true,
            Message = post.IsNg ? $"EL 非監督分割推理完成，檢出 {post.Regions.Count} 個缺陷區域。" : "EL 非監督分割推理完成，判定 OK。",
            Json = payload.ToFiniteJsonString()
        };
    }

    private NativeCallResult InferElClassify(OpenProjectState project, FlowNodeRecord node, string imageId, OneClickPreparedImage prepared)
    {
        var model = _session.ElLightweight.TryLoadModel<ElClassificationModel>(project.RootPath, node.Id, "el-classify-model.json");
        if (model is null)
            return new NativeCallResult { Success = false, Message = "EL 分類尚未建模，無法執行推理。" };

        var doc = _session.ElLightweight.LoadClassify(project, node.Id);
        var sw = Stopwatch.StartNew();
        ElClassifyResult? chosen = null;
        foreach (var view in prepared.Views)
        {
            var r = ElClassificationEngine.Infer(
                model,
                new ElImageSample { ImageId = view.CacheId, Image = view.Image.ModelBytes, Width = view.Image.Width, Height = view.Image.Height, Channels = view.Image.ModelChannels },
                doc.ScoreThreshold);
            if (chosen is null ||
                (chosen.Accepted && !r.Accepted) ||
                (chosen.Accepted == r.Accepted && r.Score > chosen.Score))
                chosen = r;
        }
        sw.Stop();

        if (chosen is null)
            return new NativeCallResult { Success = false, Message = "EL 分類沒有可推理的視圖。" };

        var payload = new JsonObject
        {
            ["ok"] = true,
            ["elapsedMs"] = sw.Elapsed.TotalMilliseconds,
            ["classId"] = chosen.ClassId,
            ["className"] = chosen.ClassName,
            ["score"] = chosen.Score,
            ["accepted"] = chosen.Accepted
        };
        var json = payload.ToFiniteJsonString();
        SavePredictionJson(project.RootPath, node.Id, imageId, ".elcls.json", json);
        return new NativeCallResult
        {
            Success = true,
            Message = chosen.Accepted ? $"EL 分類推理完成：{chosen.ClassName}（{chosen.Score:0.000}）。" : $"EL 分類分數低於閾值（{chosen.Score:0.000}）。",
            Json = json
        };
    }

    private NativeCallResult InferElUnsuperCls(OpenProjectState project, FlowNodeRecord node, string imageId, OneClickPreparedImage prepared)
    {
        var model = _session.ElLightweight.TryLoadModel<ElUnsupervisedClsModel>(project.RootPath, node.Id, "el-unsuper-cls-model.json");
        if (model is null)
            return new NativeCallResult { Success = false, Message = "EL 非監督分類尚未建模，無法執行推理。" };

        var doc = _session.ElLightweight.LoadUnsuperCls(project, node.Id);
        var sw = Stopwatch.StartNew();
        ElUnsupervisedClsResult? chosen = null;
        foreach (var view in prepared.Views)
        {
            var r = ElUnsupervisedClsEngine.Infer(
                model,
                new ElImageSample { ImageId = view.CacheId, Image = view.Image.ModelBytes, Width = view.Image.Width, Height = view.Image.Height, Channels = view.Image.ModelChannels },
                doc.NgThreshold);
            if (chosen is null || r.Score > chosen.Score)
                chosen = r;
        }
        sw.Stop();

        if (chosen is null)
            return new NativeCallResult { Success = false, Message = "EL 非監督分類沒有可推理的視圖。" };

        var payload = new JsonObject
        {
            ["ok"] = true,
            ["elapsedMs"] = sw.Elapsed.TotalMilliseconds,
            ["score"] = chosen.Score,
            ["judgment"] = chosen.Judgment
        };
        var json = payload.ToFiniteJsonString();
        SavePredictionJson(project.RootPath, node.Id, imageId, ".elucls.json", json);
        return new NativeCallResult
        {
            Success = true,
            Message = $"EL 非監督分類推理完成：{chosen.Judgment}（得分 {chosen.Score:0.000}）。",
            Json = json
        };
    }

    private NativeCallResult InferElAnomalyCls(OpenProjectState project, FlowNodeRecord node, string imageId, OneClickPreparedImage prepared)
    {
        var model = _session.ElLightweight.TryLoadModel<ElAnomalyClsModel>(project.RootPath, node.Id, "el-anomaly-cls-model.json");
        if (model is null)
            return new NativeCallResult { Success = false, Message = "EL 異常分類尚未建模，無法執行推理。" };

        var doc = _session.ElLightweight.LoadAnomaly(project, node.Id);
        var sw = Stopwatch.StartNew();
        ElAnomalyClsResult? chosen = null;
        foreach (var view in prepared.Views)
        {
            var r = ElAnomalyClsEngine.Infer(
                model,
                new ElImageSample { ImageId = view.CacheId, Image = view.Image.ModelBytes, Width = view.Image.Width, Height = view.Image.Height, Channels = view.Image.ModelChannels },
                doc.Threshold);
            if (chosen is null || r.Score > chosen.Score)
                chosen = r;
        }
        sw.Stop();

        if (chosen is null)
            return new NativeCallResult { Success = false, Message = "EL 異常分類沒有可推理的視圖。" };

        var payload = new JsonObject
        {
            ["ok"] = true,
            ["elapsedMs"] = sw.Elapsed.TotalMilliseconds,
            ["score"] = chosen.Score,
            ["normalScore"] = chosen.NormalScore,
            ["judgment"] = chosen.Judgment
        };
        var json = payload.ToFiniteJsonString();
        SavePredictionJson(project.RootPath, node.Id, imageId, ".elanom.json", json);
        return new NativeCallResult
        {
            Success = true,
            Message = $"EL 異常分類推理完成：{chosen.Judgment}（正常得分 {chosen.NormalScore:0.000}）。",
            Json = json
        };
    }

    private NativeCallResult InferElOcr(OpenProjectState project, FlowNodeRecord node, string imageId, OneClickPreparedImage prepared)
    {
        var model = _session.Ocrs.TryLoadElModel(project.RootPath, node.Id);
        if (model is null)
            return new NativeCallResult { Success = false, Message = "EL 字元識別尚未建模，無法執行推理。" };

        var doc = _session.Ocrs.LoadOrCreateEl(project, node.Id);
        var sw = Stopwatch.StartNew();
        var arr = new JsonArray();
        int count = 0;
        foreach (var view in prepared.Views)
        {
            var chars = ElOcrEngine.Infer(model, doc, view.Image.Rgb, view.Image.Width, view.Image.Height, 3);
            foreach (var c in chars)
            {
                double x = c.X, y = c.Y, w = c.Width, h = c.Height;
                if (prepared.UsedUpstreamViews && view.View is not null)
                {
                    var mapped = ViewImageCropper.MapBoxToOriginal(view.View, x, y, w, h);
                    x = mapped.X;
                    y = mapped.Y;
                    w = mapped.Width;
                    h = mapped.Height;
                }
                arr.Add(new JsonObject
                {
                    ["text"] = c.Text,
                    ["x"] = x,
                    ["y"] = y,
                    ["w"] = w,
                    ["h"] = h,
                    ["score"] = c.Score
                });
                count++;
            }
        }
        sw.Stop();

        var payload = new JsonObject
        {
            ["ok"] = true,
            ["elapsedMs"] = sw.Elapsed.TotalMilliseconds,
            ["chars"] = arr
        };
        var json = payload.ToFiniteJsonString();
        SavePredictionJson(project.RootPath, node.Id, imageId, ".elocr.json", json);
        return new NativeCallResult
        {
            Success = true,
            Message = count == 0 ? "EL 字元識別推理完成，未辨識出字元。" : $"EL 字元識別推理完成，辨識 {count} 個字元。",
            Json = json
        };
    }

    private NativeCallResult InferElAssembly(OpenProjectState project, FlowNodeRecord node, string imageId, OneClickPreparedImage prepared)
    {
        var model = _session.Assemblies.TryLoadElModel(project.RootPath, node.Id);
        if (model is null)
            return new NativeCallResult { Success = false, Message = "EL 裝配檢查尚未建模，無法執行推理。" };

        var doc = _session.Assemblies.LoadOrCreateEl(project, node.Id);
        var sw = Stopwatch.StartNew();
        bool allOk = true;
        var details = new List<string>();
        var boxes = new JsonArray();
        foreach (var view in prepared.Views)
        {
            var r = ElAssemblyEngine.Infer(model, doc, view.Image.Rgb, view.Image.Width, view.Image.Height, 3);
            if (!r.Ok) allOk = false;
            details.AddRange(r.Details);
            foreach (var b in r.Detections)
            {
                double x = b.X, y = b.Y, w = b.Width, h = b.Height;
                double angle = view.View is not null ? ViewGeometry.NormalizeAngleDeg(view.View.AngleDeg) : 0;
                if (prepared.UsedUpstreamViews && view.View is not null)
                {
                    var mapped = ViewImageCropper.MapBoxToOriginal(view.View, x, y, w, h);
                    x = mapped.X;
                    y = mapped.Y;
                    w = mapped.Width;
                    h = mapped.Height;
                }
                var ruleName = doc.Rules.FirstOrDefault(rl => rl.ClassId == b.ClassId)?.Name;
                boxes.Add(new JsonObject
                {
                    ["classId"] = b.ClassId,
                    ["className"] = string.IsNullOrWhiteSpace(ruleName) ? $"類別{b.ClassId}" : ruleName,
                    ["x"] = x,
                    ["y"] = y,
                    ["w"] = w,
                    ["h"] = h,
                    ["angleDeg"] = angle,
                    ["score"] = b.Score
                });
            }
        }
        sw.Stop();

        var detailText = details.Count == 0 ? (allOk ? "EL 裝配檢查判定 OK。" : "EL 裝配檢查判定 NG。") : string.Join("；", details);
        var payload = new JsonObject
        {
            ["ok"] = allOk,
            ["elapsedMs"] = sw.Elapsed.TotalMilliseconds,
            ["details"] = detailText,
            ["boxes"] = boxes
        };
        var json = payload.ToFiniteJsonString();
        SavePredictionJson(project.RootPath, node.Id, imageId, ".elasm.json", json);
        return new NativeCallResult
        {
            Success = true,
            Message = detailText,
            Json = json
        };
    }

    private NativeCallResult InferVisionTool(OpenProjectState project, FlowNodeRecord node, string imageId, OneClickPreparedImage prepared)
    {
        var doc = _session.VisionTools.LoadOrCreate(project, node.Id);

        // 區域計算依上游節點的 imageId 結果彙總，且無上游視圖裁切時直接以 imageId 執行。
        if (!prepared.UsedUpstreamViews || string.Equals(node.TypeId, ToolRegistry.RegionCalcTypeId, StringComparison.OrdinalIgnoreCase))
        {
            var singleView = prepared.Views[0];
            var sv = BuildVisionScriptView(singleView);
            var executed = _session.VisionTools.Execute(project, doc, imageId, singleView.Image, sv);
            if (!executed.Success)
                return new NativeCallResult { Success = false, Message = string.IsNullOrWhiteSpace(executed.Message) ? "傳統視覺工具執行失敗。" : executed.Message };
            return new NativeCallResult
            {
                Success = true,
                Message = string.IsNullOrWhiteSpace(executed.Message) ? $"{node.DisplayName} 推理完成。" : executed.Message,
                Json = JsonSerializer.Serialize(executed, JsonFinite.Compact)
            };
        }

        // 套用上游視圖轉換時：逐視圖以暫存 ID 執行，再把座標映回原圖並合併為最終結果。
        var merged = new VisionToolImageResult
        {
            ImageId = imageId,
            NodeId = node.Id,
            TypeId = node.TypeId,
            Success = true
        };
        var judgments = new List<string>();
        var messages = new List<string>();
        var tempIds = new List<string>();

        foreach (var view in prepared.Views)
        {
            var tempId = UpstreamViewResolver.MakeSampleId(imageId, view.ViewId) + "__oneclick";
            tempIds.Add(tempId);
            var executed = _session.VisionTools.Execute(project, doc, tempId, view.Image, BuildVisionScriptView(view));
            if (!executed.Success)
            {
                CleanupVisionToolTemp(project.RootPath, doc, tempIds);
                return new NativeCallResult { Success = false, Message = string.IsNullOrWhiteSpace(executed.Message) ? "傳統視覺工具視圖推理失敗。" : executed.Message };
            }

            merged.ElapsedMs += executed.ElapsedMs;
            if (!string.IsNullOrWhiteSpace(executed.Judgment))
                judgments.Add(executed.Judgment);
            if (!string.IsNullOrWhiteSpace(executed.Message))
                messages.Add(executed.Message);
            if (executed.Calibration is not null)
                merged.Calibration = executed.Calibration;
            if (executed.OutputWidth > 0)
            {
                merged.OutputWidth = executed.OutputWidth;
                merged.OutputHeight = executed.OutputHeight;
                merged.CacheRelativePath = executed.CacheRelativePath;
            }

            foreach (var r in executed.Regions)
            {
                var mapped = ViewImageCropper.MapBoxToOriginal(view.View, r.MinX, r.MinY, Math.Max(1, r.Width), Math.Max(1, r.Height));
                var center = ViewImageCropper.MapPointToOriginal(view.View, r.CentroidX, r.CentroidY);
                var clone = r.Clone();
                clone.MinX = mapped.X;
                clone.MinY = mapped.Y;
                clone.MaxX = mapped.X + Math.Max(0, mapped.Width - 1);
                clone.MaxY = mapped.Y + Math.Max(0, mapped.Height - 1);
                clone.CentroidX = center.X;
                clone.CentroidY = center.Y;
                if (view.View is not null)
                    clone.AngleDeg = ViewGeometry.NormalizeAngleDeg(r.AngleDeg + view.View.AngleDeg);
                merged.Regions.Add(clone);
            }

            foreach (var m in executed.Measurements)
            {
                var p1 = ViewImageCropper.MapPointToOriginal(view.View, m.X, m.Y);
                var p2 = ViewImageCropper.MapPointToOriginal(view.View, m.X2, m.Y2);
                merged.Measurements.Add(new MeasurementItemResult
                {
                    ItemId = m.ItemId,
                    Name = m.Name,
                    Kind = m.Kind,
                    Success = m.Success,
                    WithinTolerance = m.WithinTolerance,
                    Value = m.Value,
                    X = p1.X,
                    Y = p1.Y,
                    X2 = p2.X,
                    Y2 = p2.Y,
                    Radius = m.Radius,
                    AngleDeg = view.View is not null ? ViewGeometry.NormalizeAngleDeg(m.AngleDeg + view.View.AngleDeg) : m.AngleDeg,
                    FitError = m.FitError,
                    Message = m.Message
                });
            }

            foreach (var b in executed.Barcodes)
            {
                var mappedPoints = b.Points.Select(pt =>
                {
                    var mp = ViewImageCropper.MapPointToOriginal(view.View, pt.X, pt.Y);
                    return new VisionPoint { X = mp.X, Y = mp.Y };
                }).ToList();
                merged.Barcodes.Add(new BarcodeHit
                {
                    Text = b.Text,
                    Format = b.Format,
                    Points = mappedPoints,
                    AngleDeg = view.View is not null ? ViewGeometry.NormalizeAngleDeg(b.AngleDeg + view.View.AngleDeg) : b.AngleDeg,
                    ElapsedMs = b.ElapsedMs
                });
            }
        }

        merged.RegionCount = merged.Regions.Count;
        merged.TotalArea = merged.Regions.Sum(r => r.Area);
        if (judgments.Any(j => string.Equals(j, "NG", StringComparison.OrdinalIgnoreCase)))
            merged.Judgment = "NG";
        else if (judgments.Count > 0)
            merged.Judgment = judgments[0];
        merged.Message = messages.Count > 0
            ? $"{messages[^1]}（已套用 {prepared.Views.Count} 個視圖並映回原圖）"
            : $"{node.DisplayName} 推理完成（已套用 {prepared.Views.Count} 個視圖並映回原圖）。";

        var finalPath = VisionToolService.ResultPath(project.RootPath, node.Id, imageId);
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
        JsonFileStore.Write(finalPath, merged);
        doc.LastResults[imageId] = merged;
        CleanupVisionToolTemp(project.RootPath, doc, tempIds);
        _session.VisionTools.Save(project.RootPath, doc);

        return new NativeCallResult
        {
            Success = true,
            Message = merged.Message,
            Json = JsonSerializer.Serialize(merged, JsonFinite.Compact)
        };
    }

    private static VisionScriptView BuildVisionScriptView(OneClickViewInput view) => new()
    {
        ViewId = view.ViewId,
        Cx = view.Image.Width * 0.5,
        Cy = view.Image.Height * 0.5,
        Width = view.Image.Width,
        Height = view.Image.Height,
        AngleDeg = view.View?.AngleDeg ?? 0
    };

    private static void CleanupVisionToolTemp(string root, VisionToolDocument doc, IReadOnlyList<string> tempIds)
    {
        foreach (var tempId in tempIds)
        {
            doc.LastResults.Remove(tempId);
            try
            {
                var p = VisionToolService.ResultPath(root, doc.NodeId, tempId);
                if (File.Exists(p))
                    File.Delete(p);
            }
            catch
            {
                // 暫存清理失敗不影響推理結果。
            }
        }
    }

    private static void SavePredictionJson(string projectRoot, string nodeId, string imageId, string suffix, string json)
    {
        var dir = Path.Combine(projectRoot, StudioFormat.ModelsFolderName, SegmentationService.ValidateId(nodeId, "節點識別碼"), StudioFormat.PredictionsFolderName);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, SegmentationService.ValidateId(imageId, "影像識別碼") + suffix);
        File.WriteAllText(path, json);
    }
}
