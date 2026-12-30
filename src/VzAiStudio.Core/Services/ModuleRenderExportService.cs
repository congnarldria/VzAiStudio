using System.Text.Json;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Core.VlmDetection;

namespace VzAiStudio.Core.Services;

/// <summary>資料包中單張渲染圖的紀錄。</summary>
public sealed class ModulePackageRenderedEntry
{
    public string ImageId { get; set; } = "";
    public string SourceFileName { get; set; } = "";
    /// <summary>相對於資料包根目錄的渲染圖路徑（例如 rendered/part.png）。</summary>
    public string RenderedFile { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    /// <summary>是否疊加了人工標注。</summary>
    public bool HasLabelOverlay { get; set; }
    /// <summary>是否疊加了推理結果。</summary>
    public bool HasPredictionOverlay { get; set; }
    /// <summary>繁體中文說明（例如無疊加、無法解碼原因）。</summary>
    public string Note { get; set; } = "";
}

/// <summary>
/// 模組資料包「包含渲染圖」：把原圖疊加上該模組的標注與推理結果，輸出可獨立檢視的 PNG。
/// 純 C# 實作（使用 Core 既有的 StudioImageCodec 解碼與 VlmPngEncoder 編碼），不依賴 WPF。
/// 疊加規則：
/// - 分割：標注遮罩半透明填色＋輪廓；推理機率圖經閾值轉成遮罩後，以同一類別顏色的斜紋填色＋虛線輪廓顯示。
/// - 非監督分割：OK 標注綠框、推理異常區域半透明填色＋輪廓。
/// - 檢測／VLM／OCR：標注框實線、推理框以對角色（青色）框線。
/// - 定位／裝配：標注點十字、推理點以青色十字。
/// - 分類／非監督分類：依 OK／NG 或類別顏色畫外框與頂部色條。
/// - 傳統視覺工具：結果區域外接框、量測線與條碼框。
/// 沒有任何標注與推理結果時輸出原圖副本並如實記錄。
/// </summary>
public sealed class ModuleRenderExportService
{
    // 直接建立各模組服務（不依賴 StudioSession），讓資料包服務不必持有整個工作階段。
    private readonly SegmentationService _segs = new();
    private readonly DetectionService _dets = new();
    private readonly ClassificationService _clss = new();
    private readonly LocationService _locs = new();
    private readonly AssemblyCheckService _asms = new();
    private readonly OcrService _ocrs = new();
    private readonly VlmDetectionService _vlms = new();
    private readonly UnsupervisedSegService _usegs = new();
    private readonly UnsupervisedClsService _uclss = new();
    private readonly ElLightweightService _els = new();
    private readonly VisionToolService _tools = new();
    private readonly ViewConverterService _vcs = new();
    private readonly SegmentationTrainingService _segTrain = new();
    private readonly DetectionTrainingService _detTrain = new();
    private readonly ClassificationTrainingService _clsTrain = new();
    private readonly LocationTrainingService _locTrain = new();
    private readonly VlmTrainingService _vlmTrain = new();
    private readonly UnsupervisedSegTrainingService _usegTrain = new();
    private readonly UnsupervisedClsTrainingService _uclsTrain = new();

    public ModuleRenderExportService() { }

    private static readonly (byte R, byte G, byte B) PredictionColor = (0, 229, 255);
    private static readonly (byte R, byte G, byte B) OkColor = (46, 204, 113);
    private static readonly (byte R, byte G, byte B) NgColor = (231, 76, 60);

    /// <summary>為資料包產生 rendered/ 目錄下的 PNG 渲染圖，回傳每張影像的紀錄。</summary>
    public List<ModulePackageRenderedEntry> ExportRendered(OpenProjectState project, string nodeId, string typeId, string renderedDir)
    {
        ArgumentNullException.ThrowIfNull(project);
        Directory.CreateDirectory(renderedDir);
        var entries = new List<ModulePackageRenderedEntry>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var image in project.Catalog.Images)
        {
            var entry = new ModulePackageRenderedEntry { ImageId = image.Id, SourceFileName = image.FileName };
            entries.Add(entry);
            try
            {
                var path = ProjectService.ResolveImagePath(project.RootPath, image);
                if (!File.Exists(path))
                {
                    entry.Note = "原圖檔案不存在，未產生渲染圖。";
                    continue;
                }

                DecodedImage decoded;
                try
                {
                    decoded = StudioImageCodec.DecodeFile(path);
                }
                catch (Exception ex)
                {
                    entry.Note = "原圖無法以內建解碼器讀取（僅支援 BMP／PNG／JPEG），未產生渲染圖：" + ex.Message;
                    continue;
                }

                var canvas = new RenderCanvas(decoded.Width, decoded.Height, decoded.Rgb);
                var state = new OverlayState();
                try
                {
                    DrawForModule(project, nodeId, typeId, image, canvas, state);
                }
                catch (Exception ex)
                {
                    state.Notes.Add("讀取標注或推理結果時發生錯誤，僅輸出可取得的內容：" + ex.Message);
                }

                entry.HasLabelOverlay = state.HasLabel;
                entry.HasPredictionOverlay = state.HasPrediction;
                if (!state.HasLabel && !state.HasPrediction)
                    state.Notes.Insert(0, "此影像沒有標注也沒有推理結果，輸出原圖副本。");
                entry.Note = string.Join("；", state.Notes);

                string stem = Path.GetFileNameWithoutExtension(image.FileName);
                string name = stem + ".png";
                int n = 2;
                while (!usedNames.Add(name))
                    name = $"{stem}_{n++}.png";
                File.WriteAllBytes(Path.Combine(renderedDir, name), VlmPngEncoder.EncodeRgb(new RgbImageBuffer(canvas.Width, canvas.Height, canvas.Rgb)));
                entry.RenderedFile = "rendered/" + name;
                entry.Width = canvas.Width;
                entry.Height = canvas.Height;
            }
            catch (Exception ex)
            {
                entry.Note = "產生渲染圖失敗：" + ex.Message;
            }
        }

