using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.Core.Training;

/// <summary>
/// 分割模型檔案持久化與訓練／推理流程。路徑一律走 PathGuard，寫入走 AtomicFileWriter。
/// </summary>
public sealed class SegmentationTrainingService
{
    public const string SegmentTypeId = "segment";
    private readonly NativeSegmentationBridge _native;

    public SegmentationTrainingService(NativeSegmentationBridge? native = null, SegmentationService? labels = null)
    {
        _native = native ?? new NativeSegmentationBridge();
        _ = labels;
    }

    public NativeSegmentationBridge Native => _native;

    public static string NodeDir(string projectRoot, string nodeId)
    {
        var safeId = SegmentationService.ValidateId(nodeId, "分割節點識別碼");
        return PathGuard.ResolveInside(ProjectLayout.ModelsDir(projectRoot), safeId, "分割節點識別碼");
    }

    public static string DeletedArchiveDir(string projectRoot, string nodeId)
    {
        var safeId = SegmentationService.ValidateId(nodeId, "分割節點識別碼");
        var dir = Path.Combine(ProjectLayout.TempDir(projectRoot), StudioFormat.DeletedModelsFolderName);
        return PathGuard.ResolveInside(dir, safeId, "已刪除分割模型識別碼");
    }

    public static string WeightsPath(string projectRoot, string nodeId)
    {
        var modern = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ModelWeightsFileName);
        if (File.Exists(modern))
            return modern;
        var legacy = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.LegacyModelWeightsFileName);
        if (File.Exists(legacy))
            return legacy;
        return modern;
    }

    public static string WeightsWritePath(string projectRoot, string nodeId) =>
        Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ModelWeightsFileName);

    public static string MetaPath(string projectRoot, string nodeId) =>
        Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ModelMetaFileName);

    public static string SplitPath(string projectRoot, string nodeId) =>
        Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.SplitFileName);

    public static string ThresholdsPath(string projectRoot, string nodeId) =>
        Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ThresholdsFileName);

    public static string CurvesPath(string projectRoot, string nodeId) =>
        Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.CurvesFileName);

    public static string EvalPath(string projectRoot, string nodeId) =>
        Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.EvalReportFileName);

    public static string PredictionPath(string projectRoot, string nodeId, string imageId)
    {
        var image = SegmentationService.ValidateId(imageId, "影像識別碼");
        var dir = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.PredictionsFolderName);
        return PathGuard.ResolveInside(dir, image + StudioFormat.PredictionCacheSuffix, "推理快取檔名");
    }

    public void EnsureNodeDir(string projectRoot, string nodeId) =>
        Directory.CreateDirectory(NodeDir(projectRoot, nodeId));

    public DatasetSplitDocument LoadSplitOrDefault(string projectRoot, string nodeId)
    {
        var path = SplitPath(projectRoot, nodeId);
        if (!File.Exists(path))
            return new DatasetSplitDocument { NodeId = nodeId };
        var doc = JsonFileStore.Read<DatasetSplitDocument>(path, "資料劃分檔");
        doc.TrainImageIds ??= new List<string>();
        doc.TestImageIds ??= new List<string>();
        doc.RecommendedImageIds ??= new List<string>();
        return doc;
    }

    public void SaveSplit(string projectRoot, DatasetSplitDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        document.NodeId = SegmentationService.ValidateId(document.NodeId, "分割節點識別碼");
        document.Format = StudioFormat.SplitFormatId;
        document.FormatVersion = StudioFormat.CurrentFormatVersion;
        EnsureNodeDir(projectRoot, document.NodeId);
        JsonFileStore.Write(SplitPath(projectRoot, document.NodeId), document);
    }

    public SegmentationInferConfig LoadThresholdsOrDefault(string projectRoot, string nodeId)
    {
        var path = ThresholdsPath(projectRoot, nodeId);
        if (!File.Exists(path))
            return new SegmentationInferConfig();
        var cfg = JsonFileStore.Read<SegmentationInferConfig>(path, "閾值檔");
        cfg.Clamp();
        return cfg;
    }

    public void SaveThresholds(string projectRoot, string nodeId, SegmentationInferConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Clamp();
        EnsureNodeDir(projectRoot, nodeId);
        JsonFileStore.Write(ThresholdsPath(projectRoot, nodeId), config);
    }

    public TrainingCurveDocument LoadCurvesOrDefault(string projectRoot, string nodeId)
    {
        var path = CurvesPath(projectRoot, nodeId);
        if (!File.Exists(path))
            return new TrainingCurveDocument { NodeId = nodeId };
        var doc = JsonFileStore.Read<TrainingCurveDocument>(path, "訓練曲線檔");
        doc.Points ??= new List<TrainingCurvePoint>();
        return doc;
    }

    public void SaveCurves(string projectRoot, TrainingCurveDocument document)
    {
        EnsureNodeDir(projectRoot, document.NodeId);
        JsonFileStore.Write(CurvesPath(projectRoot, document.NodeId), document);
    }

    public EvaluationReport? TryLoadEval(string projectRoot, string nodeId)
    {
        var path = EvalPath(projectRoot, nodeId);
        if (!File.Exists(path))
            return null;
        return JsonFileStore.Read<EvaluationReport>(path, "評估報告");
    }

    public void SaveEval(string projectRoot, EvaluationReport report)
    {
        EnsureNodeDir(projectRoot, report.NodeId);
        JsonFileStore.Write(EvalPath(projectRoot, report.NodeId), report);
    }

    public ModelMetaDocument? TryLoadMeta(string projectRoot, string nodeId)
    {
        var path = MetaPath(projectRoot, nodeId);
        if (!File.Exists(path))
            return null;
        return JsonFileStore.Read<ModelMetaDocument>(path, "模型中繼資料");
    }

    public void SaveMeta(string projectRoot, ModelMetaDocument meta)
    {
        EnsureNodeDir(projectRoot, meta.NodeId);
        JsonFileStore.Write(MetaPath(projectRoot, meta.NodeId), meta);
    }

    public bool HasPrediction(string projectRoot, string nodeId, string imageId) =>
        File.Exists(PredictionPath(projectRoot, nodeId, imageId));

    public ProbabilityMap? TryLoadPrediction(string projectRoot, string nodeId, string imageId)
    {
        var path = PredictionPath(projectRoot, nodeId, imageId);
        if (!File.Exists(path))
            return null;
        return PredictionCacheCodec.Decode(File.ReadAllBytes(path));
    }

    public void SavePrediction(string projectRoot, string nodeId, string imageId, ProbabilityMap map)
    {
        var path = PredictionPath(projectRoot, nodeId, imageId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicFileWriter.WriteAllBytes(path, PredictionCacheCodec.Encode(map));
    }

    public NativeCallResult Train(
        OpenProjectState project,
        string nodeId,
        SegmentationTrainConfig config,
        IReadOnlyList<SegmentationTrainSample> samples,
        Func<bool>? shouldStop = null,
        Action<int, int, double, double, double>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(config);
        config.Clamp();
        RequireSegmentNode(project, nodeId);

        if (config.Architecture == SegmentationArchitecture.Contrast &&
            samples.Any(s => s.ReferenceImage is null || s.ReferenceImage.Length == 0))
        {
            return new NativeCallResult
            {
                Success = false,
                Message = "對比模型需要雙圖參考。目前是單圖，已拒絕訓練。"
            };
        }

        var ready = _native.EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        var probe = _native.Probe();
        var device = ComputeDeviceSelector.Resolve(config.DeviceMode, probe.CudaAvailable, requestedFp16: false, config.CpuThreads);
        if (!device.Success)
            return new NativeCallResult { Success = false, Message = device.Message };
        if (samples.Count == 0)
            return new NativeCallResult { Success = false, Message = "沒有訓練樣本。" };

        EnsureNodeDir(project.RootPath, nodeId);
        var work = Path.Combine(ProjectLayout.TempDir(project.RootPath), "train-" + nodeId);
        Directory.CreateDirectory(work);

        var sampleJson = WriteSamples(work, samples);
        int numClasses = Math.Max(2, samples.SelectMany(s => s.Label).DefaultIfEmpty((ushort)0).Max() + 1);
        var first = samples[0];
        var size = PrecisionLevelRecommender.ResolveInputSize(config, first.Width, first.Height);
        var weightsOut = WeightsWritePath(project.RootPath, nodeId);
        var configJson = BuildTrainJson(config, nodeId, numClasses, size.Width, size.Height, weightsOut, device);

        var result = _native.Train(configJson, sampleJson, NodeDir(project.RootPath, nodeId), shouldStop, progress);
        if (!result.Success)
            return result;

        var curves = new TrainingCurveDocument { NodeId = nodeId };
        double totalMs = 0, epochAvg = 0, epochMax = 0;
        int epochsFinished = 0;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(result.Json) ? "{}" : result.Json);
            var root = doc.RootElement;
            if (root.TryGetProperty("curves", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in arr.EnumerateArray())
                {
                    curves.Points.Add(new TrainingCurvePoint
                    {
                        Epoch = p.GetProperty("epoch").GetInt32(),
                        Loss = p.GetProperty("loss").GetDouble(),
                        PixelRecall = p.GetProperty("pixelRecall").GetDouble(),
                        PixelPrecision = p.GetProperty("pixelPrecision").GetDouble(),
                        ElapsedMs = p.TryGetProperty("elapsedMs", out var em) ? em.GetDouble() : 0
                    });
                }
            }

            totalMs = root.TryGetProperty("totalMs", out var tm) ? tm.GetDouble() : 0;
            epochAvg = root.TryGetProperty("epochAvgMs", out var ea) ? ea.GetDouble() : 0;
            epochMax = root.TryGetProperty("epochMaxMs", out var ex) ? ex.GetDouble() : 0;
            epochsFinished = root.TryGetProperty("epochsFinished", out var ef) ? ef.GetInt32() : curves.Points.Count;
        }
        catch (JsonException)
        {
            return new NativeCallResult { Success = false, Message = "訓練完成但回傳 JSON 無法解析，已拒絕寫入假曲線。" };
        }

        if (curves.Points.Count == 0)
            return new NativeCallResult { Success = false, Message = "訓練沒有產生真實曲線，已拒絕寫入假結果。" };

        SaveCurves(project.RootPath, curves);
        var meta = new ModelMetaDocument
        {
            NodeId = nodeId,
            Architecture = config.Architecture.ToString(),
            ChannelMode = config.ChannelMode == ChannelMode.Grayscale ? "Gray" : "Color",
            NumClasses = numClasses,
            InputWidth = size.Width,
            InputHeight = size.Height,
            Device = device.Resolved == ComputeDeviceMode.Cuda ? "CUDA" : "CPU",
            TrainedUtc = DateTimeOffset.UtcNow,
            EpochsFinished = epochsFinished
        };
        meta.Fingerprint = DatasetSplitService.BuildFingerprint(meta);
        SaveMeta(project.RootPath, meta);

        var split = LoadSplitOrDefault(project.RootPath, nodeId);
        DatasetSplitService.ClearRecommendationsIfModelChanged(split, meta.Fingerprint);
        SaveSplit(project.RootPath, split);

        var eval = TryLoadEval(project.RootPath, nodeId) ?? new EvaluationReport { NodeId = nodeId };
        eval.Timing.TotalMs = totalMs;
        eval.Timing.EpochAvgMs = epochAvg;
        eval.Timing.EpochMaxMs = epochMax;
        SaveEval(project.RootPath, eval);
        return result;
    }

    public NativeCallResult InferImage(
        OpenProjectState project,
        string nodeId,
        string imageId,
        byte[] image,
        int width,
        int height,
        int channels,
        SegmentationInferConfig infer,
        SegmentationTrainConfig? trainHint = null)
    {
        RequireSegmentNode(project, nodeId);
        infer.Clamp();
        var meta = TryLoadMeta(project.RootPath, nodeId);
        var weights = WeightsPath(project.RootPath, nodeId);
        if (meta is null || !File.Exists(weights))
            return new NativeCallResult { Success = false, Message = "尚未訓練模型，無法推理。" };

        if (string.Equals(meta.Architecture, "Contrast", StringComparison.OrdinalIgnoreCase))
            return new NativeCallResult { Success = false, Message = "對比模型需要雙圖參考。目前是單圖，已拒絕推理。" };

        var ready = _native.EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        var probe = _native.Probe();
        var device = ComputeDeviceSelector.Resolve(infer.DeviceMode, probe.CudaAvailable, infer.UseFp16, infer.CpuThreads);
        if (!device.Success)
            return new NativeCallResult { Success = false, Message = device.Message };

        ProbabilityMap map;
        if (infer.AutoSplit.Enabled && (width > infer.AutoSplit.TileWidth || height > infer.AutoSplit.TileHeight))
        {
            var tiles = AutoTilingEngine.Generate(width, height, infer.AutoSplit);
            var preds = new List<TileProbabilityStitcher.TilePrediction>();
            foreach (var tile in tiles)
            {
                var crop = CropRgb(image, width, height, channels, tile);
                var one = InferOnce(meta, weights, infer, crop.Data, crop.Width, crop.Height, channels, device);
                if (!one.Success)
                    return one.Result;
                preds.Add(new TileProbabilityStitcher.TilePrediction { Tile = tile, Map = one.Map! });
            }

            map = TileProbabilityStitcher.Stitch(width, height, meta.NumClasses, preds);
        }
        else
        {
            var one = InferOnce(meta, weights, infer, image, width, height, channels, device);
            if (!one.Success)
                return one.Result;
            map = one.Map!;
        }

        SavePrediction(project.RootPath, nodeId, imageId, map);
        return new NativeCallResult { Success = true, Message = "推理完成，已寫入 predictions 快取。", Json = "" };
    }

    public ThresholdApplyResult RecalcFromCache(string projectRoot, string nodeId, string imageId, SegmentationInferConfig infer)
    {
        var map = TryLoadPrediction(projectRoot, nodeId, imageId)
                  ?? throw new StudioException("沒有推理快取，無法只改閾值重算。請先執行推理。");
        return SegmentationThresholdEngine.Apply(map, infer);
    }

    public void ArchiveDeletedNode(string projectRoot, string nodeId)
    {
        var source = NodeDir(projectRoot, nodeId);
        if (!Directory.Exists(source))
            return;
        var dest = DeletedArchiveDir(projectRoot, nodeId);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        if (Directory.Exists(dest))
            Directory.Delete(dest, recursive: true);
        Directory.Move(source, dest);
    }

    public void RestoreDeletedNode(string projectRoot, string nodeId)
    {
        var archive = DeletedArchiveDir(projectRoot, nodeId);
        if (!Directory.Exists(archive))
            return;
        Directory.CreateDirectory(ProjectLayout.ModelsDir(projectRoot));
        var dest = NodeDir(projectRoot, nodeId);
        if (Directory.Exists(dest))
            Directory.Delete(dest, recursive: true);
        Directory.Move(archive, dest);
    }

    public void SyncWithFlow(OpenProjectState project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var live = project.Flow.Nodes
            .Where(n => string.Equals(n.TypeId, SegmentTypeId, StringComparison.OrdinalIgnoreCase))
            .Select(n => n.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var liveOther = project.Flow.Nodes
            .Where(n => string.Equals(n.TypeId, "detection", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(n.TypeId, "classify", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(n.TypeId, "vlm-detection", StringComparison.OrdinalIgnoreCase))
            .Select(n => n.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var modelsDir = ProjectLayout.ModelsDir(project.RootPath);
        if (Directory.Exists(modelsDir))
        {
            foreach (var dir in Directory.GetDirectories(modelsDir))
            {
                var nodeId = Path.GetFileName(dir);
                if (live.Contains(nodeId) || liveOther.Contains(nodeId))
                    continue;
                // 只封存分割模型目錄，避免誤刪檢測／分類權重與續訓檢查點。
                if (LooksLikeSegmentModels(dir))
                    ArchiveDeletedNode(project.RootPath, nodeId);
            }
        }

        foreach (var nodeId in live)
            RestoreDeletedNode(project.RootPath, nodeId);
    }

    public void NotifyModelChanged(string projectRoot, string nodeId)
    {
        var split = LoadSplitOrDefault(projectRoot, nodeId);
        var meta = TryLoadMeta(projectRoot, nodeId);
        DatasetSplitService.ClearRecommendationsIfModelChanged(split, DatasetSplitService.BuildFingerprint(meta) + "|changed|" + Guid.NewGuid().ToString("N"));
        SaveSplit(projectRoot, split);
    }

    private static bool LooksLikeSegmentModels(string dir)
    {
        if (File.Exists(Path.Combine(dir, StudioFormat.DetectionWeightsFileName)) ||
            File.Exists(Path.Combine(dir, StudioFormat.ClassificationWeightsFileName)) ||
            File.Exists(Path.Combine(dir, StudioFormat.DetectionOptimizerFileName)) ||
            File.Exists(Path.Combine(dir, StudioFormat.ClassificationOptimizerFileName)) ||
            File.Exists(Path.Combine(dir, StudioFormat.UnsuperSegWeightsFileName)) ||
            File.Exists(Path.Combine(dir, StudioFormat.UnsuperClsWeightsFileName)) ||
            File.Exists(Path.Combine(dir, "el-unsuper-seg-model.json")) ||
            File.Exists(Path.Combine(dir, "el-classify-model.json")) ||
            File.Exists(Path.Combine(dir, "el-unsuper-cls-model.json")) ||
            File.Exists(Path.Combine(dir, "el-anomaly-cls-model.json")) ||
            File.Exists(Path.Combine(dir, StudioFormat.VlmWeightsFileName)) ||
            File.Exists(Path.Combine(dir, StudioFormat.VlmOptimizerFileName)) ||
            File.Exists(Path.Combine(dir, "inherit-meta.json")))
            return false;
        var vlmPred = Path.Combine(dir, StudioFormat.PredictionsFolderName);
        if (Directory.Exists(vlmPred) && Directory.GetFiles(vlmPred, "*" + StudioFormat.VlmPredictionSuffix).Length > 0)
            return false;
        return File.Exists(Path.Combine(dir, StudioFormat.ModelWeightsFileName)) ||
               File.Exists(Path.Combine(dir, StudioFormat.LegacyModelWeightsFileName)) ||
               File.Exists(Path.Combine(dir, StudioFormat.ModelMetaFileName)) ||
               File.Exists(Path.Combine(dir, StudioFormat.SplitFileName)) ||
               File.Exists(Path.Combine(dir, StudioFormat.ThresholdsFileName)) ||
               File.Exists(Path.Combine(dir, StudioFormat.CurvesFileName));
    }

    private (bool Success, NativeCallResult Result, ProbabilityMap? Map) InferOnce(
        ModelMetaDocument meta,
        string weights,
        SegmentationInferConfig infer,
        byte[] image,
        int width,
        int height,
        int channels,
        ComputeDeviceDecision device)
    {
        var scores = new float[meta.NumClasses * width * height];
        var json = BuildInferJson(meta, weights, infer, device);
        var call = _native.Infer(json, image, width, height, channels, scores);
        if (!call.Success)
            return (false, call, null);
        double ms = 0;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Json) ? "{}" : call.Json);
            if (doc.RootElement.TryGetProperty("elapsedMs", out var e))
                ms = e.GetDouble();
        }
        catch (JsonException)
        {
            // 耗時解析失敗不影響機率圖。
        }

        return (true, call, new ProbabilityMap
        {
            Width = width,
            Height = height,
            NumClasses = meta.NumClasses,
            Scores = scores,
            ElapsedMs = ms
        });
    }

    private static string WriteSamples(string work, IReadOnlyList<SegmentationTrainSample> samples)
    {
        var sb = new StringBuilder();
        sb.Append("{\"samples\":[");
        for (int i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            var id = string.IsNullOrWhiteSpace(s.ImageId) ? i.ToString() : SegmentationService.ValidateId(s.ImageId, "影像識別碼");
            var imagePath = Path.Combine(work, id + ".rgb");
            var labelPath = Path.Combine(work, id + ".lbl");
            var focusPath = Path.Combine(work, id + ".foc");
            var ignorePath = Path.Combine(work, id + ".ign");
            File.WriteAllBytes(imagePath, s.Image);
            var labelBytes = new byte[s.Label.Length * 2];
            for (int p = 0; p < s.Label.Length; p++)
            {
                labelBytes[p * 2] = (byte)(s.Label[p] & 0xFF);
                labelBytes[p * 2 + 1] = (byte)(s.Label[p] >> 8);
            }

            File.WriteAllBytes(labelPath, labelBytes);
            File.WriteAllBytes(focusPath, s.Focus);
            File.WriteAllBytes(ignorePath, s.Ignore);
            if (i > 0) sb.Append(',');
            sb.Append('{');
            sb.Append("\"width\":").Append(s.Width).Append(',');
            sb.Append("\"height\":").Append(s.Height).Append(',');
            sb.Append("\"channels\":").Append(s.Channels).Append(',');
            sb.Append("\"imagePath\":\"").Append(Escape(imagePath)).Append("\",");
            sb.Append("\"labelPath\":\"").Append(Escape(labelPath)).Append("\",");
            sb.Append("\"focusPath\":\"").Append(Escape(focusPath)).Append("\",");
            sb.Append("\"ignorePath\":\"").Append(Escape(ignorePath)).Append('"');
            if (s.ReferenceImage is { Length: > 0 })
            {
                var refPath = Path.Combine(work, id + ".ref.rgb");
                File.WriteAllBytes(refPath, s.ReferenceImage);
                sb.Append(",\"referencePath\":\"").Append(Escape(refPath)).Append('"');
            }

            sb.Append('}');
        }

        sb.Append("]}");
        return sb.ToString();
    }

    private static string DeviceModeName(ComputeDeviceMode mode) => mode switch
    {
        ComputeDeviceMode.Cuda => "cuda",
        ComputeDeviceMode.Cpu => "cpu",
        _ => "auto"
    };

    private static string BuildTrainJson(SegmentationTrainConfig config, string nodeId, int numClasses, int w, int h, string weightsOut, ComputeDeviceDecision device)
    {
        var g = config.Geometry;
        var p = config.Preprocess;
        return $$"""
            {
              "architecture": "{{config.Architecture}}",
              "trainMode": "{{config.TrainMode}}",
              "channelMode": "{{(config.ChannelMode == ChannelMode.Grayscale ? "Gray" : "Color")}}",
              "epochs": {{config.Epochs}},
              "batchSize": {{config.BatchSize}},
              "inputWidth": {{w}},
              "inputHeight": {{h}},
              "numClasses": {{numClasses}},
              "precisionLevel": {{config.PrecisionLevel}},
              "hardExampleRate": {{config.HardExampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
              "stableTransform": {{(config.StableTransform ? "true" : "false")}},
              "preferCuda": {{(device.UseCuda ? "true" : "false")}},
              "deviceMode": "{{DeviceModeName(config.DeviceMode)}}",
              "cpuThreads": {{device.CpuThreads}},
              "weightsIn": "{{Escape(weightsOut)}}",
              "weightsOut": "{{Escape(weightsOut)}}",
              "geometry": {
                "flipVertical": {{(g.FlipVertical ? "true" : "false")}},
                "flipHorizontal": {{(g.FlipHorizontal ? "true" : "false")}},
                "rotate90": {{(g.Rotate90 ? "true" : "false")}},
                "rotate180": {{(g.Rotate180 ? "true" : "false")}},
                "cropOverflow": {{(g.CropOverflow ? "true" : "false")}},
                "slightRotate": {{(g.SlightRotate ? "true" : "false")}},
                "shiftVertical": {{(g.ShiftVertical ? "true" : "false")}},
                "shiftHorizontal": {{(g.ShiftHorizontal ? "true" : "false")}},
                "scale": {{(g.Scale ? "true" : "false")}},
                "distort": {{(g.Distort ? "true" : "false")}}
              },
              "preprocess": {
                "lighting": {{p.Lighting.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
                "contrast": {{p.Contrast.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
                "noise": {{p.Noise.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
                "sharpen": {{p.Sharpen.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
                "colorFilter": {{p.ColorFilter.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
                "lightingGradient": {{p.LightingGradient.ToString(System.Globalization.CultureInfo.InvariantCulture)}}
              }
            }
            """;
    }

    private static string BuildInferJson(ModelMetaDocument meta, string weights, SegmentationInferConfig infer, ComputeDeviceDecision device)
    {
        int batch = infer.InferMode == InferMode.FastStart ? 1 : Math.Max(infer.BatchSize, 4);
        bool fp16 = ComputeDeviceSelector.ShouldUseFp16(device.Resolved, infer.UseFp16);
        return $$"""
            {
              "weights": "{{Escape(weights)}}",
              "architecture": "{{Escape(meta.Architecture)}}",
              "channelMode": "{{Escape(meta.ChannelMode)}}",
              "inferMode": "{{infer.InferMode}}",
              "numClasses": {{meta.NumClasses}},
              "inputWidth": {{meta.InputWidth}},
              "inputHeight": {{meta.InputHeight}},
              "batchSize": {{batch}},
              "useFp16": {{(fp16 ? "true" : "false")}},
              "stableTransform": {{(infer.StableTransform || infer.InferMode == InferMode.UltraFastHighPrecision ? "true" : "false")}},
              "preferCuda": {{(device.UseCuda ? "true" : "false")}},
              "deviceMode": "{{DeviceModeName(infer.DeviceMode)}}",
              "cpuThreads": {{device.CpuThreads}}
            }
            """;
    }

    private static (byte[] Data, int Width, int Height) CropRgb(byte[] image, int width, int height, int channels, AutoSplitTile tile)
    {
        int x0 = Math.Clamp((int)Math.Round(tile.X), 0, width - 1);
        int y0 = Math.Clamp((int)Math.Round(tile.Y), 0, height - 1);
        int tw = Math.Clamp((int)Math.Round(tile.Width), 1, width - x0);
        int th = Math.Clamp((int)Math.Round(tile.Height), 1, height - y0);
        var data = new byte[tw * th * channels];
        for (int y = 0; y < th; y++)
        {
            for (int x = 0; x < tw; x++)
            {
                int src = ((y0 + y) * width + (x0 + x)) * channels;
                int dst = (y * tw + x) * channels;
                Buffer.BlockCopy(image, src, data, dst, channels);
            }
        }

        return (data, tw, th);
    }

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static void RequireSegmentNode(OpenProjectState project, string nodeId)
    {
        var node = FlowGraph.FindNode(project.Flow, nodeId);
        if (node is null)
            throw new StudioException("找不到指定的分割節點。");
        if (!string.Equals(node.TypeId, SegmentTypeId, StringComparison.OrdinalIgnoreCase))
            throw new StudioException("只有分割節點可以訓練或推理。");
    }
}
