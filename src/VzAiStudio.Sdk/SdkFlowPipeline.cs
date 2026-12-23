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

    public SdkFlowPipeline()
    {
        _segment = new SegmentationTrainingService(native: _native);
        _detection = new DetectionTrainingService(_native);
        _classify = new ClassificationTrainingService(_native);
        _vlm = new VlmTrainingService(_native);
    }

    public NativeSegmentationBridge Native => _native;

    public List<VzNodeResult> Run(
        OpenProjectState project,
        VzImageInput image,
        string imageId,
        ComputeDeviceMode deviceMode,
        int cpuThreads,
        CancellationToken cancellationToken)
    {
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
            ToolRegistry.ViewConverterTypeId => Base(node, VzNodeStatus.Completed, "視圖轉換器已套用（未設定額外視圖時使用全圖）。"),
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
            "location" or "assembly-check" => RunLocation(project, node, rgb, image.Width, image.Height, channels, deviceMode, cpuThreads),
            "ocr" => RunOcr(project, node, rgb, image.Width, image.Height, channels, deviceMode),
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
        var infer = new SegmentationInferConfig { DeviceMode = mode, CpuThreads = threads, PreferCuda = mode != ComputeDeviceMode.Cpu };
        var call = _segment.InferImage(project, node.Id, imageId, rgb, w, h, 3, infer);
        if (!call.Success)
            return SkipOrFail(node, call.Message);
        var applied = _segment.RecalcFromCache(project.RootPath, node.Id, imageId, infer);
        var result = Base(node, VzNodeStatus.Completed, call.Message);
        foreach (var region in applied.Regions)
        {
            result.Regions.Add(new VzRegionResult
            {
                ClassName = $"類別{region.ClassId}",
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

    private VzNodeResult RunDetection(OpenProjectState project, FlowNodeRecord node, string imageId, byte[] rgb, int w, int h, int ch, ComputeDeviceMode mode, int threads)
    {
        var infer = new DetectionInferConfig { DeviceMode = mode, CpuThreads = threads };
        var call = _detection.InferImage(project, node.Id, imageId, rgb, w, h, 3, infer);
        if (!call.Success)
            return SkipOrFail(node, call.Message);
        var cache = _detection.TryLoadPrediction(project.RootPath, node.Id, imageId);
        var result = Base(node, VzNodeStatus.Completed, call.Message);
        if (cache is not null)
        {
            foreach (var box in cache.RawBoxes)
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
        }

        result.NodeJudgment = result.Boxes.Count > 0 ? "NG" : "OK";
        return result;
    }

    private VzNodeResult RunClassify(OpenProjectState project, FlowNodeRecord node, string imageId, byte[] rgb, int w, int h, int ch, ComputeDeviceMode mode, int threads)
    {
        var infer = new ClassificationInferConfig { DeviceMode = mode, CpuThreads = threads };
        var call = _classify.InferImage(project, node.Id, imageId, rgb, w, h, 3, infer);
        if (!call.Success)
            return SkipOrFail(node, call.Message);
        var cache = _classify.TryLoadPrediction(project.RootPath, node.Id, imageId);
        var result = Base(node, VzNodeStatus.Completed, call.Message);
        if (cache is not null)
        {
            result.Classifications.Add(new VzClassificationResult
            {
                ClassName = $"類別{cache.PredictedClassId}",
                Score = cache.Confidence,
                Judgment = $"類別{cache.PredictedClassId}"
            });
        }

        result.NodeJudgment = "OK";
        return result;
    }

    private VzNodeResult RunLocation(OpenProjectState project, FlowNodeRecord node, byte[] rgb, int w, int h, int ch, ComputeDeviceMode mode, int threads)
    {
        var weights = Path.Combine(project.RootPath, StudioFormat.ModelsFolderName, node.Id, StudioFormat.LocationWeightsFileName);
        if (!File.Exists(weights))
            return Base(node, VzNodeStatus.Skipped, "尚未訓練定位／裝配模型，已略過且不產生假點。");
        var call = _location.Infer(project.RootPath, node.Id, new LocationTrainConfig(), new LocationInferConfig { DeviceMode = mode, CpuThreads = threads }, rgb, w, h, 3);
        if (!call.Success)
            return SkipOrFail(node, call.Message);
        var result = Base(node, VzNodeStatus.Completed, call.Message);
        ParseLocationJson(call.Json, result);
        result.NodeJudgment = result.Boxes.Count > 0 ? "OK" : "NG";
        return result;
    }

    private VzNodeResult RunOcr(OpenProjectState project, FlowNodeRecord node, byte[] rgb, int w, int h, int ch, ComputeDeviceMode mode)
    {
        var weights = Path.Combine(project.RootPath, StudioFormat.ModelsFolderName, node.Id, StudioFormat.OcrWeightsFileName);
        if (!File.Exists(weights))
            return Base(node, VzNodeStatus.Skipped, "尚未訓練 OCR 模型，已略過且不偽造字串。");
        var call = _ocr.Infer(project.RootPath, node.Id, new OcrTrainConfig(), new OcrInferConfig { DeviceMode = mode }, rgb, w, h, 3);
        if (!call.Success)
            return SkipOrFail(node, call.Message);
        var result = Base(node, VzNodeStatus.Completed, call.Message);
        ParseOcrJson(call.Json, result);
        result.NodeJudgment = result.Texts.Count > 0 ? "OK" : "Unknown";
        return result;
    }

    private VzNodeResult RunUnsuperSeg(OpenProjectState project, FlowNodeRecord node, string imageId, byte[] rgb, int w, int h, int ch, ComputeDeviceMode mode, int threads)
    {
        var infer = new UnsupervisedSegInferConfig { DeviceMode = mode, CpuThreads = threads };
        var call = _unsuperSeg.InferImage(project, node.Id, imageId, rgb, w, h, 3, infer);
        if (!call.Success)
            return SkipOrFail(node, call.Message);
        var post = _unsuperSeg.RecalcFromCache(project.RootPath, node.Id, imageId, infer);
        var result = Base(node, VzNodeStatus.Completed, call.Message);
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

    private VzNodeResult RunUnsuperCls(OpenProjectState project, FlowNodeRecord node, string imageId, byte[] rgb, int w, int h, int ch, ComputeDeviceMode mode, int threads)
    {
        var infer = new UnsupervisedClsInferConfig { DeviceMode = mode, CpuThreads = threads };
        var call = _unsuperCls.InferImage(project, node.Id, imageId, rgb, w, h, 3, infer);
        if (!call.Success)
            return SkipOrFail(node, call.Message);
        var pred = _unsuperCls.TryLoadPrediction(project.RootPath, node.Id, imageId);
        var result = Base(node, VzNodeStatus.Completed, call.Message);
        if (pred is not null)
        {
            result.Classifications.Add(new VzClassificationResult { ClassName = pred.Judgment, Score = pred.Score, Judgment = pred.Judgment });
            result.NodeJudgment = pred.Judgment;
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

        var outcome = _vlm.InferImageAsync(project, node.Id, imageId, image, palette, infer, ct).GetAwaiter().GetResult();
        if (!outcome.Success)
        {
            string note = string.IsNullOrWhiteSpace(outcome.Message) ? "VLM 推理失敗。" : outcome.Message;
            if (note.Contains("端點", StringComparison.Ordinal) || note.Contains("API", StringComparison.OrdinalIgnoreCase) ||
                note.Contains("未設定", StringComparison.Ordinal) || note.Contains("LibTorch", StringComparison.OrdinalIgnoreCase))
                return Base(node, VzNodeStatus.Skipped, note + " 未產生假框。");
            return Base(node, VzNodeStatus.Failed, note);
        }

        var filtered = VlmFilterEngine.Apply(outcome.Boxes, infer);
        var result = Base(node, VzNodeStatus.Completed, string.IsNullOrWhiteSpace(outcome.Honesty) ? outcome.Message : outcome.Honesty);
        foreach (var box in filtered)
        {
            result.Boxes.Add(new VzBoxResult
            {
                ClassName = string.IsNullOrWhiteSpace(box.ClassName) ? $"類別{box.ClassId}" : box.ClassName,
                X = box.X,
                Y = box.Y,
                Width = box.Width,
                Height = box.Height,
                Score = box.Score
            });
        }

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
        Channels = 3,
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