        return entries;
    }

    private sealed class OverlayState
    {
        public bool HasLabel;
        public bool HasPrediction;
        public List<string> Notes { get; } = new();
    }

    /// <summary>某個視圖的座標資訊：View 為 null 代表整張原圖座標。</summary>
    private sealed record ViewRef(string ViewId, ViewItem? View, string CacheId);

    private List<ViewRef> ResolveViews(OpenProjectState project, string nodeId, string imageId)
    {
        var targets = UpstreamViewResolver.ResolveExecutionTargets(
            project.Flow, nodeId, imageId, vcId => _vcs.PeekOrDefault(project.RootPath, vcId));
        var list = new List<ViewRef>();
        foreach (var t in targets)
        {
            string cacheId = targets.Count == 1 ? imageId : UpstreamViewResolver.MakeSampleId(imageId, t.ViewId);
            list.Add(new ViewRef(t.ViewId, t.View, cacheId));
        }

        return list;
    }

    /// <summary>找出標注檔所屬視圖的幾何；找不到時回傳 null（視為原圖座標）。</summary>
    private ViewItem? FindViewGeometry(OpenProjectState project, string nodeId, string imageId, string viewId)
    {
        if (string.Equals(viewId, ViewClipBuilder.FullViewId, StringComparison.OrdinalIgnoreCase))
            return null;
        var vcId = UpstreamViewResolver.FindUpstreamViewConverter(project.Flow, nodeId);
        if (vcId is null)
            return null;
        var doc = _vcs.PeekOrDefault(project.RootPath, vcId);
        var snap = doc.LastApplied.FirstOrDefault(s => string.Equals(s.ImageId, imageId, StringComparison.OrdinalIgnoreCase));
        var view = snap?.Views.FirstOrDefault(v => string.Equals(v.ViewId, viewId, StringComparison.OrdinalIgnoreCase));
        if (view is null && doc.Images.TryGetValue(imageId, out var state))
            view = state.Views.FirstOrDefault(v => string.Equals(v.ViewId, viewId, StringComparison.OrdinalIgnoreCase));
        return view;
    }

    private void DrawForModule(OpenProjectState project, string nodeId, string typeId, ProjectImageRecord image, RenderCanvas canvas, OverlayState state)
    {
        switch (typeId)
        {
            case "segment":
                DrawSegmentation(project, nodeId, image, canvas, state);
                break;
            case "unsuper-segment":
            case "el-unsuper-segment":
                DrawUnsuperSeg(project, nodeId, typeId, image, canvas, state);
                break;
            case "detection":
                DrawDetection(project, nodeId, image, canvas, state);
                break;
            case "vlm-detection":
                DrawVlm(project, nodeId, image, canvas, state);
                break;
            case "ocr":
                DrawOcr(project, nodeId, image, canvas, state);
                break;
            case "location":
                DrawLocation(project, nodeId, image, canvas, state, assembly: false);
                break;
            case "assembly-check":
                DrawLocation(project, nodeId, image, canvas, state, assembly: true);
                break;
            case "classify":
                DrawClassification(project, nodeId, image, canvas, state);
                break;
            case "unsuper-classify":
                DrawUnsuperCls(project, nodeId, image, canvas, state);
                break;
            case "el-classify":
            case "el-unsuper-classify":
            case "el-anomaly-classify":
                DrawElClassification(project, nodeId, typeId, image, canvas, state);
                break;
            case "el-ocr":
                DrawElOcr(project, nodeId, image, canvas, state);
                break;
            case "el-assembly-check":
                DrawElAssembly(project, nodeId, image, canvas, state);
                break;
            default:
                if (IsVisionTool(typeId))
                    DrawVisionTool(project, nodeId, image, canvas, state);
                else
                    state.Notes.Add($"模組類型「{typeId}」沒有可視覺化的標注或推理結果，輸出原圖副本。");
                break;
        }
    }

