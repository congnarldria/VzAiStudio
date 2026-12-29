using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Classification;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.GeometricMatching;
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

namespace VzAiStudio.Core.Judgment;

/// <summary>
/// 從第 6～10 階段節點的推理快取或標注組出 JudgmentSample。沒有結果時誠實留下空集合。
/// </summary>
public static class JudgmentSampleBuilder
{
    public static JudgmentSample Build(
        OpenProjectState project,
        FlowDocument flow,
        string imageId,
        JudgmentImage image,
        IEnumerable<string>? participatingNodeIds = null)
    {
        var allow = participatingNodeIds?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var nodes = new List<JudgmentNodeResult>();
        foreach (var node in flow.Nodes)
        {
            if (allow is not null && !allow.Contains(node.Id) &&
                !string.Equals(node.TypeId, ToolRegistry.InputTypeId, StringComparison.OrdinalIgnoreCase))
                continue;

            nodes.Add(BuildNode(project, node, imageId, image));
        }

        var sample = new JudgmentSample(imageId, image, nodes);
        try { AttachInstances(project, flow, sample, nodes); }
        catch (Exception ex) when (ex is Exceptions.StudioException or IOException)
        {
            // 讀不到個體資訊時退回整張圖判定。
            sample.HasInstanceFlow = false;
            sample.Instances.Clear();
        }
        return sample;
    }

