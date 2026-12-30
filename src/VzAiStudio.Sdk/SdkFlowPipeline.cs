
using System.Diagnostics;
using System.Text.Json;
using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.AssemblyCheck;
using VzAiStudio.Core.Classification;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Tooling;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Core.VlmDetection;

namespace VzAiStudio.Sdk;

/// <summary>依流程拓撲順序執行各節點，並把真實結果轉成 SDK DTO。無權重或無引擎時誠實略過。</summary>
internal sealed class SdkFlowPipeline
{
    private readonly NativeSegmentationBridge _native = new();
    private readonly SegmentationTrainingService _segment;
    private readonly DetectionTrainingService _detection;
    private readonly ClassificationTrainingService _classify;
    private readonly LocationTrainingService _location = new();
    private readonly OcrTrainingService _ocr = new();
    private readonly UnsupervisedSegTrainingService _unsuperSeg = new();
    private readonly UnsupervisedClsTrainingService _unsuperCls = new();
    private readonly VlmTrainingService _vlm;
    private readonly GeometricMatchService _geom = new();
    private readonly AssemblyCheckService _assembly = new();
    private readonly OcrService _ocrLabels = new();
    private readonly ElLightweightService _el = new();
    private readonly VisionToolService _vision = new();
    private readonly JudgmentService _judgment = new();
    private readonly JudgmentScriptEngine _scripts = new();
    private readonly ViewConverterService _viewConverters = new();

    public SdkFlowPipeline()
    {
        _segment = new SegmentationTrainingService(native: _native);
        _detection = new DetectionTrainingService(_native);
        _classify = new ClassificationTrainingService(_native);
        _vlm = new VlmTrainingService(_native);
    }

    public NativeSegmentationBridge Native => _native;

    // 本次 Run 是否寫入分割 predictions 磁碟快取。
    private bool _writeProbCache;