    private static bool IsVisionTool(string typeId) => typeId is
        ToolRegistry.RegionCalcTypeId or ToolRegistry.ImagePreprocessTypeId or ToolRegistry.BlobAnalysisTypeId or
        ToolRegistry.MeasurementTypeId or ToolRegistry.BarcodeTypeId or ToolRegistry.CameraCalibrationTypeId or
        ToolRegistry.CustomRegionTypeId;

    // ───────────── 分割 ─────────────

    private void DrawSegmentation(OpenProjectState project, string nodeId, ProjectImageRecord image, RenderCanvas canvas, OverlayState state)
    {
        var doc = _segs.LoadOrCreate(project, nodeId);
        var merged = _segs.LoadMergedCanvas(project.RootPath, doc, image.Id, canvas.Width, canvas.Height);
        foreach (var u in merged.Unreadable)
            state.Notes.Add(u);
        var colors = new Dictionary<int, (byte, byte, byte)>();
        foreach (var c in doc.Palette.Classes)
            colors[c.Id] = AnnotationOverlayComposer.ParseColor(c.Color, AnnotationOverlayComposer.DefaultDefectRgb);
        (byte, byte, byte) fallbackColor = AnnotationOverlayComposer.ResolveClassColor(doc.Palette, -1);
        if (merged.Canvas.HasAnyDefect())
        {
            canvas.OverlayMask(i => merged.Canvas.Defect[i], id => colors.TryGetValue(id, out var c) ? c : fallbackColor, 110, outline: null);
            state.HasLabel = true;
        }

        var map = _segTrain.TryLoadPrediction(project.RootPath, nodeId, image.Id);
        if (map is not null)
        {
            if (map.Width == canvas.Width && map.Height == canvas.Height)
            {
                var applied = SegmentationThresholdEngine.Apply(map, _segTrain.LoadThresholdsOrDefault(project.RootPath, nodeId));
                bool locate = VzAiStudio.Core.Flow.FlowNodeRoles.IsLocateTarget(project, nodeId);
                if (locate)
                {
                    int found = VzAiStudio.Core.Flow.FlowNodeRoles.CountTargets(project, nodeId, applied.Regions.Select(r => ((int)r.ClassId, (int)r.Area)));
                    state.Notes.Add("定位目標：" + VzAiStudio.Core.Flow.FlowNodeRoles.DescribeTargets(found) + "。");
                    state.HasPrediction = true;
                }
                if (applied.Mask.Length >= canvas.Width * canvas.Height && applied.Mask.Any(v => v != 0))
                {
                    canvas.OverlayMask(i => applied.Mask[i], id => colors.TryGetValue(id, out var c) ? c : fallbackColor, 90, outline: null, predictionStyle: true);
                    state.HasPrediction = true;
                }
                else if (!locate)
                {
                    // 推理已完成但沒有檢出缺陷：以綠色外框表示推理結果為 OK。
                    canvas.DrawBorder(OkColor, 3);
                    state.HasPrediction = true;
                    state.Notes.Add("分割推理結果未檢出缺陷（OK），以綠色外框表示。");
                }
            }
            else
            {
                state.Notes.Add($"分割推理機率圖尺寸 {map.Width}×{map.Height} 與原圖 {canvas.Width}×{canvas.Height} 不符，未疊加推理結果。");
            }
        }
    }

    private void DrawUnsuperSeg(OpenProjectState project, string nodeId, string typeId, ProjectImageRecord image, RenderCanvas canvas, OverlayState state)
    {
        // 非監督分割標注：OK 影像以綠色外框表示。
        try
        {
            if (typeId == "unsuper-segment")
            {
                var doc = _usegs.LoadOrCreate(project, nodeId);
                if (doc.Images.TryGetValue(image.Id, out var rec) && rec.Status == Anomaly.UnsupervisedImageStatus.Ok)
                {
                    canvas.DrawBorder(OkColor, 3);
                    state.HasLabel = true;
                }
            }
        }
        catch (Exception ex)
        {
            state.Notes.Add("讀取非監督分割標注失敗：" + ex.Message);
        }

        var cache = _usegTrain.TryLoadScoreCache(project.RootPath, nodeId, image.Id);
        if (cache is null)
            return;
        if (cache.Width != canvas.Width || cache.Height != canvas.Height)
        {
            state.Notes.Add($"非監督分割得分圖尺寸 {cache.Width}×{cache.Height} 與原圖不符，未疊加推理結果。");
            return;
        }

        byte[] mask;
        bool isNg;
        if (typeId == "el-unsuper-segment")
        {
            var doc = _els.LoadUnsuperSeg(project, nodeId);
            var post = Anomaly.ElUnsupervisedSegEngine.ApplyThresholds(cache.Scores, cache.Width, cache.Height, doc.Config);
            mask = post.Mask;
            isNg = post.IsNg;
        }
        else
        {
            var post = _usegTrain.RecalcFromCache(project.RootPath, nodeId, image.Id, _usegTrain.LoadInferOrDefault(project.RootPath, nodeId));
            mask = post.Mask;
            isNg = post.IsNg;
        }

        if (mask.Length >= canvas.Width * canvas.Height && mask.Any(v => v != 0))
        {
            canvas.OverlayMask(i => mask[i], _ => PredictionColor, 100, outline: PredictionColor);
        }
        else if (!isNg)
        {
            canvas.DrawBorder(OkColor, 3);
        }

        state.HasPrediction = true;
    }

