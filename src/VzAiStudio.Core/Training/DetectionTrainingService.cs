using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.Training;

/// <summary>檢測模型持久化、訓練、續訓、推理快取與閾值重算。</summary>
public sealed class DetectionTrainingService
{
    public const string TypeId = "detection";
    private readonly NativeSegmentationBridge _native;

    public DetectionTrainingService(NativeSegmentationBridge? native = null)
    {
        _native = native ?? new NativeSegmentationBridge();
    }

    public NativeSegmentationBridge Native => _native;

    public static string NodeDir(string projectRoot, string nodeId)
    {
        var safeId = SegmentationService.ValidateId(nodeId, "檢測節點識別碼");
        return PathGuard.ResolveInside(ProjectLayout.ModelsDir(projectRoot), safeId, "檢測節點識別碼");
    }

    public static string DeletedArchiveDir(string projectRoot, string nodeId)
    {
        var safeId = SegmentationService.ValidateId(nodeId, "檢測節點識別碼");
        var dir = Path.Combine(ProjectLayout.TempDir(projectRoot), StudioFormat.DeletedModelsFolderName);
        return PathGuard.ResolveInside(dir, safeId, "已刪除檢測模型識別碼");
    }

    public void EnsureNodeDir(string projectRoot, string nodeId) => Directory.CreateDirectory(NodeDir(projectRoot, nodeId));