    public List<VzNodeResult> Run(
        OpenProjectState project,
        VzImageInput image,
        string imageId,
        ComputeDeviceMode deviceMode,
        int cpuThreads,
        CancellationToken cancellationToken,
        bool writeProbCache = false)
    {
        // writeProbCache：SDK 屬產線／二次開發推論，分割預設不寫入 predictions 磁碟快取（結果保留在記憶體）；傳 true 可維持舊行為。
        _writeProbCache = writeProbCache;
        var sort = FlowGraph.TopologicalSort(project.Flow);
        if (!sort.Success)
            throw new InvalidOperationException(sort.Message);

        var results = new List<VzNodeResult>();
        RgbImageBuffer current = image.Buffer;
        byte[] rgb = image.Rgb;

        foreach (var nodeId in sort.Order)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var node = FlowGraph.FindNode(project.Flow, nodeId);
            if (node is null)
                continue;

            var sw = Stopwatch.StartNew();
            VzNodeResult result;
            try
            {
                result = ExecuteNode(project, node, imageId, current, rgb, image.Channels, deviceMode, cpuThreads, cancellationToken);
                // 定位目標節點：找到個體才通過。
                if (result.Status == VzNodeStatus.Completed && FlowNodeRoles.IsLocateTarget(project.RootPath, project.Flow, node))
                    result.NodeJudgment = result.Regions.Count + result.Boxes.Count > 0 ? "OK" : "NG";
                if (node.TypeId is ToolRegistry.ImagePreprocessTypeId or ToolRegistry.CameraCalibrationTypeId)
                {
                    var cached = _vision.TryLoadCache(project.RootPath, node.Id, imageId);
                    if (cached is not null)
                    {
                        current = cached;
                        rgb = cached.Rgb;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                result = Base(node, VzNodeStatus.Failed, "節點執行失敗：" + ex.Message);
            }

            sw.Stop();
            result.ElapsedMs = sw.Elapsed.TotalMilliseconds;
            results.Add(result);
        }

        return results;
    }

    public VzJudgmentResult EvaluateJudgment(OpenProjectState project, VzImageInput image, string imageId, IReadOnlyList<VzNodeResult> nodes)
    {
        var integration = project.Flow.Nodes.LastOrDefault(n =>
            string.Equals(n.TypeId, ToolRegistry.IntegrationTypeId, StringComparison.OrdinalIgnoreCase));
        if (integration is null)
        {
            bool anyNg = nodes.Any(n => string.Equals(n.NodeJudgment, "NG", StringComparison.OrdinalIgnoreCase));
            bool anyOk = nodes.Any(n => string.Equals(n.NodeJudgment, "OK", StringComparison.OrdinalIgnoreCase));
            return new VzJudgmentResult
            {
                Verdict = anyNg ? "NG" : anyOk ? "OK" : "Unknown",
                IsOk = !anyNg && anyOk,
                Reason = anyNg ? "流程沒有綜合判定節點，但有節點判定為 NG。" : anyOk ? "流程沒有綜合判定節點，各節點未出現 NG。" : "流程沒有綜合判定節點，且沒有足夠的節點判定。",
                RuleName = "節點匯總",
                TriggeredNodeIds = nodes.Where(n => n.NodeJudgment is "OK" or "NG").Select(n => n.NodeId).ToList()
            };
        }

        var document = _judgment.LoadOrCreate(project, integration.Id);
        var sample = BuildSample(image, imageId, nodes);
        JudgmentEvaluationResult eval;
        if (document.Mode == JudgmentMode.CSharpScript)
        {
            JudgmentFunctionLibraryDocument? library = null;
            try
            {
                var snapshot = Path.Combine(project.RootPath, StudioFormat.VersionsFolderName, StudioFormat.JudgmentFunctionSnapshotFileName);
                var local = Path.Combine(project.RootPath, StudioFormat.JudgmentFunctionSnapshotFileName);
                var path = File.Exists(local) ? local : snapshot;
                if (File.Exists(path))
                    library = Core.IO.JsonFileStore.Read<JudgmentFunctionLibraryDocument>(path, "判定標準函數庫");
            }
            catch { /* 無函數庫時仍可跑腳本 */ }
            var script = _scripts.CompileAndRun(document.ScriptSource, sample, library);
            eval = new JudgmentEvaluationResult
            {
                Success = script.Success,
                FinalClass = script.Success ? script.FinalClass : "Unknown",
                Message = script.Message,
                ModeUsed = "CSharpScript"
            };
        }
        else
        {
            eval = JudgmentEvaluator.Evaluate(document, sample);
        }

        string verdict = NormalizeVerdict(eval.FinalClass);
        return new VzJudgmentResult
        {
            Verdict = eval.Success ? verdict : "Unknown",
            IsOk = eval.Success && verdict == "OK",
            Reason = string.IsNullOrWhiteSpace(eval.Message) ? $"綜合判定結果為 {eval.FinalClass}。" : eval.Message,
            RuleName = string.IsNullOrWhiteSpace(eval.FinalClass) ? integration.DisplayName : eval.FinalClass,
            TriggeredNodeIds = eval.MatchedConditionIds.Count > 0
                ? eval.MatchedConditionIds
                : document.Participants.Where(p => p.Participates).Select(p => p.NodeId).ToList()
        };
    }

    private VzNodeResult ExecuteNode(
        OpenProjectState project,
        FlowNodeRecord node,
        string imageId,
        RgbImageBuffer image,
        byte[] rgb,
        int channels,
        ComputeDeviceMode deviceMode,
        int cpuThreads,
        CancellationToken cancellationToken)
    {
        if (!node.Enabled)
            return Base(node, VzNodeStatus.Skipped, "節點已停用。");

        return node.TypeId switch
        {
            ToolRegistry.InputTypeId => Base(node, VzNodeStatus.Completed, "輸入節點已提供影像。"),
            ToolRegistry.ViewConverterTypeId => RunViewConverter(project, node, imageId),
            ToolRegistry.IntegrationTypeId => Base(node, VzNodeStatus.Completed, "綜合判定將在全部節點完成後匯總。"),
            "blob-analysis" or "measurement" or "barcode" or "region-calc" or "image-preprocess" or "camera-calibration" or "custom-region"
                => RunVision(project, node, imageId, image),
            "geometry-match" => RunGeometry(project, node, imageId, rgb, image.Width, image.Height),
            "el-classify" => RunElClassify(project, node, rgb, image.Width, image.Height, channels),
            "el-unsuper-classify" => RunElUnsuperCls(project, node, rgb, image.Width, image.Height, channels),
            "el-anomaly-classify" => RunElAnomaly(project, node, rgb, image.Width, image.Height, channels),
            "el-unsuper-segment" => RunElUnsuperSeg(project, node, rgb, image.Width, image.Height, channels),
            "el-ocr" => RunElOcr(project, node, rgb, image.Width, image.Height, channels),
            "el-assembly-check" => RunElAssembly(project, node, rgb, image.Width, image.Height, channels),
            "segment" => RunSegment(project, node, imageId, rgb, image.Width, image.Height, channels, deviceMode, cpuThreads),
            "detection" => RunDetection(project, node, imageId, rgb, image.Width, image.Height, channels, deviceMode, cpuThreads),
            "classify" => RunClassify(project, node, imageId, rgb, image.Width, image.Height, channels, deviceMode, cpuThreads),
            "location" or "assembly-check" => RunLocation(project, node, imageId, rgb, image.Width, image.Height, channels, deviceMode, cpuThreads),
            "ocr" => RunOcr(project, node, imageId, rgb, image.Width, image.Height, channels, deviceMode),
            "unsuper-segment" => RunUnsuperSeg(project, node, imageId, rgb, image.Width, image.Height, channels, deviceMode, cpuThreads),
            "unsuper-classify" => RunUnsuperCls(project, node, imageId, rgb, image.Width, image.Height, channels, deviceMode, cpuThreads),
            "vlm-detection" => RunVlm(project, node, imageId, image, deviceMode, cpuThreads, cancellationToken),
            _ => Base(node, VzNodeStatus.Skipped, $"尚未支援的節點類型：{node.TypeId}")
        };
    }

    private VzNodeResult RunVision(OpenProjectState project, FlowNodeRecord node, string imageId, RgbImageBuffer image)
    {
        var doc = _vision.LoadOrCreate(project, node.Id);
        var executed = _vision.Execute(project, doc, imageId, image);
        var result = Base(node, executed.Success ? VzNodeStatus.Completed : VzNodeStatus.Failed, executed.Message);
        foreach (var region in executed.Regions)
            result.Regions.Add(ToRegion(region));
        foreach (var item in executed.Measurements)
        {
            result.Regions.Add(new VzRegionResult
            {
                ClassName = item.Name,
                X = item.X,
                Y = item.Y,
                Width = Math.Abs(item.X2 - item.X),
                Height = Math.Abs(item.Y2 - item.Y),
                Score = item.Success ? 1 : 0,
                Area = item.Value
            });
        }

        foreach (var code in executed.Barcodes)
        {
            result.Texts.Add(new VzTextResult
            {
                Text = code.Text,
                Format = code.Format,
                X = code.Points.Count > 0 ? code.Points.Min(p => p.X) : 0,
                Y = code.Points.Count > 0 ? code.Points.Min(p => p.Y) : 0,
                Width = code.Points.Count > 0 ? code.Points.Max(p => p.X) - code.Points.Min(p => p.X) : 0,
                Height = code.Points.Count > 0 ? code.Points.Max(p => p.Y) - code.Points.Min(p => p.Y) : 0,
                Score = 1
            });
        }

        result.NodeJudgment = string.IsNullOrWhiteSpace(executed.Judgment)
            ? (executed.Success ? (result.Regions.Count > 0 || result.Texts.Count > 0 ? "NG" : "OK") : "Unknown")
            : NormalizeVerdict(executed.Judgment);
        if (node.TypeId is "image-preprocess" or "camera-calibration" && executed.Success)
            result.NodeJudgment = "OK";
        return result;
    }

    private VzNodeResult RunGeometry(OpenProjectState project, FlowNodeRecord node, string imageId, byte[] rgb, int width, int height)
    {
        var doc = _geom.LoadOrCreate(project, node.Id);
        if (doc.Templates.Count == 0)
            return Base(node, VzNodeStatus.Skipped, "幾何匹配尚未建立模板，已略過且不產生假框。");

        var hits = _geom.Find(doc, rgb, width, height, 3, _native);
        doc.LastResults[imageId] = hits;
        _geom.Save(project.RootPath, doc);
        var result = Base(node, VzNodeStatus.Completed, hits.Count == 0 ? "幾何匹配完成，沒有命中。" : $"幾何匹配完成，命中 {hits.Count} 筆。");
        foreach (var hit in hits)
        {
            result.Boxes.Add(new VzBoxResult
            {
                ClassName = $"類別{hit.ClassId}",
                X = hit.X,
                Y = hit.Y,
                Width = 1,
                Height = 1,
                Score = hit.Score,
                AngleDeg = hit.AngleDeg,
                Scale = hit.Scale
            });
        }

        result.NodeJudgment = hits.Count > 0 ? "OK" : "NG";
        return result;
    }

    private VzNodeResult RunElClassify(OpenProjectState project, FlowNodeRecord node, byte[] rgb, int w, int h, int ch)
    {
        var model = _el.TryLoadModel<ElClassificationModel>(project.RootPath, node.Id, "el-classify-model.json");
        if (model is null)
            return Base(node, VzNodeStatus.Skipped, "EL 分類尚未建模，已略過且不偽造分數。");
        var doc = _el.LoadClassify(project, node.Id);
        var infer = ElClassificationEngine.Infer(model, Sample(rgb, w, h, ch), doc.ScoreThreshold);
        var result = Base(node, VzNodeStatus.Completed, infer.Accepted ? "EL 分類完成。" : "EL 分類分數低於閾值。");
        result.Classifications.Add(new VzClassificationResult { ClassName = infer.ClassName, Score = infer.Score, Judgment = infer.Accepted ? infer.ClassName : "NG" });
        result.NodeJudgment = infer.Accepted ? "OK" : "NG";
        return result;
    }

    private VzNodeResult RunElUnsuperCls(OpenProjectState project, FlowNodeRecord node, byte[] rgb, int w, int h, int ch)
    {
        var model = _el.TryLoadModel<ElUnsupervisedClsModel>(project.RootPath, node.Id, "el-unsuper-cls-model.json");
        if (model is null)
            return Base(node, VzNodeStatus.Skipped, "EL 非監督分類尚未建模，已略過且不偽造分數。");
        var doc = _el.LoadUnsuperCls(project, node.Id);
        var infer = ElUnsupervisedClsEngine.Infer(model, Sample(rgb, w, h, ch), doc.NgThreshold);
        var result = Base(node, VzNodeStatus.Completed, "EL 非監督分類完成。");
        result.Classifications.Add(new VzClassificationResult { ClassName = infer.Judgment, Score = infer.Score, Judgment = infer.Judgment });
        result.NodeJudgment = infer.Judgment;
        return result;
    }

    private VzNodeResult RunElAnomaly(OpenProjectState project, FlowNodeRecord node, byte[] rgb, int w, int h, int ch)
    {
        var model = _el.TryLoadModel<ElAnomalyClsModel>(project.RootPath, node.Id, "el-anomaly-cls-model.json");
        if (model is null)
            return Base(node, VzNodeStatus.Skipped, "EL 異常分類尚未建模，已略過且不偽造分數。");
        var doc = _el.LoadAnomaly(project, node.Id);
        var infer = ElAnomalyClsEngine.Infer(model, Sample(rgb, w, h, ch), doc.Threshold);
        var result = Base(node, VzNodeStatus.Completed, $"EL 異常分類完成。正常得分 {infer.NormalScore:0.000}。");
        result.Classifications.Add(new VzClassificationResult { ClassName = infer.Judgment, Score = infer.Score, Judgment = infer.Judgment });
        result.NodeJudgment = infer.Judgment;
        return result;
    }

    private VzNodeResult RunElUnsuperSeg(OpenProjectState project, FlowNodeRecord node, byte[] rgb, int w, int h, int ch)
    {
        var model = _el.TryLoadModel<ElUnsupervisedSegModel>(project.RootPath, node.Id, "el-unsuper-seg-model.json");
        if (model is null)
            return Base(node, VzNodeStatus.Skipped, "EL 非監督分割尚未建模，已略過且不偽造分數。");
        var doc = _el.LoadUnsuperSeg(project, node.Id);
        var scores = ElUnsupervisedSegEngine.InferScoreMap(model, Sample(rgb, w, h, ch), doc.Config.RegistrationError);
        var post = ElUnsupervisedSegEngine.ApplyThresholds(scores, w, h, doc.Config);
        var result = Base(node, VzNodeStatus.Completed, post.IsNg ? "EL 非監督分割檢出缺陷。" : "EL 非監督分割判定 OK。");
        foreach (var region in post.Regions)
        {
            result.Regions.Add(new VzRegionResult
            {
                ClassName = "缺陷",
                Area = region.Area,
                LongSide = region.LongSide,
                ShortSide = region.ShortSide,
                X = region.MinX,
                Y = region.MinY,
                Width = Math.Max(1, region.MaxX - region.MinX + 1),
                Height = Math.Max(1, region.MaxY - region.MinY + 1),
                Score = region.Score
            });
        }

        result.NodeJudgment = post.IsNg ? "NG" : "OK";
        return result;
    }

    private VzNodeResult RunElOcr(OpenProjectState project, FlowNodeRecord node, byte[] rgb, int w, int h, int ch)
    {
        var model = _ocrLabels.TryLoadElModel(project.RootPath, node.Id);
        if (model is null)
            return Base(node, VzNodeStatus.Skipped, "EL 字元識別尚未建模，已略過且不偽造字串。");
        var doc = _ocrLabels.LoadOrCreateEl(project, node.Id);
        var chars = ElOcrEngine.Infer(model, doc, rgb, w, h, ch);
        var result = Base(node, VzNodeStatus.Completed, chars.Count == 0 ? "EL OCR 完成，沒有字元。" : $"EL OCR 完成，{chars.Count} 個字元。");
        foreach (var c in chars)
        {
            result.Texts.Add(new VzTextResult
            {
                Text = c.Text,
                Format = "EL-OCR",
                X = c.X,
                Y = c.Y,
                Width = c.Width,
                Height = c.Height,
                Score = c.Score
            });
        }

        result.NodeJudgment = chars.Count > 0 ? "OK" : "Unknown";
        return result;
    }

    private VzNodeResult RunElAssembly(OpenProjectState project, FlowNodeRecord node, byte[] rgb, int w, int h, int ch)
    {
        var model = _assembly.TryLoadElModel(project.RootPath, node.Id);
        if (model is null)
            return Base(node, VzNodeStatus.Skipped, "EL 裝配檢查尚未建模，已略過且不偽造框。");
        var doc = _assembly.LoadOrCreateEl(project, node.Id);
        var infer = ElAssemblyEngine.Infer(model, doc, rgb, w, h, ch);
        var result = Base(node, VzNodeStatus.Completed, string.Join("；", infer.Details));
        foreach (var box in infer.Detections)
        {
            result.Boxes.Add(new VzBoxResult
            {
                ClassName = $"類別{box.ClassId}",
                X = box.X,
                Y = box.Y,
                Width = box.Width,
                Height = box.Height,
                Score = box.Score
            });
        }

        result.NodeJudgment = infer.Ok ? "OK" : "NG";
        return result;
    }

    private VzNodeResult RunSegment(OpenProjectState project, FlowNodeRecord node, string imageId, byte[] rgb, int w, int h, int ch, ComputeDeviceMode mode, int threads)
    {
        var infer = _segment.LoadThresholdsOrDefault(project.RootPath, node.Id);
        infer.DeviceMode = mode;
        infer.CpuThreads = threads;
        infer.PreferCuda = mode != ComputeDeviceMode.Cpu;

        var (targets, alignActive, alignNote) = ResolveNodeViewsWithAlignment(project, node, imageId, rgb, w, h);
        if (alignActive && targets.Count == 0)
        {
            var emptyRes = Base(node, VzNodeStatus.Completed, string.IsNullOrWhiteSpace(alignNote) ? "上游定位未偵測到目標（0 筆），回報 OK。" : alignNote);
            emptyRes.NodeJudgment = "OK";
            return emptyRes;
        }

        NativeCallResult call;
        if (!targets.Any(t => t.View is not null))
        {
            call = _segment.InferImage(project, node.Id, imageId, rgb, w, h, ch, infer, writeProbCache: _writeProbCache);
            if (!call.Success)
                return SkipOrFail(node, call.Message);
        }
        else
        {
            var maps = new List<(ViewItem View, ProbabilityMap Map)>();
            foreach (var target in targets)
            {
                if (target.View is null) continue;
                var (cropRgb, cw, chh) = ViewImageCropper.CropRgb(rgb, w, h, ch, target.View);
                var tempId = UpstreamViewResolver.MakeSampleId(imageId, target.ViewId) + "__sdk";
                var stepCall = _segment.InferImage(project, node.Id, tempId, cropRgb, cw, chh, ch, infer, writeProbCache: false);
                if (!stepCall.Success)
                    return SkipOrFail(node, stepCall.Message);
                var map = _segment.TryLoadPrediction(project.RootPath, node.Id, tempId);
                _segment.RemoveMemoryPrediction(project.RootPath, node.Id, tempId);
                if (map is null)
                    return SkipOrFail(node, "分割推理成功但未產生視圖機率圖。");
                maps.Add((target.View, map));
            }

            var merged = ViewPredictionMapper.MapProbabilityMapsToOriginal(maps, w, h);
            if (_writeProbCache)
                { _segment.SavePrediction(project.RootPath, node.Id, imageId, merged);                 VzAiStudio.Core.Viewing.InstancePredictionStore.Clear(project.RootPath, node.Id, imageId); }
            else
                _segment.StoreMemoryPrediction(project.RootPath, node.Id, imageId, merged);
            call = new NativeCallResult { Success = true, Message = $"推理完成，已套用 {maps.Count} 個對齊視圖並反投影回原圖。" };
        }

        var applied = _segment.RecalcFromCache(project.RootPath, node.Id, imageId, infer);
        LabelPalette? segPalette = null;
        try { segPalette = new SegmentationService().LoadOrCreate(project, node.Id).Palette; } catch { /* 尚無分割調色盤 */ }
        var result = Base(node, VzNodeStatus.Completed, call.Message);
        foreach (var region in applied.Regions)
        {
            var segName = segPalette?.Classes.FirstOrDefault(c => c.Id == region.ClassId)?.Name ?? $"類別{region.ClassId}";
            result.Regions.Add(new VzRegionResult
            {
                ClassName = segName,
                Area = region.Area,
                LongSide = region.LongSide,
                ShortSide = region.ShortSide,
                X = region.MinX,
                Y = region.MinY,
                Width = Math.Max(1, region.MaxX - region.MinX + 1),
                Height = Math.Max(1, region.MaxY - region.MinY + 1),
                Score = region.Score
            });
        }

        result.NodeJudgment = result.Regions.Count > 0 ? "NG" : "OK";
        return result;
    }

    private List<ModuleViewTarget> ResolveNodeViews(OpenProjectState project, FlowNodeRecord node, string imageId) =>
        UpstreamViewResolver.ResolveExecutionTargets(
            project.Flow, node.Id, imageId, vcId => _viewConverters.PeekOrDefault(project.RootPath, vcId));

    private (List<ModuleViewTarget> Targets, bool AlignmentActive, string AlignmentNote) ResolveNodeViewsWithAlignment(
        OpenProjectState project, FlowNodeRecord node, string imageId, byte[] rgb, int w, int h)
    {
        var vcId = UpstreamViewResolver.FindUpstreamViewConverter(project.Flow, node.Id);
        if (vcId is not null)
        {
            var vcDoc = _viewConverters.PeekOrDefault(project.RootPath, vcId);
            if (vcDoc.LocationAlign is { Enabled: true })
            {
                var aligned = LocationAlignmentResolver.Resolve(
                    project, vcId, vcDoc, imageId, imageId, new RgbImageBuffer(w, h, rgb),
                    _geom, _location, _native, allowRealtimeUpstreamMatch: true);
                if (aligned.Active)
                {
                    var list = new List<ModuleViewTarget>(aligned.Views.Count);
                    int idx = 1;
                    foreach (var v in aligned.Views)
                    {
                        var (ow, oh) = ViewImageCropper.GetOutputSize(v);
                        list.Add(new ModuleViewTarget
                        {
                            ViewId = v.ViewId,
                            DisplayText = $"對齊視圖 {idx++}（{ow}×{oh}）",
                            View = v,
                            IsFallbackFull = false
                        });
                    }

                    return (list, true, aligned.StatusNote);
                }
            }
        }

        return (ResolveNodeViews(project, node, imageId), false, "");
    }

    private VzNodeResult RunViewConverter(OpenProjectState project, FlowNodeRecord node, string imageId)
    {
        var doc = _viewConverters.PeekOrDefault(project.RootPath, node.Id);
        if (!doc.Applied)
            return Base(node, VzNodeStatus.Completed, "視圖轉換器尚未按「應用」，下游使用整張原圖。");
        var snap = doc.LastApplied.FirstOrDefault(s => string.Equals(s.ImageId, imageId, StringComparison.OrdinalIgnoreCase));
        if (snap is null || snap.Views.Count == 0)
            return Base(node, VzNodeStatus.Completed, "視圖轉換器已套用（此影像無額外視圖，下游使用全圖）。");
        return Base(node, VzNodeStatus.Completed, $"視圖轉換器已套用，提供 {snap.Views.Count} 個視圖。");
    }

    private VzNodeResult RunDetection(OpenProjectState project, FlowNodeRecord node, string imageId, byte[] rgb, int w, int h, int ch, ComputeDeviceMode mode, int threads)
    {
        DetectionInferConfig infer;
        try { infer = _detection.LoadThresholdsOrDefault(project.RootPath, node.Id); }
        catch { infer = new DetectionInferConfig(); }
        infer.DeviceMode = mode;
        infer.CpuThreads = threads;

        DetectionPalette? palette = null;
        try { palette = new DetectionService().LoadOrCreate(project, node.Id).Palette; } catch { /* 尚無檢測調色盤 */ }

        var targets = ResolveNodeViews(project, node, imageId);
        var result = Base(node, VzNodeStatus.Completed, "");
        string lastMsg = "";

        foreach (var target in targets)
        {
            var (cropRgb, cw, chh) = ViewImageCropper.CropRgb(rgb, w, h, ch, target.View);
            var cacheId = targets.Count == 1 ? imageId : UpstreamViewResolver.MakeSampleId(imageId, target.ViewId);
            var call = _detection.InferImage(project, node.Id, cacheId, cropRgb, cw, chh, ch, infer);
            if (!call.Success)
                return SkipOrFail(node, call.Message);
            lastMsg = call.Message;
            var cache = _detection.TryLoadPrediction(project.RootPath, node.Id, cacheId);
            if (cache is null)
                continue;
            var filtered = DetectionNmsEngine.Apply(cache.RawBoxes, infer);
            foreach (var box in filtered)
            {
                var mapped = ViewImageCropper.MapBoxToOriginal(target.View, box.X, box.Y, box.Width, box.Height);
                var name = palette?.Classes.FirstOrDefault(c => c.Id == box.ClassId)?.Name ?? $"類別{box.ClassId}";
                result.Boxes.Add(new VzBoxResult
                {
                    ClassName = name,
                    X = mapped.X,
                    Y = mapped.Y,
                    Width = mapped.Width,
                    Height = mapped.Height,
                    Score = box.Score
                });
            }
        }

        result.ErrorOrNote = targets.Any(t => t.View is not null) ? $"{lastMsg}（已套用 {targets.Count} 個視圖）" : lastMsg;
        result.NodeJudgment = result.Boxes.Count > 0 ? "NG" : "OK";
        return result;
    }

    private VzNodeResult RunClassify(OpenProjectState project, FlowNodeRecord node, string imageId, byte[] rgb, int w, int h, int ch, ComputeDeviceMode mode, int threads)
    {
        var infer = new ClassificationInferConfig { DeviceMode = mode, CpuThreads = threads };
        ClassificationPalette? palette = null;
        try { palette = new ClassificationService().LoadOrCreate(project, node.Id).Palette; } catch { /* 尚無分類調色盤 */ }

        var targets = ResolveNodeViews(project, node, imageId);
        var result = Base(node, VzNodeStatus.Completed, "");
        string lastMsg = "";

        foreach (var target in targets)
        {
            var (cropRgb, cw, chh) = ViewImageCropper.CropRgb(rgb, w, h, ch, target.View);
            var cacheId = targets.Count == 1 ? imageId : UpstreamViewResolver.MakeSampleId(imageId, target.ViewId);
            var call = _classify.InferImage(project, node.Id, cacheId, cropRgb, cw, chh, ch, infer);
            if (!call.Success)
                return SkipOrFail(node, call.Message);
            lastMsg = call.Message;
            var cache = _classify.TryLoadPrediction(project.RootPath, node.Id, cacheId);
            if (cache is not null)
            {
                var name = palette?.Classes.FirstOrDefault(c => c.Id == cache.PredictedClassId)?.Name ?? $"類別{cache.PredictedClassId}";
                result.Classifications.Add(new VzClassificationResult
                {
                    ClassName = name,
                    Score = cache.Confidence,
                    Judgment = name
                });
            }
        }

        result.ErrorOrNote = targets.Any(t => t.View is not null) ? $"{lastMsg}（已套用 {targets.Count} 個視圖）" : lastMsg;
        bool anyNg = result.Classifications.Any(c =>
            c.ClassName.StartsWith("NG", StringComparison.OrdinalIgnoreCase) ||
            c.ClassName.Contains("不良", StringComparison.Ordinal));
        result.NodeJudgment = anyNg ? "NG" : "OK";
        return result;
    }

    private VzNodeResult RunLocation(OpenProjectState project, FlowNodeRecord node, string imageId, byte[] rgb, int w, int h, int ch, ComputeDeviceMode mode, int threads)
    {
        var weights = BestCheckpointStore.ResolveInferWeights(Path.Combine(project.RootPath, StudioFormat.ModelsFolderName, node.Id), StudioFormat.LocationWeightsFileName);
        if (!File.Exists(weights))
            return Base(node, VzNodeStatus.Skipped, "尚未訓練定位／裝配模型，已略過且不產生假點。");

        var targets = ResolveNodeViews(project, node, imageId);
        var result = Base(node, VzNodeStatus.Completed, "");
        string lastMsg = "";

        foreach (var target in targets)
        {
            var (cropRgb, cw, chh) = ViewImageCropper.CropRgb(rgb, w, h, ch, target.View);
            var call = _location.Infer(project.RootPath, node.Id, new LocationTrainConfig(), new LocationInferConfig { DeviceMode = mode, CpuThreads = threads }, cropRgb, cw, chh, ch);
            if (!call.Success)
                return SkipOrFail(node, call.Message);
            lastMsg = call.Message;
            var viewResult = Base(node, VzNodeStatus.Completed, call.Message);
            ParseLocationJson(call.Json, viewResult);
            foreach (var box in viewResult.Boxes)
            {
                var mapped = ViewImageCropper.MapBoxToOriginal(target.View, box.X, box.Y, box.Width, box.Height);
                box.X = mapped.X;
                box.Y = mapped.Y;
                box.Width = mapped.Width;
                box.Height = mapped.Height;
                if (target.View is not null)
                    box.AngleDeg = ViewGeometry.NormalizeAngleDeg(box.AngleDeg + target.View.AngleDeg);
                result.Boxes.Add(box);
            }
        }

        result.ErrorOrNote = targets.Any(t => t.View is not null) ? $"{lastMsg}（已套用 {targets.Count} 個視圖）" : lastMsg;
        if (string.Equals(node.TypeId, "assembly-check", StringComparison.OrdinalIgnoreCase))
        {
            var points = result.Boxes.Select(b =>
            {
                byte classId = 1;
                if (!string.IsNullOrWhiteSpace(b.ClassName) && b.ClassName.StartsWith("類別", StringComparison.Ordinal) &&
                    byte.TryParse(b.ClassName.Substring(2), out var parsed))
                    classId = parsed;
                return new LocationPoint
                {
                    ClassId = classId,
                    X = b.X,
                    Y = b.Y,
                    Width = b.Width,
                    Height = b.Height,
                    AngleDeg = b.AngleDeg,
                    Score = b.Score
                };
            }).ToList();
            var judge = AssemblyInferenceJudge.Judge(_assembly.LoadOrCreate(project, node.Id), points);
            result.NodeJudgment = judge.Ok ? "OK" : "NG";
            result.ErrorOrNote = string.IsNullOrWhiteSpace(result.ErrorOrNote) ? judge.Summary : result.ErrorOrNote + "；" + judge.Summary;
        }
        else
        {
            result.NodeJudgment = result.Boxes.Count > 0 ? "OK" : "NG";
        }
        return result;
    }

    private VzNodeResult RunOcr(OpenProjectState project, FlowNodeRecord node, string imageId, byte[] rgb, int w, int h, int ch, ComputeDeviceMode mode)
    {
        var weights = Path.Combine(project.RootPath, StudioFormat.ModelsFolderName, node.Id, StudioFormat.OcrWeightsFileName);
        if (!File.Exists(weights))
            return Base(node, VzNodeStatus.Skipped, "尚未訓練 OCR 模型，已略過且不偽造字串。");

        var targets = ResolveNodeViews(project, node, imageId);
        var result = Base(node, VzNodeStatus.Completed, "");
        string lastMsg = "";

        foreach (var target in targets)
        {
            var (cropRgb, cw, chh) = ViewImageCropper.CropRgb(rgb, w, h, ch, target.View);
            var call = _ocr.Infer(project.RootPath, node.Id, new OcrTrainConfig(), new OcrInferConfig { DeviceMode = mode }, cropRgb, cw, chh, ch);
            if (!call.Success)
                return SkipOrFail(node, call.Message);
            lastMsg = call.Message;
            var viewResult = Base(node, VzNodeStatus.Completed, call.Message);
            ParseOcrJson(call.Json, viewResult);
            foreach (var txt in viewResult.Texts)
            {
                var mapped = ViewImageCropper.MapBoxToOriginal(target.View, txt.X, txt.Y, txt.Width, txt.Height);
                txt.X = mapped.X;
                txt.Y = mapped.Y;
                txt.Width = mapped.Width;
                txt.Height = mapped.Height;
                result.Texts.Add(txt);
            }
        }

        result.ErrorOrNote = targets.Any(t => t.View is not null) ? $"{lastMsg}（已套用 {targets.Count} 個視圖）" : lastMsg;
        result.NodeJudgment = result.Texts.Count > 0 ? "OK" : "Unknown";
        return result;
    }

    private VzNodeResult RunUnsuperSeg(OpenProjectState project, FlowNodeRecord node, string imageId, byte[] rgb, int w, int h, int ch, ComputeDeviceMode mode, int threads)
    {
        var infer = _unsuperSeg.LoadInferOrDefault(project.RootPath, node.Id);
        infer.DeviceMode = mode;
        infer.CpuThreads = threads;

        var (targets, alignActive, alignNote) = ResolveNodeViewsWithAlignment(project, node, imageId, rgb, w, h);
        if (alignActive && targets.Count == 0)
        {
            var emptyRes = Base(node, VzNodeStatus.Completed, string.IsNullOrWhiteSpace(alignNote) ? "上游定位未偵測到目標（0 筆），回報 OK。" : alignNote);
            emptyRes.NodeJudgment = "OK";
            return emptyRes;
        }

        var result = Base(node, VzNodeStatus.Completed, "");
        string lastMsg = "";
        bool anyNg = false;

        foreach (var target in targets)
        {
            var (cropRgb, cw, chh) = ViewImageCropper.CropRgb(rgb, w, h, ch, target.View);
            var cacheId = targets.Count == 1 ? imageId : UpstreamViewResolver.MakeSampleId(imageId, target.ViewId);
            var call = _unsuperSeg.InferImage(project, node.Id, cacheId, cropRgb, cw, chh, ch, infer);
            if (!call.Success)
                return SkipOrFail(node, call.Message);
            lastMsg = call.Message;
            var post = _unsuperSeg.RecalcFromCache(project.RootPath, node.Id, cacheId, infer);
            if (post.IsNg)
                anyNg = true;
            foreach (var region in post.Regions)
            {
                double rw = Math.Max(1, region.MaxX - region.MinX + 1);
                double rh = Math.Max(1, region.MaxY - region.MinY + 1);
                var mapped = ViewImageCropper.MapBoxToOriginal(target.View, region.MinX, region.MinY, rw, rh);
                result.Regions.Add(new VzRegionResult
                {
                    ClassName = "缺陷",
                    Area = region.Area,
                    LongSide = region.LongSide,
                    ShortSide = region.ShortSide,
                    X = mapped.X,
                    Y = mapped.Y,
                    Width = mapped.Width,
                    Height = mapped.Height,
                    Score = region.Score
                });
            }
        }

        result.ErrorOrNote = targets.Any(t => t.View is not null) ? $"{lastMsg}（已套用 {targets.Count} 個視圖）" : lastMsg;
        result.NodeJudgment = anyNg ? "NG" : "OK";
        return result;
    }

    private VzNodeResult RunUnsuperCls(OpenProjectState project, FlowNodeRecord node, string imageId, byte[] rgb, int w, int h, int ch, ComputeDeviceMode mode, int threads)
    {
        var infer = _unsuperCls.LoadInferOrDefault(project.RootPath, node.Id);
        infer.DeviceMode = mode;
        infer.CpuThreads = threads;

        var targets = ResolveNodeViews(project, node, imageId);
        var result = Base(node, VzNodeStatus.Completed, "");
        string lastMsg = "";
        Core.Anomaly.UnsupervisedClsPrediction? worst = null;

        foreach (var target in targets)
        {
            var (cropRgb, cw, chh) = ViewImageCropper.CropRgb(rgb, w, h, ch, target.View);
            var cacheId = targets.Count == 1 ? imageId : UpstreamViewResolver.MakeSampleId(imageId, target.ViewId);
            var call = _unsuperCls.InferImage(project, node.Id, cacheId, cropRgb, cw, chh, ch, infer);
            if (!call.Success)
                return SkipOrFail(node, call.Message);
            lastMsg = call.Message;
            var pred = _unsuperCls.TryLoadPrediction(project.RootPath, node.Id, cacheId);
            if (pred is not null && (worst is null || pred.Score > worst.Score))
                worst = pred;
        }

        result.ErrorOrNote = targets.Any(t => t.View is not null) ? $"{lastMsg}（已套用 {targets.Count} 個視圖）" : lastMsg;
        if (worst is not null)
        {
            result.Classifications.Add(new VzClassificationResult { ClassName = worst.Judgment, Score = worst.Score, Judgment = worst.Judgment });
            result.NodeJudgment = worst.Judgment;
        }

        return result;
    }

    private VzNodeResult RunVlm(OpenProjectState project, FlowNodeRecord node, string imageId, RgbImageBuffer image, ComputeDeviceMode mode, int threads, CancellationToken ct)
    {
        VlmInferConfig infer;
        try { infer = _vlm.LoadThresholdsOrDefault(project.RootPath, node.Id); }
        catch { infer = new VlmInferConfig(); }
        infer.DeviceMode = mode;
        infer.CpuThreads = threads;

        VlmPalette palette;
        try { palette = new VlmDetectionService().LoadOrCreate(project, node.Id).Palette; }
        catch { palette = VlmPaletteService.CreateDefault(); }

        if (infer.Backend == VlmBackendKind.LocalLibTorchAdapter)
        {
            var weights = Path.Combine(project.RootPath, StudioFormat.ModelsFolderName, node.Id, StudioFormat.VlmWeightsFileName);
            if (!File.Exists(weights))
                return Base(node, VzNodeStatus.Skipped, "本機 VLM 微調模型尚未訓練，已略過且不產生假框。");
        }

        var targets = ResolveNodeViews(project, node, imageId);
        var result = Base(node, VzNodeStatus.Completed, "");
        string lastMsg = "";

        foreach (var target in targets)
        {
            var cropped = ViewImageCropper.Crop(image, target.View);
            var cacheId = targets.Count == 1 ? imageId : UpstreamViewResolver.MakeSampleId(imageId, target.ViewId);
            var outcome = _vlm.InferImageAsync(project, node.Id, cacheId, cropped, palette, infer, ct).GetAwaiter().GetResult();
            if (!outcome.Success)
            {
                string note = string.IsNullOrWhiteSpace(outcome.Message) ? "VLM 推理失敗。" : outcome.Message;
                if (note.Contains("端點", StringComparison.Ordinal) || note.Contains("API", StringComparison.OrdinalIgnoreCase) ||
                    note.Contains("未設定", StringComparison.Ordinal) || note.Contains("LibTorch", StringComparison.OrdinalIgnoreCase))
                    return Base(node, VzNodeStatus.Skipped, note + " 未產生假框。");
                return Base(node, VzNodeStatus.Failed, note);
            }

            lastMsg = string.IsNullOrWhiteSpace(outcome.Honesty) ? outcome.Message : outcome.Honesty;
            var filtered = VlmFilterEngine.Apply(outcome.Boxes, infer);
            foreach (var box in filtered)
            {
                var mapped = ViewImageCropper.MapBoxToOriginal(target.View, box.X, box.Y, box.Width, box.Height);
                result.Boxes.Add(new VzBoxResult
                {
                    ClassName = string.IsNullOrWhiteSpace(box.ClassName) ? $"類別{box.ClassId}" : box.ClassName,
                    X = mapped.X,
                    Y = mapped.Y,
                    Width = mapped.Width,
                    Height = mapped.Height,
                    Score = box.Score
                });
            }
        }

        result.ErrorOrNote = targets.Any(t => t.View is not null) ? $"{lastMsg}（已套用 {targets.Count} 個視圖）" : lastMsg;
        result.NodeJudgment = result.Boxes.Count > 0 ? "NG" : "OK";
        return result;
    }

    private static JudgmentSample BuildSample(VzImageInput image, string imageId, IReadOnlyList<VzNodeResult> nodes)
    {
        var gray = new byte[image.Width * image.Height];
        for (int i = 0; i < gray.Length; i++)
        {
            int p = i * 3;
            gray[i] = (byte)((image.Rgb[p] * 77 + image.Rgb[p + 1] * 150 + image.Rgb[p + 2] * 29) >> 8);
        }

        var judgmentImage = new JudgmentImage { Width = image.Width, Height = image.Height, GrayPixels = gray };
        var list = new List<JudgmentNodeResult>();
        foreach (var node in nodes)
        {
            var item = new JudgmentNodeResult
            {
                NodeId = node.NodeId,
                DisplayName = node.NodeName,
                TypeId = node.ToolType,
                SourceNote = node.ErrorOrNote
            };
            foreach (var region in node.Regions)
            {
                item.Regions.Add(new JudgmentRegion
                {
                    NodeId = node.NodeId,
                    ClassName = region.ClassName,
                    Area = region.Area,
                    LongSide = region.LongSide,
                    ShortSide = region.ShortSide,
                    Score = region.Score,
                    X = region.X,
                    Y = region.Y,
                    Width = region.Width,
                    Height = region.Height,
                    CenterX = region.X + region.Width * 0.5,
                    CenterY = region.Y + region.Height * 0.5
                });
            }

            foreach (var box in node.Boxes)
            {
                item.Locations.Add(new JudgmentLocation
                {
                    NodeId = node.NodeId,
                    ClassName = box.ClassName,
                    X = box.X + box.Width * 0.5,
                    Y = box.Y + box.Height * 0.5,
                    Width = box.Width,
                    Height = box.Height,
                    AngleDeg = box.AngleDeg,
                    Scale = box.Scale,
                    Score = box.Score
                });
                item.Regions.Add(new JudgmentRegion
                {
                    NodeId = node.NodeId,
                    ClassName = box.ClassName,
                    X = box.X,
                    Y = box.Y,
                    Width = box.Width,
                    Height = box.Height,
                    Area = box.Width * box.Height,
                    LongSide = Math.Max(box.Width, box.Height),
                    ShortSide = Math.Min(box.Width, box.Height),
                    Score = box.Score,
                    AngleDeg = box.AngleDeg,
                    CenterX = box.X + box.Width * 0.5,
                    CenterY = box.Y + box.Height * 0.5
                });
            }

            foreach (var text in node.Texts)
            {
                item.OcrChars.Add(new JudgmentOcrChar
                {
                    NodeId = node.NodeId,
                    Text = text.Text,
                    ClassName = text.Text,
                    X = text.X,
                    Y = text.Y,
                    Width = text.Width,
                    Height = text.Height,
                    Score = text.Score
                });
            }

            if (node.Texts.Count > 0)
                item.OcrStrings.Add(string.Concat(node.Texts.Select(t => t.Text)));
            if (node.Classifications.Count > 0)
            {
                var first = node.Classifications[0];
                item.ClassResult = new JudgmentClassResult
                {
                    NodeId = node.NodeId,
                    ClassName = first.ClassName,
                    Score = first.Score,
                    Judgment = first.Judgment
                };
            }

            item.ClassNames = item.Regions.Select(r => r.ClassName)
                .Concat(item.Locations.Select(l => l.ClassName))
                .Concat(item.ClassResult is null ? [] : [item.ClassResult.ClassName])
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            list.Add(item);
        }

        return new JudgmentSample(imageId, judgmentImage, list);
    }

    private static void ParseLocationJson(string json, VzNodeResult result)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        var root = doc.RootElement;
        JsonElement arr = default;
        bool found = root.TryGetProperty("keypoints", out arr) || root.TryGetProperty("points", out arr);
        if (!found || arr.ValueKind != JsonValueKind.Array)
            return;
        foreach (var p in arr.EnumerateArray())
        {
            result.Boxes.Add(new VzBoxResult
            {
                ClassName = $"類別{(p.TryGetProperty("classId", out var c) ? c.GetInt32() : 1)}",
                X = p.TryGetProperty("x", out var x) ? x.GetDouble() : 0,
                Y = p.TryGetProperty("y", out var y) ? y.GetDouble() : 0,
                Width = p.TryGetProperty("w", out var w) ? w.GetDouble() : 8,
                Height = p.TryGetProperty("h", out var h) ? h.GetDouble() : 8,
                Score = p.TryGetProperty("score", out var s) ? s.GetDouble() : 0,
                AngleDeg = p.TryGetProperty("angleDeg", out var a) ? a.GetDouble() : 0
            });
        }
    }