    // ───────────── 檢測 ─────────────

    private void DrawDetection(OpenProjectState project, string nodeId, ProjectImageRecord image, RenderCanvas canvas, OverlayState state)
    {
        var doc = _dets.LoadOrCreate(project, nodeId);
        (byte, byte, byte) ColorOf(byte id)
        {
            var c = doc.Palette.Classes.FirstOrDefault(x => x.Id == id);
            return AnnotationOverlayComposer.ParseColor(c?.Color, (0xE7, 0x4C, 0x3C));
        }

        foreach (var viewId in ListStoredViewIds(DetectionService.NodeDir(project.RootPath, nodeId), "boxes", image.Id, StudioFormat.DetectionBoxSuffix))
        {
            var boxes = _dets.LoadBoxes(project.RootPath, nodeId, image.Id, viewId);
            var view = FindViewGeometry(project, nodeId, image.Id, viewId);
            foreach (var b in boxes)
            {
                var m = ViewImageCropper.MapBoxToOriginal(view, b.X, b.Y, b.Width, b.Height);
                canvas.DrawRect(m.X, m.Y, m.Width, m.Height, ColorOf(b.ClassId), 2);
                state.HasLabel = true;
            }
        }

        var infer = _detTrain.LoadThresholdsOrDefault(project.RootPath, nodeId);
        bool anyCache = false;
        foreach (var v in ResolveViews(project, nodeId, image.Id))
        {
            var cache = _detTrain.TryLoadPrediction(project.RootPath, nodeId, v.CacheId);
            if (cache is null)
                continue;
            anyCache = true;
            foreach (var b in DetectionNmsEngine.Apply(cache.RawBoxes, infer))
            {
                var m = ViewImageCropper.MapBoxToOriginal(v.View, b.X, b.Y, b.Width, b.Height);
                canvas.DrawRect(m.X, m.Y, m.Width, m.Height, PredictionColor, 2);
            }
        }

        if (anyCache)
        {
            state.HasPrediction = true;
            state.Notes.Add("檢測推理框以青色框線表示。");
        }
    }

    private void DrawVlm(OpenProjectState project, string nodeId, ProjectImageRecord image, RenderCanvas canvas, OverlayState state)
    {
        foreach (var viewId in ListStoredViewIds(VlmDetectionService.NodeDir(project.RootPath, nodeId), "boxes", image.Id, StudioFormat.VlmBoxSuffix))
        {
            var boxes = _vlms.LoadBoxes(project.RootPath, nodeId, image.Id, viewId);
            var view = FindViewGeometry(project, nodeId, image.Id, viewId);
            foreach (var b in boxes)
            {
                var m = ViewImageCropper.MapBoxToOriginal(view, b.X, b.Y, b.Width, b.Height);
                canvas.DrawRect(m.X, m.Y, m.Width, m.Height, (255, 170, 0), 2);
                state.HasLabel = true;
            }
        }

        var infer = _vlmTrain.LoadThresholdsOrDefault(project.RootPath, nodeId);
        bool anyCache = false;
        foreach (var v in ResolveViews(project, nodeId, image.Id))
        {
            var cache = _vlmTrain.TryLoadPrediction(project.RootPath, nodeId, v.CacheId);
            if (cache is null)
                continue;
            anyCache = true;
            foreach (var b in VlmFilterEngine.Apply(cache.RawBoxes, infer))
            {
                var m = ViewImageCropper.MapBoxToOriginal(v.View, b.X, b.Y, b.Width, b.Height);
                canvas.DrawRect(m.X, m.Y, m.Width, m.Height, PredictionColor, 2);
            }
        }

        if (anyCache)
            state.HasPrediction = true;
    }