    /// <summary>找出參與判定的下游節點所檢查的個體，並把結果對應到個體。</summary>
    private static void AttachInstances(OpenProjectState project, FlowDocument flow, JudgmentSample sample, List<JudgmentNodeResult> nodes)
    {
        var svc = new SegmentationTrainingService();
        var offsets = new Dictionary<string, (int Offset, HashSet<string> Views, JudgmentNodeResult Owner)>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in nodes)
        {
            if (n.TypeId is "input" or "view-converter" or "integration") continue;
            if (DynamicCropResolver.FindActive(project, n.NodeId) is not { } dc) continue;
            if (!offsets.TryGetValue(dc.Id, out var slot))
            {
                List<DynamicCropInstance> found;
                if (n.TypeId == "segment" && InstancePredictionStore.TryLoad(svc, project.RootPath, n.NodeId, sample.ImageId) is { } rec)
                    found = rec.Record.Instances;
                else
                {
                    var crop = DynamicCropResolver.ResolveCached(project, dc.Id, dc.Doc, sample.ImageId, sample.Image.Width, sample.Image.Height, sample.Image.GrayPixels);
                    if (!crop.HasUpstreamResult) continue;
                    found = crop.Instances;
                }
                slot = (sample.Instances.Count, found.Select(f => f.ViewId).ToHashSet(), n);
                offsets[dc.Id] = slot;
                sample.HasInstanceFlow = true;
                foreach (var f in found)
                    sample.Instances.Add(new JudgmentInstance
                    {
                        Index = sample.Instances.Count, SourceNodeId = f.SourceNodeId, ViewId = f.ViewId,
                        X = f.X, Y = f.Y, Width = f.Width, Height = f.Height,
                        CropX = f.CropX, CropY = f.CropY, CropWidth = f.CropWidth, CropHeight = f.CropHeight, Score = f.Score
                    });
            }
            n.PerInstance = true;
            var mine = sample.Instances.Skip(slot.Offset).Take(slot.Views.Count).ToList();
            int Map(int i, double x, double y)
            {
                if (i >= 0 || mine.Count == 0) return i < 0 || i >= mine.Count ? -1 : i + slot.Offset;
                var hit = mine.FirstOrDefault(m => x >= m.CropX && y >= m.CropY && x < m.CropX + m.CropWidth && y < m.CropY + m.CropHeight);
                return (hit ?? mine[0]).Index;
            }
            foreach (var r in n.Regions) r.InstanceIndex = Map(r.InstanceIndex, r.CenterX, r.CenterY);
            foreach (var r in n.Locations) r.InstanceIndex = Map(r.InstanceIndex, r.X, r.Y);
            foreach (var r in n.OcrChars) r.InstanceIndex = Map(r.InstanceIndex, r.X, r.Y);
            foreach (var r in n.InstanceClasses) r.InstanceIndex = Map(r.InstanceIndex, 0, 0);
        }
    }

    public static JudgmentNodeResult BuildNode(OpenProjectState project, FlowNodeRecord node, string imageId, JudgmentImage image)
    {
        var result = new JudgmentNodeResult
        {
            NodeId = node.Id,
            DisplayName = node.DisplayName,
            TypeId = node.TypeId,
            IsLocateTarget = FlowNodeRoles.IsLocateTarget(project.RootPath, project.Flow, node)
        };

        try
        {
            switch (node.TypeId)
            {
                case "segment":
                    FillSegmentation(project, node, imageId, image, result);
                    break;
                case "unsuper-segment":
                case "el-unsuper-segment":
                    FillUnsuperSeg(project, node, imageId, image, result);
                    break;
                case "detection":
                    FillDetection(project, node, imageId, image, result);
                    break;
                case "vlm-detection":
                    FillVlm(project, node, imageId, image, result);
                    break;
                case "location":
                    FillLocation(project, node, imageId, result);
                    break;
                case "assembly-check":
                    FillAssembly(project, node, imageId, result);
                    break;
                case "geometry-match":
                    FillGeometry(project, node, imageId, result);
                    break;
                case "ocr":
                case "el-ocr":
                    FillOcr(project, node, imageId, result);
                    break;
                case "classify":
                    FillClassify(project, node, imageId, result);
                    break;
                case "unsuper-classify":
                case "el-classify":
                case "el-unsuper-classify":
                case "el-anomaly-classify":
                    FillUnsuperClassify(project, node, imageId, result);
                    break;
                case "el-assembly-check":
                    FillElAssembly(project, node, imageId, result);
                    break;
                case "region-calc":
                case "blob-analysis":
                case "custom-region":
                    FillVisionRegions(project, node, imageId, result);
                    break;
                case "measurement":
                    FillMeasurement(project, node, imageId, result);
                    break;
                case "barcode":
                    FillBarcode(project, node, imageId, result);
                    break;
                case "image-preprocess":
                case "camera-calibration":
                    FillVisionImageTool(project, node, imageId, result);
                    break;
                default:
                    result.SourceNote = "此節點沒有可匯總的檢出結果。";
                    break;
            }
        }
        catch (Exception ex)
        {
            result.SourceNote = "讀取節點結果失敗：" + ex.Message;
        }

        foreach (var region in result.Regions)
            JudgmentImageMath.FillRegionStats(image, region);

        result.ClassNames = result.Regions.Select(r => r.ClassName)
            .Concat(result.Locations.Select(l => l.ClassName))
            .Concat(result.ClassResult is null ? [] : [result.ClassResult.ClassName])
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return result;
    }

    private static void FillSegmentation(OpenProjectState project, FlowNodeRecord node, string imageId, JudgmentImage image, JudgmentNodeResult result)
    {
        var training = new SegmentationTrainingService();
        LabelPalette? palette = null;
        try { palette = new SegmentationService().LoadOrCreate(project, node.Id).Palette; } catch { /* 尚無調色盤 */ }

        var pred = training.TryLoadPrediction(project.RootPath, node.Id, imageId);
        if (pred is not null)
        {
            var infer = training.LoadThresholdsOrDefault(project.RootPath, node.Id);
            var each = InstancePredictionStore.TryApplyEach(training, project.RootPath, node.Id, imageId, infer, image.GrayPixels);
            var tagged = each is not null
                ? each.SelectMany((e, i) => e.Regions.Select(r => (r, i))).ToList()
                : SegmentationThresholdEngine.Apply(pred, infer, image.GrayPixels).Regions.Select(r => (r, i: -1)).ToList();
            var effectivePalette = palette ?? LabelPaletteService.CreateDefault();
            foreach (var (region, slot) in tagged)
            {
                var clsName = effectivePalette.Classes.FirstOrDefault(c => c.Id == region.ClassId)?.Name ?? $"類別{region.ClassId}";
                result.Regions.Add(new JudgmentRegion
                {
                    InstanceIndex = slot,
                    NodeId = node.Id,
                    ClassName = clsName,
                    Area = region.Area,
                    LongSide = region.LongSide,
                    ShortSide = region.ShortSide,
                    Score = region.Score,
                    X = region.MinX,
                    Y = region.MinY,
                    Width = Math.Max(1, region.MaxX - region.MinX + 1),
                    Height = Math.Max(1, region.MaxY - region.MinY + 1),
                    CenterX = (region.MinX + region.MaxX) * 0.5,
                    CenterY = (region.MinY + region.MaxY) * 0.5,
                    PixelIndices = region.PixelIndices.ToList()
                });
            }
            result.SourceNote = "使用分割推理快取（已套用分割閾值與調色盤）。";
            return;
        }

        var labels = new SegmentationService();
        try
        {
            var doc = labels.LoadOrCreate(project, node.Id);
            int w = Math.Max(1, image.Width);
            int h = Math.Max(1, image.Height);
            var canvas = labels.LoadCanvas(project.RootPath, node.Id, imageId, "full", w, h);
            ExtractMaskRegions(canvas.Defect, w, h, imageId, node.Id, result, "分割標注", doc.Palette);
            result.SourceNote = canvas.HasAnyDefect() ? "尚無推理快取，暫用分割標注。" : "尚無分割推理或標注結果。";
        }
        catch
        {
            result.SourceNote = "尚無分割推理或標注結果。";
        }
    }

    private static List<ModuleViewTarget> ResolveViews(OpenProjectState project, string nodeId, string imageId)
    {
        if (DynamicCropResolver.FindActive(project, nodeId) is { } dc)
            return DynamicCropResolver.ResolveCached(project, dc.Id, dc.Doc, imageId, 0, 0).Views
                .Select((v, i) => new ModuleViewTarget { ViewId = v.ViewId, DisplayText = v.ViewId, View = v, InstanceSlot = i }).ToList();
        var vc = new ViewConverterService();
        return UpstreamViewResolver.ResolveExecutionTargets(
            project.Flow, nodeId, imageId, vcId => vc.PeekOrDefault(project.RootPath, vcId));
    }

    private static void FillUnsuperSeg(OpenProjectState project, FlowNodeRecord node, string imageId, JudgmentImage image, JudgmentNodeResult result)
    {
        var path = Path.Combine(project.RootPath, StudioFormat.ModelsFolderName, node.Id, StudioFormat.PredictionsFolderName,
            imageId + StudioFormat.UnsuperSegPredictionSuffix);
        if (File.Exists(path))
        {
            var cache = JsonFileStore.Read<UnsupervisedScoreCache>(path, "非監督分割得分快取");
            var infer = new UnsupervisedSegTrainingService().LoadInferOrDefault(project.RootPath, node.Id);
            var post = UnsupervisedSegPostProcess.Apply(cache.Scores, cache.Width, cache.Height, infer);
            foreach (var region in post.Regions)
            {
                result.Regions.Add(new JudgmentRegion
                {
                    NodeId = node.Id,
                    ClassName = "缺陷",
                    Area = region.Area,
                    LongSide = region.LongSide,
                    ShortSide = region.ShortSide,
                    Score = region.Score,
                    X = region.MinX,
                    Y = region.MinY,
                    Width = Math.Max(1, region.MaxX - region.MinX + 1),
                    Height = Math.Max(1, region.MaxY - region.MinY + 1),
                    CenterX = (region.MinX + region.MaxX) * 0.5,
                    CenterY = (region.MinY + region.MaxY) * 0.5,
                    PixelIndices = region.PixelIndices?.ToList() ?? []
                });
            }

            result.SourceNote = "使用非監督分割推理快取。";
            return;
        }

        result.SourceNote = "尚無非監督分割推理結果。";
        _ = image;
    }

    private static void FillDetection(OpenProjectState project, FlowNodeRecord node, string imageId, JudgmentImage image, JudgmentNodeResult result)
    {
        var training = new DetectionTrainingService();
        DetectionPalette? palette = null;
        try { palette = new DetectionService().LoadOrCreate(project, node.Id).Palette; } catch { /* 尚無調色盤 */ }

        var infer = training.LoadThresholdsOrDefault(project.RootPath, node.Id);
        var targets = ResolveViews(project, node.Id, imageId);
        bool anyCache = false;

        foreach (var target in targets)
        {
            var cacheId = targets.Count == 1 ? imageId : UpstreamViewResolver.MakeSampleId(imageId, target.ViewId);
            var pred = training.TryLoadPrediction(project.RootPath, node.Id, cacheId);
            if (pred is null)
                continue;
            anyCache = true;
            foreach (var box in DetectionNmsEngine.Apply(pred.RawBoxes, infer))
            {
                var mapped = ViewImageCropper.MapBoxToOriginal(target.View, box.X, box.Y, box.Width, box.Height);
                var name = palette?.Classes.FirstOrDefault(c => c.Id == box.ClassId)?.Name ?? $"類別{box.ClassId}";
                result.Regions.Add(new JudgmentRegion
                { InstanceIndex = target.InstanceSlot,
                    NodeId = node.Id,
                    ClassName = name,
                    X = mapped.X,
                    Y = mapped.Y,
                    Width = mapped.Width,
                    Height = mapped.Height,
                    Area = Math.Max(0, mapped.Width) * Math.Max(0, mapped.Height),
                    LongSide = Math.Max(mapped.Width, mapped.Height),
                    ShortSide = Math.Min(mapped.Width, mapped.Height),
                    CenterX = mapped.X + mapped.Width * 0.5,
                    CenterY = mapped.Y + mapped.Height * 0.5,
                    Score = box.Score
                });
            }
        }

        if (anyCache)
        {
            result.SourceNote = targets.Any(t => t.View is not null)
                ? $"使用檢測推理快取（已套用 {targets.Count} 個視圖並映回原圖）。"
                : "使用檢測推理快取。";
            return;
        }

        try
        {
            var loaded = new DetectionService().LoadBoxes(project.RootPath, node.Id, imageId, "full");
            foreach (var box in loaded)
            {
                var name = palette?.Classes.FirstOrDefault(c => c.Id == box.ClassId)?.Name ?? $"類別{box.ClassId}";
                result.Regions.Add(new JudgmentRegion
                {
                    NodeId = node.Id,
                    ClassName = name,
                    X = box.X,
                    Y = box.Y,
                    Width = box.Width,
                    Height = box.Height,
                    Area = box.Area,
                    LongSide = box.LongSide,
                    ShortSide = box.ShortSide,
                    CenterX = box.CenterX,
                    CenterY = box.CenterY,
                    Score = box.Score
                });
            }
            result.SourceNote = "尚無推理快取，暫用檢測標注。";
        }
        catch
        {
            result.SourceNote = "尚無檢測推理或標注結果。";
        }
    }

    private static void FillVlm(OpenProjectState project, FlowNodeRecord node, string imageId, JudgmentImage image, JudgmentNodeResult result)
    {
        var training = new VlmTrainingService();
        VlmPalette? palette = null;
        try { palette = new VlmDetectionService().LoadOrCreate(project, node.Id).Palette; } catch { /* 尚無調色盤 */ }

        var infer = training.LoadThresholdsOrDefault(project.RootPath, node.Id);
        var targets = ResolveViews(project, node.Id, imageId);
        bool anyCache = false;
        string? lastError = null;

        foreach (var target in targets)
        {
            var cacheId = targets.Count == 1 ? imageId : UpstreamViewResolver.MakeSampleId(imageId, target.ViewId);
            var pred = training.TryLoadPrediction(project.RootPath, node.Id, cacheId);
            if (pred is null)
                continue;
            anyCache = true;
            if (!string.IsNullOrWhiteSpace(pred.Error))
                lastError = pred.Error;
            foreach (var box in VlmFilterEngine.Apply(pred.RawBoxes, infer))
            {
                var mapped = ViewImageCropper.MapBoxToOriginal(target.View, box.X, box.Y, box.Width, box.Height);
                var name = !string.IsNullOrWhiteSpace(box.ClassName)
                    ? box.ClassName
                    : palette?.Classes.FirstOrDefault(c => c.Id == box.ClassId)?.Name ?? $"類別{box.ClassId}";
                result.Regions.Add(new JudgmentRegion
                { InstanceIndex = target.InstanceSlot,
                    NodeId = node.Id,
                    ClassName = name,
                    X = mapped.X,
                    Y = mapped.Y,
                    Width = mapped.Width,
                    Height = mapped.Height,
                    Area = Math.Max(0, mapped.Width) * Math.Max(0, mapped.Height),
                    LongSide = Math.Max(mapped.Width, mapped.Height),
                    ShortSide = Math.Min(mapped.Width, mapped.Height),
                    CenterX = mapped.X + mapped.Width * 0.5,
                    CenterY = mapped.Y + mapped.Height * 0.5,
                    Score = box.Score
                });
            }
        }

        if (anyCache)
        {
            result.SourceNote = !string.IsNullOrWhiteSpace(lastError)
                ? "VLM 檢測推理失敗：" + lastError
                : targets.Any(t => t.View is not null)
                    ? $"使用 VLM 檢測推理快取（過濾後，已套用 {targets.Count} 個視圖並映回原圖）。"
                    : "使用 VLM 檢測推理快取（過濾後）。";
            return;
        }

        try
        {
            var boxes = new VlmDetectionService().LoadBoxes(project.RootPath, node.Id, imageId, "full");
            foreach (var box in boxes)
            {
                var name = !string.IsNullOrWhiteSpace(box.ClassName)
                    ? box.ClassName
                    : palette?.Classes.FirstOrDefault(c => c.Id == box.ClassId)?.Name ?? $"類別{box.ClassId}";
                result.Regions.Add(new JudgmentRegion
                {
                    NodeId = node.Id,
                    ClassName = name,
                    X = box.X,
                    Y = box.Y,
                    Width = box.Width,
                    Height = box.Height,
                    Area = box.Area,
                    LongSide = box.LongSide,
                    ShortSide = box.ShortSide,
                    CenterX = box.CenterX,
                    CenterY = box.CenterY,
                    Score = box.Score
                });
            }
            result.SourceNote = "尚無推理快取，暫用 VLM 檢測標注。";
        }
        catch
        {
            result.SourceNote = "尚無 VLM 檢測推理或標注結果。";
        }
    }

    private static void FillLocation(OpenProjectState project, FlowNodeRecord node, string imageId, JudgmentNodeResult result)
    {
        try
        {
            var doc = new LocationService().LoadOrCreate(project, node.Id);
            var training = new LocationTrainingService();
            var targets = ResolveViews(project, node.Id, imageId);
            bool anyCache = false;
            foreach (var target in targets)
            {
                var cacheId = targets.Count == 1 ? imageId : UpstreamViewResolver.MakeSampleId(imageId, target.ViewId);
                var cache = training.TryLoadPrediction(project.RootPath, node.Id, cacheId);
                if (cache is null)
                    continue;
                anyCache = true;
                foreach (var pt in cache.RawPoints)
                {
                    var mapped = ViewImageCropper.MapPointToOriginal(target.View, pt.X, pt.Y);
                    var name = doc.Palette.Classes.FirstOrDefault(c => c.Id == pt.ClassId)?.Name ?? $"類別{pt.ClassId}";
                    result.Locations.Add(new JudgmentLocation
                    { InstanceIndex = target.InstanceSlot,
                        NodeId = node.Id,
                        ClassName = name,
                        X = mapped.X,
                        Y = mapped.Y,
                        AngleDeg = pt.AngleDeg + (target.View?.AngleDeg ?? 0),
                        Score = pt.Score,
                        Width = pt.Width,
                        Height = pt.Height
                    });
                }
            }

            if (anyCache)
            {
                result.SourceNote = targets.Any(t => t.View is not null)
                    ? $"使用定位推理快取（已套用 {targets.Count} 個視圖並映回原圖）。"
                    : "使用定位推理快取。";
                return;
            }

            AddLocationPoints(result, node.Id, doc.Palette, doc.Images, imageId);
            result.SourceNote = result.Locations.Count > 0 ? "使用定位標注或結果。" : "尚無定位點。";
        }
        catch
        {
            result.SourceNote = "尚無定位結果。";
        }
    }

    private static void FillAssembly(OpenProjectState project, FlowNodeRecord node, string imageId, JudgmentNodeResult result)
    {
        try
        {
            var doc = new AssemblyCheckService().LoadOrCreate(project, node.Id);
            AddLocationPoints(result, node.Id, doc.Palette, doc.Images, imageId);
            result.SourceNote = result.Locations.Count > 0 ? "使用裝配檢查標注或結果。" : "尚無裝配檢查點。";
        }
        catch
        {
            result.SourceNote = "尚無裝配檢查結果。";
        }
    }

    private static void FillElAssembly(OpenProjectState project, FlowNodeRecord node, string imageId, JudgmentNodeResult result)
    {
        try
        {
            var doc = new AssemblyCheckService().LoadOrCreateEl(project, node.Id);
            if (doc.Images.TryGetValue(imageId, out var rec))
            {
                foreach (var box in rec.Boxes)
                {
                    var name = doc.Rules.FirstOrDefault(r => r.ClassId == box.ClassId)?.Name ?? $"類別{box.ClassId}";
                    result.Locations.Add(new JudgmentLocation
                    {
                        NodeId = node.Id,
                        ClassName = name,
                        X = box.X + box.Width * 0.5,
                        Y = box.Y + box.Height * 0.5,
                        Width = box.Width,
                        Height = box.Height,
                        Score = box.Score
                    });
                }
            }

            result.SourceNote = result.Locations.Count > 0 ? "使用 EL 裝配標注。" : "尚無 EL 裝配結果。";
        }
        catch
        {
            result.SourceNote = "尚無 EL 裝配結果。";
        }
    }

    private static void AddLocationPoints(
        JudgmentNodeResult result,
        string nodeId,
        LocationPalette palette,
        Dictionary<string, LocationImageRecord> images,
        string imageId)
    {
        if (!images.TryGetValue(imageId, out var image))
            return;
        var view = image.Views.TryGetValue("full", out var full) ? full : image.Views.Values.FirstOrDefault();
        if (view is null)
            return;
        foreach (var pt in view.Points)
        {
            var name = palette.Classes.FirstOrDefault(c => c.Id == pt.ClassId)?.Name ?? $"類別{pt.ClassId}";
            result.Locations.Add(new JudgmentLocation
            {
                NodeId = nodeId,
                ClassName = name,
                X = pt.X,
                Y = pt.Y,
                AngleDeg = pt.AngleDeg,
                Score = pt.Score,
                Width = pt.Width,
                Height = pt.Height
            });
        }
    }

    private static void FillGeometry(OpenProjectState project, FlowNodeRecord node, string imageId, JudgmentNodeResult result)
    {
        try
        {
            var doc = new GeometricMatchService().LoadOrCreate(project, node.Id);
            if (doc.LastResults.TryGetValue(imageId, out var hits))
            {
                foreach (var hit in hits)
                {
                    var name = doc.Templates.FirstOrDefault(t => t.ClassId == hit.ClassId)?.Name ?? $"類別{hit.ClassId}";
                    result.Locations.Add(new JudgmentLocation
                    {
                        NodeId = node.Id,
                        ClassName = name,
                        X = hit.X,
                        Y = hit.Y,
                        AngleDeg = hit.AngleDeg,
                        Scale = hit.Scale,
                        Score = hit.Score
                    });
                }
            }

            result.SourceNote = result.Locations.Count > 0 ? "使用幾何匹配結果。" : "尚無幾何匹配結果。";
        }
        catch
        {
            result.SourceNote = "尚無幾何匹配結果。";
        }
    }

    private static void FillOcr(OpenProjectState project, FlowNodeRecord node, string imageId, JudgmentNodeResult result)
    {
        try
        {
            var boxes = new OcrService().LoadBoxes(project.RootPath, node.Id, imageId, "full");
            foreach (var box in boxes)
            {
                result.OcrChars.Add(new JudgmentOcrChar
                {
                    NodeId = node.Id,
                    Text = box.Text,
                    ClassName = box.Text,
                    X = box.X,
                    Y = box.Y,
                    Width = box.Width,
                    Height = box.Height,
                    AngleDeg = box.AngleDeg,
                    Score = box.Score
                });
            }

            if (result.OcrChars.Count > 0)
                result.OcrStrings.Add(string.Concat(result.OcrChars.Select(c => c.Text)));
            result.SourceNote = result.OcrChars.Count > 0 ? "使用 OCR 標注或結果。" : "尚無 OCR 結果。";
        }
        catch
        {
            result.SourceNote = "尚無 OCR 結果。";
        }
    }

    private static void FillClassify(OpenProjectState project, FlowNodeRecord node, string imageId, JudgmentNodeResult result)
    {
        var training = new ClassificationTrainingService();
        var targets = ResolveViews(project, node.Id, imageId);
        ClassificationPalette? palette = null;
        try { palette = new ClassificationService().LoadOrCreate(project, node.Id).Palette; } catch { /* 尚無分類調色盤 */ }

        var preds = new List<(string Name, double Score)>();
        foreach (var target in targets)
        {
            var cacheId = targets.Count == 1 ? imageId : UpstreamViewResolver.MakeSampleId(imageId, target.ViewId);
            var pred = training.TryLoadPrediction(project.RootPath, node.Id, cacheId);
            if (pred is null)
                continue;
            var clsName = palette?.Classes.FirstOrDefault(c => c.Id == pred.PredictedClassId)?.Name ?? $"類別{pred.PredictedClassId}";
            preds.Add((clsName, pred.Confidence));
            if (target.InstanceSlot >= 0)
                result.InstanceClasses.Add(new JudgmentClassResult { NodeId = node.Id, ClassName = clsName, Judgment = clsName, Score = pred.Confidence, InstanceIndex = target.InstanceSlot });
        }

        string name = "";
        double score = 0;
        if (preds.Count > 0)
        {
            var ng = preds.Where(p => p.Name.StartsWith("NG", StringComparison.OrdinalIgnoreCase) || p.Name.Contains("不良", StringComparison.Ordinal))
                          .OrderByDescending(p => p.Score)
                          .FirstOrDefault();
            var chosen = !string.IsNullOrEmpty(ng.Name) ? ng : preds.OrderByDescending(p => p.Score).First();
            name = chosen.Name;
            score = chosen.Score;
            result.SourceNote = targets.Any(t => t.View is not null)
                ? $"使用分類推理快取（已匯總 {preds.Count} 個視圖）。"
                : "使用分類推理快取。";
        }
        else
        {
            try
            {
                var doc = new ClassificationService().LoadOrCreate(project, node.Id);
                if (doc.Images.TryGetValue(imageId, out var rec))
                {
                    name = doc.Palette.Classes.FirstOrDefault(c => c.Id == rec.ClassId)?.Name ?? "";
                    score = rec.Status == ClassificationImageStatus.Unlabeled ? 0 : 1;
                }
            }
            catch { /* 尚無分類資料 */ }

            result.SourceNote = string.IsNullOrWhiteSpace(name) ? "尚無分類推理或標注結果。" : "尚無推理快取，暫用分類標注。";
        }

        result.ClassResult = new JudgmentClassResult
        {
            NodeId = node.Id,
            ClassName = name,
            Score = score,
            Judgment = name
        };
    }

    private static void FillUnsuperClassify(OpenProjectState project, FlowNodeRecord node, string imageId, JudgmentNodeResult result)
    {
        var targets = ResolveViews(project, node.Id, imageId);
        var preds = new List<UnsupervisedClsPrediction>();
        foreach (var target in targets)
        {
            var cacheId = targets.Count == 1 ? imageId : UpstreamViewResolver.MakeSampleId(imageId, target.ViewId);
            var path = Path.Combine(project.RootPath, StudioFormat.ModelsFolderName, node.Id, StudioFormat.PredictionsFolderName,
                cacheId + StudioFormat.UnsuperClsPredictionSuffix);
            if (File.Exists(path))
            {
                var one = JsonFileStore.Read<UnsupervisedClsPrediction>(path, "非監督分類推理");
                preds.Add(one);
                if (target.InstanceSlot >= 0)
                    result.InstanceClasses.Add(new JudgmentClassResult { NodeId = node.Id, ClassName = one.Judgment, Judgment = one.Judgment, Score = one.Score, InstanceIndex = target.InstanceSlot });
            }
        }

        if (preds.Count > 0)
        {
            var chosen = preds.Where(p => string.Equals(p.Judgment, "NG", StringComparison.OrdinalIgnoreCase))
                              .OrderByDescending(p => p.Score)
                              .FirstOrDefault()
                         ?? preds.OrderByDescending(p => p.Score).First();
            result.ClassResult = new JudgmentClassResult
            {
                NodeId = node.Id,
                ClassName = chosen.Judgment,
                Score = chosen.Score,
                Judgment = chosen.Judgment
            };
            result.SourceNote = targets.Any(t => t.View is not null)
                ? $"使用非監督／EL 分類推理快取（已匯總 {preds.Count} 個視圖）。"
                : "使用非監督／EL 分類推理快取。";
            return;
        }

        result.ClassResult = new JudgmentClassResult { NodeId = node.Id, ClassName = "", Judgment = "" };
        result.SourceNote = "尚無非監督／EL 分類推理結果。";
    }

    private static void FillVisionRegions(OpenProjectState project, FlowNodeRecord node, string imageId, JudgmentNodeResult result)
    {
        var loaded = new VisionToolService().TryLoadResult(project.RootPath, node.Id, imageId);
        if (loaded is null)
        {
            result.SourceNote = "尚無區域計算／斑點／自訂區域結果。";
            return;
        }

        foreach (var region in loaded.Regions)
            result.Regions.Add(ToJudgmentRegion(node.Id, region));
        result.SourceNote = loaded.Regions.Count > 0 ? "使用傳統視覺區域結果。" : "傳統視覺工具沒有輸出區域。";
    }

    private static void FillMeasurement(OpenProjectState project, FlowNodeRecord node, string imageId, JudgmentNodeResult result)
    {
        var loaded = new VisionToolService().TryLoadResult(project.RootPath, node.Id, imageId);
        if (loaded is null)
        {
            result.SourceNote = "尚無測量結果。";
            return;
        }

        foreach (var item in loaded.Measurements)
        {
            result.Regions.Add(new JudgmentRegion
            {
                NodeId = node.Id,
                ClassName = item.Name,
                Area = item.Value,
                LongSide = item.Value,
                ShortSide = item.Radius > 0 ? item.Radius : item.Value,
                AngleDeg = item.AngleDeg,
                Score = item.Success ? 1 : 0,
                X = item.X,
                Y = item.Y,
                Width = Math.Max(1, Math.Abs(item.X2 - item.X)),
                Height = Math.Max(1, Math.Abs(item.Y2 - item.Y)),
                CenterX = item.X,
                CenterY = item.Y
            });
        }

        result.ClassResult = new JudgmentClassResult
        {
            NodeId = node.Id,
            ClassName = loaded.Judgment,
            Judgment = loaded.Judgment,
            Score = loaded.Success ? 1 : 0
        };
        result.SourceNote = "使用測量結果。";
    }

    private static void FillBarcode(OpenProjectState project, FlowNodeRecord node, string imageId, JudgmentNodeResult result)
    {
        var loaded = new VisionToolService().TryLoadResult(project.RootPath, node.Id, imageId);
        if (loaded is null)
        {
            result.SourceNote = "尚無讀碼結果。";
            return;
        }

        foreach (var hit in loaded.Barcodes)
        {
            double x = hit.Points.Count > 0 ? hit.Points.Min(p => p.X) : 0;
            double y = hit.Points.Count > 0 ? hit.Points.Min(p => p.Y) : 0;
            result.OcrChars.Add(new JudgmentOcrChar
            {
                NodeId = node.Id,
                Text = hit.Text,
                ClassName = hit.Format,
                X = x,
                Y = y,
                AngleDeg = hit.AngleDeg,
                Score = 1
            });
            result.OcrStrings.Add(hit.Text);
        }

        result.SourceNote = loaded.Barcodes.Count > 0 ? "使用讀碼結果。" : "讀碼沒有輸出內容。";
    }

    private static void FillVisionImageTool(OpenProjectState project, FlowNodeRecord node, string imageId, JudgmentNodeResult result)
    {
        var loaded = new VisionToolService().TryLoadResult(project.RootPath, node.Id, imageId);
        result.SourceNote = loaded is null
            ? "尚無預處理或標定輸出影像。"
            : loaded.Message;
    }

    private static JudgmentRegion ToJudgmentRegion(string nodeId, VisionRegion region) => new()
    {
        NodeId = nodeId,
        ClassName = region.ClassName,
        Area = region.Area,
        LongSide = region.LongSide,
        ShortSide = region.ShortSide,
        AngleDeg = region.AngleDeg,
        Score = region.Score,
        X = region.MinX,
        Y = region.MinY,
        Width = region.Width,
        Height = region.Height,
        CenterX = region.CentroidX,
        CenterY = region.CentroidY,
        MeanGray = region.MeanGray
    };

    private static ushort[] ProbabilityToMask(ProbabilityMap map)
    {
        var mask = new ushort[map.Width * map.Height];
        int classes = Math.Max(1, map.NumClasses);
        for (int y = 0; y < map.Height; y++)
        {
            for (int x = 0; x < map.Width; x++)
            {
                int best = 0;
                float bestScore = map.At(0, x, y);
                for (int c = 1; c < classes; c++)
                {
                    float s = map.At(c, x, y);
                    if (s > bestScore)
                    {
                        bestScore = s;
                        best = c;
                    }
                }

                mask[y * map.Width + x] = (ushort)best;
            }
        }

        return mask;
    }

    private static void ExtractMaskRegions(
        ushort[] mask,
        int width,
        int height,
        string imageId,
        string nodeId,
        JudgmentNodeResult result,
        string source,
        LabelPalette? palette = null)
    {
        var canvas = new MaskCanvas(width, height);
        Array.Copy(mask, canvas.Defect, Math.Min(mask.Length, canvas.Defect.Length));
        palette ??= LabelPaletteService.CreateDefault();
        foreach (var comp in ConnectedComponentEngine.Extract(canvas, imageId, "full", palette, includeFocus: false, includeIgnore: false))
        {
            result.Regions.Add(new JudgmentRegion
            {
                NodeId = nodeId,
                ClassName = comp.ClassName,
                Area = comp.Area,
                LongSide = Math.Max(comp.Width, comp.Height),
                ShortSide = Math.Min(comp.Width, comp.Height),
                AngleDeg = comp.AngleDeg,
                Score = 1,
                X = comp.X,
                Y = comp.Y,
                Width = comp.Width,
                Height = comp.Height,
                CenterX = comp.CenterX,
                CenterY = comp.CenterY
            });
        }

        _ = source;
    }
}