    private static void ParseOcrJson(string json, VzNodeResult result)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        if (!doc.RootElement.TryGetProperty("chars", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return;
        foreach (var p in arr.EnumerateArray())
        {
            int classId = p.TryGetProperty("classId", out var c) ? c.GetInt32() : 1;
            result.Texts.Add(new VzTextResult
            {
                Text = p.TryGetProperty("text", out var t) ? t.GetString() ?? $"類別{classId}" : $"類別{classId}",
                Format = "OCR",
                X = p.TryGetProperty("x", out var x) ? x.GetDouble() : 0,
                Y = p.TryGetProperty("y", out var y) ? y.GetDouble() : 0,
                Width = p.TryGetProperty("w", out var w) ? w.GetDouble() : 0,
                Height = p.TryGetProperty("h", out var h) ? h.GetDouble() : 0,
                Score = p.TryGetProperty("score", out var s) ? s.GetDouble() : 0
            });
        }
    }

    private static ElImageSample Sample(byte[] rgb, int w, int h, int ch) => new()
    {
        ImageId = "sdk",
        Width = w,
        Height = h,
        Channels = ch is 1 or 3 ? ch : 3,
        Image = rgb
    };

    private static VzRegionResult ToRegion(VisionRegion region) => new()
    {
        ClassName = region.ClassName,
        Area = region.Area,
        LongSide = region.LongSide,
        ShortSide = region.ShortSide,
        X = region.MinX,
        Y = region.MinY,
        Width = region.Width,
        Height = region.Height,
        Score = region.Score,
        Contour = region.Contour.Select(p => new[] { p.X, p.Y }).ToList()
    };

    private static VzNodeResult Base(FlowNodeRecord node, VzNodeStatus status, string note) => new()
    {
        NodeId = node.Id,
        NodeName = node.DisplayName,
        ToolType = node.TypeId,
        Status = status,
        ErrorOrNote = note,
        NodeJudgment = status == VzNodeStatus.Completed ? "OK" : "Unknown"
    };

    private static VzNodeResult SkipOrFail(FlowNodeRecord node, string message)
    {
        bool skip = message.Contains("尚未訓練", StringComparison.Ordinal) ||
                    message.Contains("LibTorch", StringComparison.OrdinalIgnoreCase) ||
                    message.Contains("找不到", StringComparison.Ordinal) ||
                    message.Contains("未連結", StringComparison.Ordinal);
        return Base(node, skip ? VzNodeStatus.Skipped : VzNodeStatus.Failed, message);
    }

    private static string NormalizeVerdict(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "Unknown";
        if (text.Equals("OK", StringComparison.OrdinalIgnoreCase) || text.Contains("合格", StringComparison.Ordinal))
            return "OK";
        if (text.Equals("NG", StringComparison.OrdinalIgnoreCase) || text.Contains("不良", StringComparison.Ordinal))
            return "NG";
        return text.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ? "Unknown" : text;
    }
}