    private void DrawOcr(OpenProjectState project, string nodeId, ProjectImageRecord image, RenderCanvas canvas, OverlayState state)
    {
        foreach (var viewId in ListStoredViewIds(LocationService.NodeDir(project.RootPath, nodeId), "chars", image.Id, StudioFormat.OcrBoxSuffix))
        {
            var boxes = _ocrs.LoadBoxes(project.RootPath, nodeId, image.Id, viewId);
            var view = FindViewGeometry(project, nodeId, image.Id, viewId);
            foreach (var b in boxes)
            {
                var m = ViewImageCropper.MapBoxToOriginal(view, b.X, b.Y, b.Width, b.Height);
                canvas.DrawRect(m.X, m.Y, m.Width, m.Height, (255, 200, 0), 2);
                state.HasLabel = true;
            }
        }

        // OCR 推理結果不寫入磁碟快取，渲染圖只疊加 OCR 標注框。
        state.Notes.Add("OCR 推理結果未保存為磁碟快取，渲染圖僅疊加 OCR 標注框。");
    }

    // ───────────── 定位／裝配 ─────────────

    private void DrawLocation(OpenProjectState project, string nodeId, ProjectImageRecord image, RenderCanvas canvas, OverlayState state, bool assembly)
    {
        var viewIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ViewClipBuilder.FullViewId };
        Dictionary<string, LocationImageRecord>? images = assembly
            ? _asms.LoadOrCreate(project, nodeId).Images
            : _locs.LoadOrCreate(project, nodeId).Images;
        if (images.TryGetValue(image.Id, out var rec))
            foreach (var k in rec.Views.Keys)
                viewIds.Add(k);
        foreach (var v in ListStoredViewIds(LocationService.NodeDir(project.RootPath, nodeId), "points", image.Id, StudioFormat.LocationPointSuffix))
            viewIds.Add(v);

        foreach (var viewId in viewIds)
        {
            List<LocationPoint> points;
            if (assembly)
            {
                points = rec is not null && rec.Views.TryGetValue(viewId, out var vr) ? vr.Points : [];
            }
            else
            {
                points = _locs.LoadPoints(project.RootPath, nodeId, image.Id, viewId);
            }

            var view = FindViewGeometry(project, nodeId, image.Id, viewId);
            foreach (var p in points)
            {
                var m = ViewImageCropper.MapPointToOriginal(view, p.X, p.Y);
                canvas.DrawCross(m.X, m.Y, 7, (255, 64, 64), 2);
                state.HasLabel = true;
            }
        }

        bool anyCache = false;
        foreach (var v in ResolveViews(project, nodeId, image.Id))
        {
            var cache = _locTrain.TryLoadPrediction(project.RootPath, nodeId, v.CacheId);
            if (cache is null)
                continue;
            anyCache = true;
            foreach (var p in cache.RawPoints)
            {
                var m = ViewImageCropper.MapPointToOriginal(v.View, p.X, p.Y);
                canvas.DrawCross(m.X, m.Y, 10, PredictionColor, 2);
            }
        }