    public DatasetSplitDocument LoadSplitOrDefault(string projectRoot, string nodeId)
    {
        var path = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.SplitFileName);
        if (!File.Exists(path))
            return new DatasetSplitDocument { NodeId = nodeId };
        var doc = JsonFileStore.Read<DatasetSplitDocument>(path, "資料劃分檔");
        doc.TrainImageIds ??= [];
        doc.TestImageIds ??= [];
        doc.RecommendedImageIds ??= [];
        return doc;
    }

    public void SaveSplit(string projectRoot, DatasetSplitDocument document)
    {
        document.NodeId = SegmentationService.ValidateId(document.NodeId, "檢測節點識別碼");
        document.Format = StudioFormat.SplitFormatId;
        EnsureNodeDir(projectRoot, document.NodeId);
        JsonFileStore.Write(Path.Combine(NodeDir(projectRoot, document.NodeId), StudioFormat.SplitFileName), document);
    }

    public DetectionInferConfig LoadThresholdsOrDefault(string projectRoot, string nodeId)
    {
        var path = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ThresholdsFileName);
        if (!File.Exists(path))
            return new DetectionInferConfig();
        var cfg = JsonFileStore.Read<DetectionInferConfig>(path, "檢測閾值檔");
        cfg.Clamp();
        return cfg;
    }

    public void SaveThresholds(string projectRoot, string nodeId, DetectionInferConfig config)
    {
        config.Clamp();
        EnsureNodeDir(projectRoot, nodeId);
        JsonFileStore.Write(Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ThresholdsFileName), config);
    }

    /// <summary>讀取檢測訓練參數。沒有檔案時回傳程式預設值。</summary>
    public DetectionTrainConfig LoadTrainOrDefault(string projectRoot, string nodeId)
    {
        var path = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.TrainUiConfigFileName);
        if (!File.Exists(path))
            return new DetectionTrainConfig();
        var cfg = JsonFileStore.Read<DetectionTrainConfig>(path, "檢測訓練參數");
        cfg.Clamp();
        return cfg;
    }

    /// <summary>寫入檢測訓練參數，供畫面與流程模板共用。</summary>
    public void SaveTrain(string projectRoot, string nodeId, DetectionTrainConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Clamp();
        EnsureNodeDir(projectRoot, nodeId);
        JsonFileStore.Write(Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.TrainUiConfigFileName), config);
    }

    public DetectionPredictionCache? TryLoadPrediction(string projectRoot, string nodeId, string imageId)
    {
        var path = PredictionPath(projectRoot, nodeId, imageId);
        if (!File.Exists(path))
            return null;
        return JsonFileStore.Read<DetectionPredictionCache>(path, "檢測推理快取");
    }

    public void SavePrediction(string projectRoot, string nodeId, DetectionPredictionCache cache)
    {
        var path = PredictionPath(projectRoot, nodeId, cache.ImageId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        JsonFileStore.Write(path, cache);
    }

    public List<DetectionBox> RecalcFromCache(string projectRoot, string nodeId, string imageId, DetectionInferConfig infer)
    {
        var cache = TryLoadPrediction(projectRoot, nodeId, imageId)
                    ?? throw new StudioException("沒有檢測推理快取，無法只改閾值重算。請先執行推理。");
        return DetectionNmsEngine.Apply(cache.RawBoxes, infer);
    }

    public NativeCallResult Train(
        OpenProjectState project,
        string nodeId,
        DetectionTrainConfig config,
        IReadOnlyList<DetectionTrainSample> samples,
        Func<bool>? shouldStop = null,
        Action<int, int, double, double, double>? progress = null) =>
        config is null ? TrainCore(project, nodeId, config!, samples!, shouldStop, progress) : ExternalData.TrainingProvenanceStore.Guard(project, () => NodeDir(project.RootPath, nodeId), config.TrainMode, config.PretrainedModelPath,
            (samples ?? []).Select(s => s.ImageId), () => TrainCore(project, nodeId, config!, samples!, shouldStop, progress));

    private NativeCallResult TrainCore(
        OpenProjectState project,
        string nodeId,
        DetectionTrainConfig config,
        IReadOnlyList<DetectionTrainSample> samples,
        Func<bool>? shouldStop = null,
        Action<int, int, double, double, double>? progress = null)
    {
        config.Clamp();
        RequireNode(project, nodeId);
        if (DetectionArchitectureHelper.IsDetrFamily(config.Architecture) &&
            config.TrainMode != TrainMode.Resume)
        {
            bool incrementalHasWeights = config.TrainMode == TrainMode.Incremental &&
                File.Exists(Path.Combine(NodeDir(project.RootPath, nodeId), StudioFormat.DetectionWeightsFileName));
            if (!incrementalHasWeights)
            {
                int classGuess = ResolveDetrClassCount(project, nodeId, samples);
                int channels = config.ChannelMode == ChannelMode.Grayscale ? 1 : 3;
                var detr = DetrWeightCatalog.Probe(config.Architecture, classGuess, channels);
                if (!detr.Ready)
                    return new NativeCallResult { Success = false, Message = detr.Message };
            }
        }
        var ready = _native.EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        var probe = _native.Probe();
        var device = HardwareRuntime.ResolveTrain(config.DeviceMode, probe.CudaAvailable, false, config.CpuThreads);
        if (!device.Success)
            return new NativeCallResult { Success = false, Message = device.Message };
        if (samples.Count == 0)
            return new NativeCallResult { Success = false, Message = "沒有檢測訓練樣本。" };
        if (YoloArchitectureHelper.IsYoloDetect(config.Architecture) && config.TrainMode != TrainMode.Resume)
        {
            var yolo = YoloWeightCatalog.Probe(config.Architecture);
            if (!yolo.Ready)
                return new NativeCallResult { Success = false, Message = yolo.Message };
        }

        EnsureNodeDir(project.RootPath, nodeId);
        var dir = NodeDir(project.RootPath, nodeId);
        if (config.TrainMode == TrainMode.Resume &&
            !ResumeCheckpointStore.CanResume(dir, StudioFormat.DetectionWeightsFileName, StudioFormat.DetectionOptimizerFileName))
        {
            return new NativeCallResult { Success = false, Message = "找不到完整續訓檢查點（model.vzdet.pt、optim.vzdet.pt、resume-meta.json），無法繼續訓練。" };
        }

        var work = Path.Combine(ProjectLayout.TempDir(project.RootPath), "train-det-" + nodeId);
        Directory.CreateDirectory(work);
        var pretrained = PretrainedTrainSupport.PrepareIncremental(
            config.TrainMode, config.PretrainedModelPath,
            Path.Combine(dir, StudioFormat.DetectionWeightsFileName), work);
        if (!pretrained.Success)
            return new NativeCallResult { Success = false, Message = pretrained.Message };
        try
        {
            var sampleJson = WriteSamples(work, samples);
            var first = samples[0];
            var size = YoloArchitectureHelper.IsYoloDetect(config!.Architecture)
                ? (w: 640, h: 640)
                : ResolveInput(config!, first.Width, first.Height);
            int numClasses = Math.Max(1, samples.SelectMany(s => s.Boxes).Select(b => (int)b.ClassId).DefaultIfEmpty(1).Max());
            if (DetectionArchitectureHelper.IsDetrFamily(config!.Architecture))
            {
                // 官方 RT-DETR／D-FINE 以 640×640 描跡 TorchScript，訓練與推理都固定這個尺寸。
                size = (640, 640);
                numClasses = Math.Max(numClasses, ResolveDetrClassCount(project, nodeId, samples));
            }
            var json = BuildTrainJson(config!, numClasses, size.w, size.h, dir, device, pretrained.UsedPretrained);
            var result = NativeProgressLog.RunTrain(project, nodeId, "檢測訓練", device, shouldStop,
                () => _native.TrainDetection(json, sampleJson, dir, shouldStop, progress));
            if (!result.Success || !NativeSegmentationBridge.DidSaveCheckpoint(result.Json))
                return result;

            BestCheckpointStore.RetainAfterTrain(dir, StudioFormat.DetectionWeightsFileName);
            PersistTrainResult(project.RootPath, nodeId, config, result, device);
            return result;
        }
        finally
        {
            PretrainedWeightsLoader.CleanupIfTemporary(pretrained.Resolution);
        }
    }

    /// <summary>組出送給原生引擎的推理設定；工作站推理與流程匯出共用。</summary>
    internal static string BuildInferConfigJson(string projectRoot, string nodeId, string weights, DetectionInferConfig infer, DetectionTrainConfig? hint, ComputeDeviceDecision device)
    {
        var metaPath = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ModelMetaFileName);
        int numClasses = 1, iw = 256, ih = 256;
        string arch = "Simple";
        string speedPreset = "balanced";
        bool hp = false;
        // 通道模式與速度／精度檔位一律以訓練寫入的 model-meta.json 為準，
        // 避免使用者在 UI 切換檔位後誤用不相容骨幹載入舊權重。
        bool gray = hint?.ChannelMode == ChannelMode.Grayscale;
        if (File.Exists(metaPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
            var root = doc.RootElement;
            numClasses = root.TryGetProperty("numClasses", out var nc) ? nc.GetInt32() : 1;
            iw = root.TryGetProperty("inputWidth", out var w) ? w.GetInt32() : 256;
            ih = root.TryGetProperty("inputHeight", out var h) ? h.GetInt32() : 256;
            arch = root.TryGetProperty("architecture", out var a) ? a.GetString() ?? "Simple" : "Simple";
            if (root.TryGetProperty("speedPreset", out var sp) && sp.ValueKind == JsonValueKind.String)
                speedPreset = DetectionSpeedPresetHelper.ToWireName(DetectionSpeedPresetHelper.ParseOrDefault(sp.GetString()));
            else if (root.TryGetProperty("preset", out var pr) && pr.ValueKind == JsonValueKind.String)
                speedPreset = DetectionSpeedPresetHelper.ToWireName(DetectionSpeedPresetHelper.ParseOrDefault(pr.GetString()));
            hp = root.TryGetProperty("highPrecision", out var hpv) && hpv.GetBoolean();
            if (root.TryGetProperty("channelMode", out var cm) && cm.ValueKind == JsonValueKind.String)
                gray = IsGrayChannel(cm.GetString());
        }

        bool fp16 = ComputeDeviceSelector.ShouldUseFp16(device.Resolved, infer.UseFp16);
        var cfg = $$"""
            {
              "weights": "{{Escape(weights)}}",
              "architecture": "{{arch}}",
              "speedPreset": "{{speedPreset}}",
              "highPrecision": {{(hp ? "true" : "false")}},
              "channelMode": "{{(gray ? "Gray" : "Color")}}",
              "numClasses": {{numClasses}},
              "inputWidth": {{iw}},
              "inputHeight": {{ih}},
              "inferMode": "{{infer.InferMode}}",
              "batchSize": {{infer.BatchSize}},
              "useFp16": {{(fp16 ? "true" : "false")}},
              "deviceMode": "{{DeviceModeName(infer.DeviceMode)}}",
              "cpuThreads": {{device.CpuThreads}},
              "scoreFloor": 0.05
            }
            """;
        return cfg;
    }

    public NativeCallResult InferImage(
        OpenProjectState project,
        string nodeId,
        string imageId,
        byte[] image,
        int width,
        int height,
        int channels,
        DetectionInferConfig infer,
        DetectionTrainConfig? hint = null)
    {
        RequireNode(project, nodeId);
        infer.Clamp();
        var weights = BestCheckpointStore.ResolveInferWeights(NodeDir(project.RootPath, nodeId), StudioFormat.DetectionWeightsFileName);
        if (!File.Exists(weights))
            return new NativeCallResult { Success = false, Message = "尚未訓練檢測模型，無法推理。" };
        var ready = _native.EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        var probe = _native.Probe();
        var device = HardwareRuntime.ResolveInfer(infer.DeviceMode, probe.CudaAvailable, infer.UseFp16, infer.CpuThreads);
        if (!device.Success)
            return new NativeCallResult { Success = false, Message = device.Message };

        var cfg = BuildInferConfigJson(project.RootPath, nodeId, weights, infer, hint, device);
        var call = _native.InferDetection(cfg, image, width, height, channels);
        if (!call.Success)
            return call;

        var cache = ParseDetectionCache(imageId, width, height, call.Json);
        SavePrediction(project.RootPath, nodeId, cache);
        return call;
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
        var live = project.Flow.Nodes.Where(n => string.Equals(n.TypeId, TypeId, StringComparison.OrdinalIgnoreCase)).Select(n => n.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var modelsDir = ProjectLayout.ModelsDir(project.RootPath);
        if (Directory.Exists(modelsDir))
        {
            foreach (var dir in Directory.GetDirectories(modelsDir))
            {
                var nodeId = Path.GetFileName(dir);
                if (!live.Contains(nodeId) && File.Exists(Path.Combine(dir, StudioFormat.DetectionWeightsFileName)))
                    ArchiveDeletedNode(project.RootPath, nodeId);
            }
        }

        foreach (var nodeId in live)
            RestoreDeletedNode(project.RootPath, nodeId);
    }

    private void PersistTrainResult(string projectRoot, string nodeId, DetectionTrainConfig config, NativeCallResult result, ComputeDeviceDecision device)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(result.Json) ? "{}" : result.Json);
        var root = doc.RootElement;
        var curves = new TrainingCurveDocument { NodeId = nodeId };
        if (root.TryGetProperty("curves", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in arr.EnumerateArray())
            {
                curves.Points.Add(new TrainingCurvePoint
                {
                    Epoch = p.GetProperty("epoch").GetInt32(),
                    Loss = p.GetProperty("loss").GetDouble(),
                    PixelRecall = p.TryGetProperty("recall", out var r) ? r.GetDouble() : 0,
                    PixelPrecision = p.TryGetProperty("precision", out var pr) ? pr.GetDouble() : 0,
                    ElapsedMs = p.TryGetProperty("elapsedMs", out var em) ? em.GetDouble() : 0
                });
            }
        }

        if (curves.Points.Count == 0)
            throw new StudioException("檢測訓練沒有產生真實曲線，已拒絕寫入假結果。");

        JsonFileStore.Write(Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.CurvesFileName), curves);
        int finished = root.TryGetProperty("epochsFinished", out var ef) ? ef.GetInt32() : curves.Points.Count;
        int target = root.TryGetProperty("targetEpochs", out var te) ? te.GetInt32() : config.Epochs;
        var speedPresetWire = DetectionSpeedPresetHelper.ToWireName(config.SpeedPreset);
        var meta = new
        {
            format = "vzmodel",
            formatVersion = 1,
            nodeId,
            architecture = config.Architecture.ToString(),
            speedPreset = speedPresetWire,
            highPrecision = config.HighPrecision,
            channelMode = config.ChannelMode == ChannelMode.Grayscale ? "Gray" : "Color",
            numClasses = root.TryGetProperty("numClasses", out var nc) ? nc.GetInt32() : 1,
            inputWidth = root.TryGetProperty("inputWidth", out var iw) ? iw.GetInt32() : 256,
            inputHeight = root.TryGetProperty("inputHeight", out var ih) ? ih.GetInt32() : 256,
            weightsFile = StudioFormat.DetectionWeightsFileName,
            device = device.Resolved == ComputeDeviceMode.Cuda ? "CUDA" : "CPU",
            trainedUtc = DateTimeOffset.UtcNow,
            epochsFinished = finished
        };
        JsonFileStore.Write(Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ModelMetaFileName), meta);

        var resume = new ResumeMetaDocument
        {
            NodeId = nodeId,
            Module = "detection",
            CompletedEpochs = finished,
            TargetEpochs = target,
            Seed = ReadSeedOrDefault(root, config.Seed),
            Device = meta.device,
            DeviceMode = DeviceModeName(config.DeviceMode),
            Architecture = config.Architecture.ToString(),
            SpeedPreset = speedPresetWire,
            WeightsFile = StudioFormat.DetectionWeightsFileName,
            OptimizerFile = StudioFormat.DetectionOptimizerFileName,
            Curves = curves.Points
        };
        ResumeCheckpointStore.Save(NodeDir(projectRoot, nodeId), resume);

        var split = LoadSplitOrDefault(projectRoot, nodeId);
        var fp = $"{meta.architecture}|{meta.speedPreset}|{meta.highPrecision}|{meta.channelMode}|{meta.inputWidth}x{meta.inputHeight}|{finished}|{meta.trainedUtc:O}";
        DatasetSplitService.ClearRecommendationsIfModelChanged(split, fp);
        SaveSplit(projectRoot, split);
    }

    /// <summary>讀取目前已訓練檢測模型的檔位與規格摘要（供介面顯示；尚未訓練時回傳提示字串）。</summary>
    public string ReadModelPresetSummary(string projectRoot, string nodeId)
    {
        var dir = NodeDir(projectRoot, nodeId);
        var weights = Path.Combine(dir, StudioFormat.DetectionWeightsFileName);
        if (!File.Exists(weights))
            return "目前模型：尚未訓練";

        var metaPath = Path.Combine(dir, StudioFormat.ModelMetaFileName);
        if (!File.Exists(metaPath))
            return "目前模型：已存在權重（舊版未含中繼檔，預設均衡）";

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
            var root = doc.RootElement;
            var presetRaw = root.TryGetProperty("speedPreset", out var sp) && sp.ValueKind == JsonValueKind.String
                ? sp.GetString()
                : (root.TryGetProperty("preset", out var pr) && pr.ValueKind == JsonValueKind.String ? pr.GetString() : null);
            var preset = DetectionSpeedPresetHelper.ParseOrDefault(presetRaw);
            var arch = root.TryGetProperty("architecture", out var a) ? a.GetString() ?? "Simple" : "Simple";
            int iw = root.TryGetProperty("inputWidth", out var w) ? w.GetInt32() : 256;
            int ih = root.TryGetProperty("inputHeight", out var h) ? h.GetInt32() : 256;
            return $"目前模型：{DetectionSpeedPresetHelper.DisplayName(preset)}（{arch}，{iw}×{ih}）";
        }
        catch
        {
            return "目前模型：均衡（預設）";
        }
    }

    /// <summary>判斷 model-meta.json 的 channelMode 是否為灰階。</summary>
    public static bool IsGrayChannel(string? channelMode) =>
        string.Equals(channelMode, "Gray", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(channelMode, "Grayscale", StringComparison.OrdinalIgnoreCase);

    /// <summary>安全讀取原生訓練回傳的 seed（原生端隨機 seed 為無號整數，可能大於 Int32.MaxValue）。</summary>
    public static int ReadSeedOrDefault(JsonElement root, int fallback)
    {
        if (!root.TryGetProperty("seed", out var sd) || sd.ValueKind != JsonValueKind.Number)
            return fallback;
        if (sd.TryGetInt32(out var i32))
            return i32;
        if (sd.TryGetUInt32(out var u32))
            return unchecked((int)u32);
        if (sd.TryGetInt64(out var i64))
            return unchecked((int)i64);
        if (sd.TryGetUInt64(out var u64))
            return unchecked((int)u64);
        return fallback;
    }
    private static DetectionPredictionCache ParseDetectionCache(string imageId, int width, int height, string json)
    {
        var cache = new DetectionPredictionCache { ImageId = imageId, Width = width, Height = height };
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        var root = doc.RootElement;
        cache.ElapsedMs = root.TryGetProperty("elapsedMs", out var e) ? e.GetDouble() : 0;
        if (root.TryGetProperty("boxes", out var boxes) && boxes.ValueKind == JsonValueKind.Array)
        {
            foreach (var b in boxes.EnumerateArray())
            {
                cache.RawBoxes.Add(new DetectionBox
                {
                    ClassId = (byte)(b.TryGetProperty("classId", out var c) ? c.GetInt32() : 1),
                    Score = b.TryGetProperty("score", out var s) ? s.GetDouble() : 0,
                    X = b.TryGetProperty("x", out var x) ? x.GetDouble() : 0,
                    Y = b.TryGetProperty("y", out var y) ? y.GetDouble() : 0,
                    Width = b.TryGetProperty("w", out var w) ? w.GetDouble() : 0,
                    Height = b.TryGetProperty("h", out var h) ? h.GetDouble() : 0
                });
            }
        }

        return cache;
    }

    private static string ResolveDetrTorchScript(DetectionTrainConfig config, int numClasses)
    {
        if (!DetectionArchitectureHelper.IsDetrFamily(config.Architecture))
            return "";
        int channels = config.ChannelMode == ChannelMode.Grayscale ? 1 : 3;
        var status = DetrWeightCatalog.Probe(config.Architecture, numClasses, channels);
        return status.TorchScriptPath ?? "";
    }

    /// <summary>DETR 轉檔保留 COCO 80 類；訓練開始時由 LibTorch 依調色盤與標註框重建分類頭。</summary>
    private static int ResolveDetrClassCount(OpenProjectState project, string nodeId, IReadOnlyList<DetectionTrainSample>? samples)
    {
        int n = 1;
        if (samples is not null)
            n = Math.Max(n, samples.SelectMany(s => s.Boxes).Select(b => (int)b.ClassId).DefaultIfEmpty(1).Max());
        try
        {
            var palette = new DetectionService().LoadOrCreate(project, nodeId).Palette;
            n = Math.Max(n, palette.Classes.Count);
            foreach (var c in palette.Classes)
                n = Math.Max(n, c.Id);
        }
        catch
        {
            // 尚無調色盤時沿用標註框的最大類別編號。
        }
        return n;
    }

    private static (int w, int h) ResolveInput(DetectionTrainConfig config, int imageW, int imageH)
    {
        if (config.CustomInputWidth is > 0 && config.CustomInputHeight is > 0)
            return (config.CustomInputWidth.Value, config.CustomInputHeight.Value);
        int maxSide = config.HighPrecision ? Math.Max(config.MaxSide, 768) : config.MaxSide;
        maxSide = Math.Clamp(maxSide, 64, 2048);
        if (imageW <= 0 || imageH <= 0)
            return (Math.Min(256, maxSide), Math.Min(256, maxSide));
        double scale = Math.Min(1.0, maxSide / (double)Math.Max(imageW, imageH));
        int w = Math.Max(32, (int)Math.Round(imageW * scale));
        int h = Math.Max(32, (int)Math.Round(imageH * scale));
        w = (w + 15) / 16 * 16;
        h = (h + 15) / 16 * 16;
        return (w, h);
    }

    private static string WriteSamples(string work, IReadOnlyList<DetectionTrainSample> samples)
    {
        var sb = new StringBuilder();
        sb.Append("{\"samples\":[");
        for (int i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            var id = string.IsNullOrWhiteSpace(s.ImageId) ? i.ToString() : SegmentationService.ValidateId(s.ImageId, "影像識別碼");
            var imagePath = Path.Combine(work, id + ".rgb");
            var ignorePath = Path.Combine(work, id + ".ign");
            File.WriteAllBytes(imagePath, s.Image);
            // 空 Ignore 視為無不學習區，寫入與影像同尺寸的零遮罩。
            int pixels = Math.Max(0, s.Width * s.Height);
            File.WriteAllBytes(ignorePath, NormalizeMask(s.Ignore, pixels));
            if (i > 0) sb.Append(',');
            sb.Append('{');
            sb.Append("\"width\":").Append(s.Width).Append(',');
            sb.Append("\"height\":").Append(s.Height).Append(',');
            sb.Append("\"channels\":").Append(s.Channels).Append(',');
            sb.Append("\"imagePath\":\"").Append(Escape(imagePath)).Append("\",");
            sb.Append("\"ignorePath\":\"").Append(Escape(ignorePath)).Append("\",");
            sb.Append("\"boxes\":[");
            for (int b = 0; b < s.Boxes.Count; b++)
            {
                var box = s.Boxes[b];
                if (b > 0) sb.Append(',');
                sb.Append("{\"classId\":").Append(box.ClassId)
                    .Append(",\"x\":").Append(box.X.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append(",\"y\":").Append(box.Y.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append(",\"w\":").Append(box.Width.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append(",\"h\":").Append(box.Height.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Append('}');
            }

            sb.Append("]}");
        }

        sb.Append("]}");
        return sb.ToString();
    }

    /// <summary>遮罩長度不足時補零，確保原生端能讀到完整像素。</summary>
    private static byte[] NormalizeMask(byte[]? mask, int pixels)
    {
        if (pixels <= 0)
            return [];
        if (mask is { Length: var n } && n >= pixels)
            return mask;
        var filled = new byte[pixels];
        if (mask is { Length: > 0 })
            Buffer.BlockCopy(mask, 0, filled, 0, Math.Min(mask.Length, pixels));
        return filled;
    }

    private static string BuildTrainJson(DetectionTrainConfig config, int numClasses, int w, int h, string dir, ComputeDeviceDecision device, bool usedPretrained = false)
    {
        var g = config.Geometry;
        var p = config.Preprocess;
        int epochs = config.TrainMode == TrainMode.Resume && config.ExtraEpochs > 0
            ? config.ExtraEpochs
            : config.Epochs;
        string trainMode = PretrainedTrainSupport.TrainModeName(config.TrainMode, usedPretrained);
        return $$"""
            {
              "architecture": "{{config.Architecture}}",
              "speedPreset": "{{DetectionSpeedPresetHelper.ToWireName(config.SpeedPreset)}}",
              "highPrecision": {{(config.HighPrecision ? "true" : "false")}},
              "trainMode": "{{trainMode}}",
              "resume": {{(config.TrainMode == TrainMode.Resume ? "true" : "false")}},
              "channelMode": "{{(config.ChannelMode == ChannelMode.Grayscale ? "Gray" : "Color")}}",
              "epochs": {{epochs}},
              "batchSize": {{config.BatchSize}},
              "inputWidth": {{w}},
              "inputHeight": {{h}},
              "numClasses": {{numClasses}},
              "seed": {{config.Seed}},
              "deviceMode": "{{DeviceModeName(config.DeviceMode)}}",
              "cpuThreads": {{device.CpuThreads}},
              "weightsOut": "{{Escape(Path.Combine(dir, StudioFormat.DetectionWeightsFileName))}}",
              "optimizerOut": "{{Escape(Path.Combine(dir, StudioFormat.DetectionOptimizerFileName))}}",
              "yoloWeights": "{{Escape(YoloArchitectureHelper.IsYoloDetect(config.Architecture) ? (YoloWeightCatalog.Probe(config.Architecture).TorchScriptPath ?? "") : "")}}",
              "mosaic": true,
              "fineTuneScope": "{{(config.FineTuneHeadOnly ? "head" : "full")}}",
              "learningRate": {{(DetectionArchitectureHelper.IsDetrFamily(config.Architecture) ? (config.FineTuneHeadOnly ? 0.0002 : 0.0001) : 0.001).ToString(System.Globalization.CultureInfo.InvariantCulture)}},
              "detrWeights": "{{Escape(ResolveDetrTorchScript(config, numClasses))}}",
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

    private static string PredictionPath(string projectRoot, string nodeId, string imageId)
    {
        var image = SegmentationService.ValidateId(imageId, "影像識別碼");
        var dir = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.PredictionsFolderName);
        return PathGuard.ResolveInside(dir, image + StudioFormat.DetectionPredictionSuffix, "檢測推理快取檔名");
    }

    private static string DeviceModeName(ComputeDeviceMode mode) => mode switch
    {
        ComputeDeviceMode.Cuda => "cuda",
        ComputeDeviceMode.Cpu => "cpu",
        _ => "auto"
    };

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static void RequireNode(OpenProjectState project, string nodeId)
    {
        var node = FlowGraph.FindNode(project.Flow, nodeId);
        if (node is null)
            throw new StudioException("找不到指定的檢測節點。");
        if (!string.Equals(node.TypeId, TypeId, StringComparison.OrdinalIgnoreCase))
            throw new StudioException("只有檢測節點可以訓練或推理。");
    }
}

/// <summary>檢測訓練樣本。</summary>
public sealed class DetectionTrainSample
{
    public string ImageId { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public int Channels { get; set; } = 3;
    public byte[] Image { get; set; } = [];
    public byte[] Ignore { get; set; } = [];
    public List<DetectionBox> Boxes { get; set; } = new();
}