        if (anyCache)
        {
            state.HasPrediction = true;
            state.Notes.Add("推理定位點以青色十字表示，標注點以紅色十字表示。");
        }
    }

    // ───────────── 分類 ─────────────

    private void DrawClassification(OpenProjectState project, string nodeId, ProjectImageRecord image, RenderCanvas canvas, OverlayState state)
    {
        var doc = _clss.LoadOrCreate(project, nodeId);
        var status = ClassificationService.GetViewStatus(doc, image.Id, ViewClipBuilder.FullViewId);
        if (doc.Images.TryGetValue(image.Id, out var rec) && (status == Classification.ClassificationImageStatus.Labeled || rec.Views.Values.Any(v => v.Status == Classification.ClassificationImageStatus.Labeled)))
        {
            byte id = ClassificationService.GetViewClassId(doc, image.Id, ViewClipBuilder.FullViewId);
            if (id == 0)
                id = rec.Views.Values.FirstOrDefault(v => v.Status == Classification.ClassificationImageStatus.Labeled)?.ClassId ?? 0;
            if (id != 0)
            {
                var cls = doc.Palette.Classes.FirstOrDefault(c => c.Id == id);
                var color = cls is null ? NgColor : AnnotationOverlayComposer.ParseColor(cls.Color, NgColor);
                canvas.DrawBorder(color, 4);
                canvas.DrawTopBar(color, Math.Max(4, canvas.Height / 16), 0.0, 0.5);
                state.HasLabel = true;
                state.Notes.Add($"標注類別：{cls?.Name ?? "類別" + id}（左半頂部色條與外框）。");
            }
        }

        bool anyCache = false;
        string predName = "";
        foreach (var v in ResolveViews(project, nodeId, image.Id))
        {
            var cache = _clsTrain.TryLoadPrediction(project.RootPath, nodeId, v.CacheId);
            if (cache is null)
                continue;
            anyCache = true;
            var cls = doc.Palette.Classes.FirstOrDefault(c => c.Id == cache.PredictedClassId);
            predName = cls?.Name ?? $"類別{cache.PredictedClassId}";
            bool ok = string.Equals(predName, "OK", StringComparison.OrdinalIgnoreCase);
            var color = ok ? OkColor : (cls is null ? NgColor : AnnotationOverlayComposer.ParseColor(cls.Color, NgColor));
            canvas.DrawTopBar(color, Math.Max(4, canvas.Height / 16), 0.5, 1.0);
            if (!state.HasLabel)
                canvas.DrawBorder(color, 4);
        }

        if (anyCache)
        {
            state.HasPrediction = true;
            state.Notes.Add($"推理類別：{predName}（右半頂部色條）。");
        }
    }

    private void DrawUnsuperCls(OpenProjectState project, string nodeId, ProjectImageRecord image, RenderCanvas canvas, OverlayState state)
    {
        try
        {
            var doc = _uclss.LoadOrCreate(project, nodeId);
            if (doc.Images.TryGetValue(image.Id, out var rec) && rec.Status == Anomaly.UnsupervisedImageStatus.Ok)
            {
                canvas.DrawBorder(OkColor, 4);
                canvas.DrawTopBar(OkColor, Math.Max(4, canvas.Height / 16), 0.0, 0.5);
                state.HasLabel = true;
            }
        }
        catch (Exception ex)
        {
            state.Notes.Add("讀取非監督分類標注失敗：" + ex.Message);
        }

        var pred = _uclsTrain.TryLoadPrediction(project.RootPath, nodeId, image.Id);
        if (pred is null)
            return;
        bool ok = string.Equals(pred.Judgment, "OK", StringComparison.OrdinalIgnoreCase);
        var color = ok ? OkColor : NgColor;
        canvas.DrawTopBar(color, Math.Max(4, canvas.Height / 16), 0.5, 1.0);
        if (!state.HasLabel)
            canvas.DrawBorder(color, 4);
        state.HasPrediction = true;
        state.Notes.Add($"推理判定：{(ok ? "OK" : pred.Judgment)}（右半頂部色條）。");
    }

    private static string PredictionJsonPath(OpenProjectState project, string nodeId, string imageId, string suffix) =>
        Path.Combine(project.RootPath, StudioFormat.ModelsFolderName, nodeId, StudioFormat.PredictionsFolderName, imageId + suffix);

    private void DrawElClassification(OpenProjectState project, string nodeId, string typeId, ProjectImageRecord image, RenderCanvas canvas, OverlayState state)
    {
        string suffix = typeId switch
        {
            "el-classify" => ".elcls.json",
            "el-unsuper-classify" => ".elucls.json",
            _ => ".elanom.json"
        };
        var path = PredictionJsonPath(project, nodeId, image.Id, suffix);
        if (!File.Exists(path))
            return;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        bool? ok = null;
        foreach (var key in new[] { "accepted", "isOk", "ok" })
        {
            if (root.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                ok = v.GetBoolean();
                break;
            }
        }

        if (ok is null && root.TryGetProperty("judgment", out var j) && j.ValueKind == JsonValueKind.String)
            ok = string.Equals(j.GetString(), "OK", StringComparison.OrdinalIgnoreCase);
        if (ok is null)
        {
            state.Notes.Add("EL 分類推理結果沒有可判讀的 OK／NG 欄位，未疊加。");
            return;
        }

        var color = ok.Value ? OkColor : NgColor;
        canvas.DrawBorder(color, 4);
        canvas.DrawTopBar(color, Math.Max(4, canvas.Height / 16), 0.0, 1.0);
        state.HasPrediction = true;
        state.Notes.Add($"EL 推理判定：{(ok.Value ? "OK" : "NG")}。");
    }

    private void DrawElOcr(OpenProjectState project, string nodeId, ProjectImageRecord image, RenderCanvas canvas, OverlayState state)
    {
        var path = PredictionJsonPath(project, nodeId, image.Id, ".elocr.json");
        if (!File.Exists(path))
            return;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var item in EnumerateAny(doc.RootElement, "chars", "boxes", "detections"))
        {
            var (x, y, w, h) = ReadBox(item);
            canvas.DrawRect(x, y, w, h, PredictionColor, 2);
            state.HasPrediction = true;
        }
    }

    private void DrawElAssembly(OpenProjectState project, string nodeId, ProjectImageRecord image, RenderCanvas canvas, OverlayState state)
    {
        var doc = _asms.LoadOrCreateEl(project, nodeId);
        if (doc.Images.TryGetValue(image.Id, out var rec))
        {
            foreach (var b in rec.Boxes)
            {
                var view = FindViewGeometry(project, nodeId, image.Id, b.ViewId);
                var m = ViewImageCropper.MapBoxToOriginal(view, b.X, b.Y, b.Width, b.Height);
                canvas.DrawRect(m.X, m.Y, m.Width, m.Height, (255, 170, 0), 2);
                state.HasLabel = true;
            }
        }

        var path = PredictionJsonPath(project, nodeId, image.Id, ".elasm.json");
        if (!File.Exists(path))
            return;
        using var pdoc = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var item in EnumerateAny(pdoc.RootElement, "detections", "boxes"))
        {
            var (x, y, w, h) = ReadBox(item);
            canvas.DrawRect(x, y, w, h, PredictionColor, 2);
            state.HasPrediction = true;
        }
    }

    private void DrawVisionTool(OpenProjectState project, string nodeId, ProjectImageRecord image, RenderCanvas canvas, OverlayState state)
    {
        var result = _tools.TryLoadResult(project.RootPath, nodeId, image.Id);
        if (result is null)
            return;
        foreach (var r in result.Regions)
        {
            canvas.DrawRect(r.MinX, r.MinY, Math.Max(1, r.MaxX - r.MinX), Math.Max(1, r.MaxY - r.MinY), PredictionColor, 2);
            state.HasPrediction = true;
        }

        foreach (var m in result.Measurements)
        {
            if (!m.Success)
                continue;
            canvas.DrawLine(m.X, m.Y, m.X2, m.Y2, (255, 220, 0), 2);
            canvas.DrawCross(m.X, m.Y, 5, (255, 220, 0), 1);
            state.HasPrediction = true;
        }

        foreach (var b in result.Barcodes)
        {
            if (b.Points.Count == 0)
                continue;
            double minX = b.Points.Min(p => p.X), maxX = b.Points.Max(p => p.X);
            double minY = b.Points.Min(p => p.Y), maxY = b.Points.Max(p => p.Y);
            canvas.DrawRect(minX, minY, Math.Max(1, maxX - minX), Math.Max(1, maxY - minY), (0, 255, 128), 2);
            state.HasPrediction = true;
        }

        if (!string.IsNullOrWhiteSpace(result.Judgment))
        {
            bool ok = string.Equals(result.Judgment, "OK", StringComparison.OrdinalIgnoreCase);
            canvas.DrawTopBar(ok ? OkColor : NgColor, Math.Max(4, canvas.Height / 16), 0.0, 1.0);
            state.HasPrediction = true;
        }
    }

    private static IEnumerable<JsonElement> EnumerateAny(JsonElement root, params string[] keys)
    {
        if (root.ValueKind != JsonValueKind.Object)
            yield break;
        foreach (var key in keys)
        {
            if (root.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                    yield return item;
                yield break;
            }
        }
    }

    private static double Num(JsonElement item, params string[] names)
    {
        foreach (var n in names)
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number)
                return v.GetDouble();
        return 0;
    }

    private static (double X, double Y, double W, double H) ReadBox(JsonElement item)
    {
        double x = Num(item, "x", "xmin", "minX");
        double y = Num(item, "y", "ymin", "minY");
        double w = Num(item, "width", "w");
        double h = Num(item, "height", "h");
        if (w <= 0) w = Num(item, "xmax", "maxX") - x;
        if (h <= 0) h = Num(item, "ymax", "maxY") - y;
        return (x, y, Math.Max(1, w), Math.Max(1, h));
    }

    /// <summary>列出某張影像已保存的標注視圖識別碼（依檔名）。</summary>
    private static List<string> ListStoredViewIds(string nodeDir, string subFolder, string imageId, string suffix)
    {
        var ids = new List<string> { ViewClipBuilder.FullViewId };
        try
        {
            var dir = Path.Combine(nodeDir, subFolder, imageId);
            if (Directory.Exists(dir))
            {
                foreach (var file in Directory.GetFiles(dir, "*" + suffix))
                {
                    var name = Path.GetFileName(file);
                    var id = name[..^suffix.Length];
                    if (id.Length > 0 && !ids.Contains(id, StringComparer.OrdinalIgnoreCase))
                        ids.Add(id);
                }
            }
        }
        catch
        {
            // 列舉失敗時至少保留整張圖。
        }

        return ids;
    }
}

/// <summary>純 C# RGB 畫布，提供半透明遮罩、框線、十字、外框與色條繪製。</summary>
internal sealed class RenderCanvas
{
    public int Width { get; }
    public int Height { get; }
    public byte[] Rgb { get; }

    public RenderCanvas(int width, int height, byte[] rgb)
    {
        Width = width;
        Height = height;
        Rgb = (byte[])rgb.Clone();
    }

    private void Blend(int x, int y, (byte R, byte G, byte B) color, byte alpha)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height)
            return;
        int p = (y * Width + x) * 3;
        double a = alpha / 255.0;
        Rgb[p] = (byte)Math.Round(color.R * a + Rgb[p] * (1 - a));
        Rgb[p + 1] = (byte)Math.Round(color.G * a + Rgb[p + 1] * (1 - a));
        Rgb[p + 2] = (byte)Math.Round(color.B * a + Rgb[p + 2] * (1 - a));
    }

    /// <summary>半透明疊加類別遮罩，並在邊界畫輪廓。</summary>
    public void OverlayMask(Func<int, int> valueAt, Func<int, (byte, byte, byte)> colorOf, byte fillAlpha, (byte, byte, byte)? outline, bool predictionStyle = false)
    {
        int w = Width, h = Height;
        var values = new int[w * h];
        for (int i = 0; i < values.Length; i++)
            values[i] = valueAt(i);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int v = values[y * w + x];
                if (v == 0)
                    continue;
                bool boundary = x == 0 || y == 0 || x == w - 1 || y == h - 1
                    || values[y * w + x - 1] != v || values[y * w + x + 1] != v
                    || values[(y - 1) * w + x] != v || values[(y + 1) * w + x] != v;
                if (predictionStyle)
                {
                    if (boundary)
                        Blend(x, y, AnnotationOverlayComposer.IsPredictionDash(x, y) ? colorOf(v) : ((byte)255, (byte)255, (byte)255), 235);
                    else
                        Blend(x, y, colorOf(v), AnnotationOverlayComposer.IsPredictionHatch(x, y) ? fillAlpha : (byte)(fillAlpha / 2));
                }
                else if (boundary)
                    Blend(x, y, outline ?? colorOf(v), 235);
                else
                    Blend(x, y, colorOf(v), fillAlpha);
            }
        }
    }

    public void DrawRect(double x, double y, double w, double h, (byte, byte, byte) color, int thickness)
    {
        int x0 = (int)Math.Round(x), y0 = (int)Math.Round(y);
        int x1 = (int)Math.Round(x + w), y1 = (int)Math.Round(y + h);
        if (x1 < x0) (x0, x1) = (x1, x0);
        if (y1 < y0) (y0, y1) = (y1, y0);
        for (int t = 0; t < thickness; t++)
        {
            for (int xx = x0 - t; xx <= x1 + t; xx++)
            {
                Blend(xx, y0 - t, color, 255);
                Blend(xx, y1 + t, color, 255);
            }

            for (int yy = y0 - t; yy <= y1 + t; yy++)
            {
                Blend(x0 - t, yy, color, 255);
                Blend(x1 + t, yy, color, 255);
            }
        }
    }

    public void DrawCross(double cx, double cy, int radius, (byte, byte, byte) color, int thickness)
    {
        int x = (int)Math.Round(cx), y = (int)Math.Round(cy);
        int half = Math.Max(0, thickness / 2);
        for (int d = -radius; d <= radius; d++)
        {
            for (int t = -half; t <= half + (thickness % 2 == 0 ? 1 : 0); t++)
            {
                Blend(x + d, y + t, color, 255);
                Blend(x + t, y + d, color, 255);
            }
        }
    }

    public void DrawLine(double x0, double y0, double x1, double y1, (byte, byte, byte) color, int thickness)
    {
        int steps = (int)Math.Ceiling(Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0))) + 1;
        int half = Math.Max(0, thickness / 2);
        for (int s = 0; s <= steps; s++)
        {
            double t = steps == 0 ? 0 : (double)s / steps;
            int x = (int)Math.Round(x0 + (x1 - x0) * t);
            int y = (int)Math.Round(y0 + (y1 - y0) * t);
            for (int dx = -half; dx <= half; dx++)
                for (int dy = -half; dy <= half; dy++)
                    Blend(x + dx, y + dy, color, 255);
        }
    }

    public void DrawBorder((byte, byte, byte) color, int thickness)
    {
        for (int t = 0; t < thickness; t++)
        {
            for (int x = 0; x < Width; x++)
            {
                Blend(x, t, color, 255);
                Blend(x, Height - 1 - t, color, 255);
            }

            for (int y = 0; y < Height; y++)
            {
                Blend(t, y, color, 255);
                Blend(Width - 1 - t, y, color, 255);
            }
        }
    }

    /// <summary>在頂部畫水平色條，範圍以寬度比例表示。</summary>
    public void DrawTopBar((byte, byte, byte) color, int thickness, double fromRatio, double toRatio)
    {
        int x0 = (int)Math.Round(Width * fromRatio), x1 = (int)Math.Round(Width * toRatio);
        int y0 = Math.Min(4, Math.Max(0, Height - 1));
        for (int y = y0; y < Math.Min(Height, y0 + thickness); y++)
            for (int x = x0; x < x1; x++)
                Blend(x, y, color, 255);
    }
}
