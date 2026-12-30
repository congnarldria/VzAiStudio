using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Classification;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.Training;

/// <summary>分類模型持久化、訓練、續訓、CAM 推理與推薦清空。</summary>
public sealed class ClassificationTrainingService
{
    public const string TypeId = "classify";
    private readonly NativeSegmentationBridge _native;

    public ClassificationTrainingService(NativeSegmentationBridge? native = null)
    {
        _native = native ?? new NativeSegmentationBridge();
    }

    public NativeSegmentationBridge Native => _native;

    public static string NodeDir(string projectRoot, string nodeId)
    {
        var safeId = SegmentationService.ValidateId(nodeId, "分類節點識別碼");
        return PathGuard.ResolveInside(ProjectLayout.ModelsDir(projectRoot), safeId, "分類節點識別碼");
    }

    public static string DeletedArchiveDir(string projectRoot, string nodeId)
    {
        var safeId = SegmentationService.ValidateId(nodeId, "分類節點識別碼");
        var dir = Path.Combine(ProjectLayout.TempDir(projectRoot), StudioFormat.DeletedModelsFolderName);
        return PathGuard.ResolveInside(dir, safeId, "已刪除分類模型識別碼");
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
        document.NodeId = SegmentationService.ValidateId(document.NodeId, "分類節點識別碼");
        document.Format = StudioFormat.SplitFormatId;
        EnsureNodeDir(projectRoot, document.NodeId);
        JsonFileStore.Write(Path.Combine(NodeDir(projectRoot, document.NodeId), StudioFormat.SplitFileName), document);
    }

    public ClassificationInferConfig LoadInferOrDefault(string projectRoot, string nodeId)
    {
        var path = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ThresholdsFileName);
        if (!File.Exists(path))
            return new ClassificationInferConfig();
        var cfg = JsonFileStore.Read<ClassificationInferConfig>(path, "分類推理參數");
        cfg.Clamp();
        return cfg;
    }

    public void SaveInfer(string projectRoot, string nodeId, ClassificationInferConfig config)
    {
        config.Clamp();
        EnsureNodeDir(projectRoot, nodeId);
        JsonFileStore.Write(Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ThresholdsFileName), config);
    }

    /// <summary>讀取分類訓練參數。沒有檔案時回傳程式預設值。</summary>
    public ClassificationTrainConfig LoadTrainOrDefault(string projectRoot, string nodeId)
    {
        var path = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.TrainUiConfigFileName);
        if (!File.Exists(path))
            return new ClassificationTrainConfig();
        var cfg = JsonFileStore.Read<ClassificationTrainConfig>(path, "分類訓練參數");
        cfg.Clamp();
        return cfg;
    }

    /// <summary>寫入分類訓練參數，供畫面與流程模板共用。</summary>
    public void SaveTrain(string projectRoot, string nodeId, ClassificationTrainConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Clamp();
        EnsureNodeDir(projectRoot, nodeId);
        JsonFileStore.Write(Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.TrainUiConfigFileName), config);
    }

    /// <summary>寫入指定影像的分類推理快取（工廠模式合併多視圖結果時使用）。</summary>
    public void SavePrediction(string projectRoot, string nodeId, ClassificationPredictionCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var path = PredictionPath(projectRoot, nodeId, cache.ImageId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        JsonFileStore.Write(path, cache);
    }

    public ClassificationPredictionCache? TryLoadPrediction(string projectRoot, string nodeId, string imageId)
    {
        var path = PredictionPath(projectRoot, nodeId, imageId);
        if (!File.Exists(path))
            return null;
        return JsonFileStore.Read<ClassificationPredictionCache>(path, "分類推理快取");
    }

    public NativeCallResult Train(
        OpenProjectState project,
        string nodeId,
        ClassificationTrainConfig config,
        ClassificationAnnotationDocument labels,
        IReadOnlyList<ClassificationTrainSample> samples,
        Func<bool>? shouldStop = null,
        Action<int, int, double, double, double>? progress = null) =>
        config is null ? TrainCore(project, nodeId, config!, labels, samples!, shouldStop, progress) : ExternalData.TrainingProvenanceStore.Guard(project, () => NodeDir(project.RootPath, nodeId), config.TrainMode, config.PretrainedModelPath,
            (samples ?? []).Select(s => s.ImageId), () => TrainCore(project, nodeId, config!, labels, samples!, shouldStop, progress));

    private NativeCallResult TrainCore(
        OpenProjectState project,
        string nodeId,
        ClassificationTrainConfig config,
        ClassificationAnnotationDocument labels,
        IReadOnlyList<ClassificationTrainSample> samples,
        Func<bool>? shouldStop = null,
        Action<int, int, double, double, double>? progress = null)
    {
        config.Clamp();
        RequireNode(project, nodeId);
        var guard = ContrastiveLearningGuard.Evaluate(config.ContrastiveLearning, labels.Images.Values);
        if (!guard.Allowed)
            return new NativeCallResult { Success = false, Message = guard.Message };

        var ready = _native.EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        var probe = _native.Probe();
        var device = HardwareRuntime.ResolveTrain(config.DeviceMode, probe.CudaAvailable, false, config.CpuThreads);
        if (!device.Success)
            return new NativeCallResult { Success = false, Message = device.Message };
        if (samples.Count == 0)
            return new NativeCallResult { Success = false, Message = "沒有分類訓練樣本。" };

        EnsureNodeDir(project.RootPath, nodeId);
        var dir = NodeDir(project.RootPath, nodeId);
        if (config.TrainMode == TrainMode.Resume &&
            !ResumeCheckpointStore.CanResume(dir, StudioFormat.ClassificationWeightsFileName, StudioFormat.ClassificationOptimizerFileName))
        {
            return new NativeCallResult { Success = false, Message = "找不到完整續訓檢查點（model.vzcls.pt、optim.vzcls.pt、resume-meta.json），無法繼續訓練。" };
        }

        var work = Path.Combine(ProjectLayout.TempDir(project.RootPath), "train-cls-" + nodeId);
        Directory.CreateDirectory(work);
        var pretrained = PretrainedTrainSupport.PrepareIncremental(
            config.TrainMode, config.PretrainedModelPath,
            Path.Combine(dir, StudioFormat.ClassificationWeightsFileName), work);
        if (!pretrained.Success)
            return new NativeCallResult { Success = false, Message = pretrained.Message };
        try
        {
            var sampleJson = WriteSamples(work, samples);
            int numClasses = Math.Max(2, labels.Palette.Classes.Count);
            var source = PartialWeightLoad.TryRead(config.PretrainedModelPath);
            if (pretrained.UsedPretrained)
            {
                var hint = PartialWeightLoad.DescribeMismatch(
                    source,
                    config.ChannelMode == ChannelMode.Grayscale ? "Gray" : "Color",
                    numClasses,
                    config.Architecture.ToString());
                if (!string.IsNullOrWhiteSpace(hint))
                    StudioLogService.Default.Info("分類微調：" + hint);
            }
            var json = BuildTrainJson(config!, numClasses, dir, device, pretrained.UsedPretrained, source);
            var result = NativeProgressLog.RunTrain(project, nodeId, "分類訓練", device, shouldStop,
                () => _native.TrainClassification(json, sampleJson, dir, shouldStop, progress));
            if (!result.Success || !NativeSegmentationBridge.DidSaveCheckpoint(result.Json))
                return result;
            result = PartialWeightLoad.AttachToResult(result, "分類");
            BestCheckpointStore.RetainAfterTrain(dir, StudioFormat.ClassificationWeightsFileName);
            PersistTrainResult(project.RootPath, nodeId, config, result, device, numClasses);
            var note = PartialWeightLoad.DescribeFromNativeJson(result.Json);
            if (!string.IsNullOrWhiteSpace(note) && ExternalData.TrainingProvenanceStore.TryLoad(dir) is { } prov)
            {
                prov.PartialLoadNote = note;
                if (!string.IsNullOrWhiteSpace(config.PretrainedModelPath))
                    prov.PretrainedFrom = Path.GetFileName(config.PretrainedModelPath);
                ExternalData.TrainingProvenanceStore.Save(dir, prov);
                ExternalData.TrainingProvenanceStore.StampMeta(dir, prov);
            }
            return result;
        }
        finally
        {
            PretrainedWeightsLoader.CleanupIfTemporary(pretrained.Resolution);
        }
    }

    /// <summary>組出送給原生引擎的推理設定；工作站推理與流程匯出共用。</summary>
    internal static string BuildInferConfigJson(string projectRoot, string nodeId, string weights, ClassificationInferConfig infer, ClassificationTrainConfig? hint, ComputeDeviceDecision device)
    {
        int numClasses = 2, iw = 128, ih = 128;
        string arch = "Fast";
        // 通道模式與小目標偵測以訓練寫入的 model-meta.json 為準；一鍵推理、工廠模式與 SDK 不會傳入訓練設定 hint。
        bool gray = hint?.ChannelMode == ChannelMode.Grayscale;
        bool detectSmall = hint?.DetectSmallObjects == true;
        var metaPath = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ModelMetaFileName);
        if (File.Exists(metaPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
            var root = doc.RootElement;
            numClasses = root.TryGetProperty("numClasses", out var nc) ? nc.GetInt32() : 2;
            iw = root.TryGetProperty("inputWidth", out var w) ? w.GetInt32() : 128;
            ih = root.TryGetProperty("inputHeight", out var h) ? h.GetInt32() : 128;
            arch = root.TryGetProperty("architecture", out var a) ? a.GetString() ?? "Fast" : "Fast";
            if (root.TryGetProperty("channelMode", out var cm) && cm.ValueKind == JsonValueKind.String)
                gray = DetectionTrainingService.IsGrayChannel(cm.GetString());
            if (root.TryGetProperty("detectSmallObjects", out var ds) && (ds.ValueKind == JsonValueKind.True || ds.ValueKind == JsonValueKind.False))
                detectSmall = ds.GetBoolean();
        }

        bool fp16 = ComputeDeviceSelector.ShouldUseFp16(device.Resolved, infer.UseFp16);
        var cfg = $$"""
            {
              "weights": "{{Escape(weights)}}",
              "architecture": "{{arch}}",
              "channelMode": "{{(gray ? "Gray" : "Color")}}",
              "numClasses": {{numClasses}},
              "inputWidth": {{iw}},
              "inputHeight": {{ih}},
              "inferMode": "{{infer.InferMode}}",
              "useFp16": {{(fp16 ? "true" : "false")}},
              "deviceMode": "{{DeviceModeName(infer.DeviceMode)}}",
              "cpuThreads": {{device.CpuThreads}},
              "detectSmallObjects": {{(detectSmall ? "true" : "false")}}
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
        ClassificationInferConfig infer,
        ClassificationTrainConfig? hint = null)
    {
        RequireNode(project, nodeId);
        infer.Clamp();
        var weights = BestCheckpointStore.ResolveInferWeights(NodeDir(project.RootPath, nodeId), StudioFormat.ClassificationWeightsFileName);
        if (!File.Exists(weights))
            return new NativeCallResult { Success = false, Message = "尚未訓練分類模型，無法推理。" };
        var ready = _native.EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        var probe = _native.Probe();
        var device = HardwareRuntime.ResolveInfer(infer.DeviceMode, probe.CudaAvailable, infer.UseFp16, infer.CpuThreads);
        if (!device.Success)
            return new NativeCallResult { Success = false, Message = device.Message };

        var cfg = BuildInferConfigJson(project.RootPath, nodeId, weights, infer, hint, device);
        var cam = new float[width * height];
        var call = _native.InferClassification(cfg, image, width, height, channels, cam);
        if (!call.Success)
            return call;

        var cache = new ClassificationPredictionCache
        {
            ImageId = imageId,
            Width = width,
            Height = height,
            Heatmap = CamHeatmapNormalizer.Normalize(cam)
        };
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Json) ? "{}" : call.Json);
            var root = doc.RootElement;
            cache.ElapsedMs = root.TryGetProperty("elapsedMs", out var e) ? e.GetDouble() : 0;
            cache.PredictedClassId = (byte)(root.TryGetProperty("classId", out var c) ? c.GetInt32() : 1);
            cache.Confidence = root.TryGetProperty("confidence", out var cf) ? cf.GetDouble() : 0;
            if (root.TryGetProperty("scores", out var scores) && scores.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in scores.EnumerateArray())
                    cache.Scores.Add(s.GetDouble());
            }
        }
        catch (JsonException)
        {
            return new NativeCallResult { Success = false, Message = "分類推理回傳 JSON 無法解析。" };
        }

        var path = PredictionPath(project.RootPath, nodeId, imageId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        JsonFileStore.Write(path, cache);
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
                if (!live.Contains(nodeId) && File.Exists(Path.Combine(dir, StudioFormat.ClassificationWeightsFileName)))
                    ArchiveDeletedNode(project.RootPath, nodeId);
            }
        }

        foreach (var nodeId in live)
            RestoreDeletedNode(project.RootPath, nodeId);
    }

    private void PersistTrainResult(string projectRoot, string nodeId, ClassificationTrainConfig config, NativeCallResult result, ComputeDeviceDecision device, int numClasses)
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
                    PixelRecall = p.TryGetProperty("accuracy", out var a) ? a.GetDouble() : 0,
                    PixelPrecision = p.TryGetProperty("error", out var er) ? er.GetDouble() : 0,
                    ElapsedMs = p.TryGetProperty("elapsedMs", out var em) ? em.GetDouble() : 0
                });
            }
        }

        if (curves.Points.Count == 0)
            throw new StudioException("分類訓練沒有產生真實曲線，已拒絕寫入假結果。");

        JsonFileStore.Write(Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.CurvesFileName), curves);
        int finished = root.TryGetProperty("epochsFinished", out var ef) ? ef.GetInt32() : curves.Points.Count;
        int target = root.TryGetProperty("targetEpochs", out var te) ? te.GetInt32() : config.Epochs;
        var trainedUtc = DateTimeOffset.UtcNow;
        var meta = new
        {
            format = "vzmodel",
            formatVersion = 1,
            nodeId,
            architecture = config.Architecture.ToString(),
            channelMode = config.ChannelMode == ChannelMode.Grayscale ? "Gray" : "Color",
            detectSmallObjects = config.DetectSmallObjects,
            numClasses,
            inputWidth = config.InputWidth,
            inputHeight = config.InputHeight,
            weightsFile = StudioFormat.ClassificationWeightsFileName,
            device = device.Resolved == ComputeDeviceMode.Cuda ? "CUDA" : "CPU",
            trainedUtc,
            epochsFinished = finished,
            pretrainedModelPath = config.PretrainedModelPath,
            fineTuneLrScale = config.FineTuneLrScale,
            partialLoadNote = PartialWeightLoad.DescribeFromNativeJson(result.Json)
        };
        JsonFileStore.Write(Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ModelMetaFileName), meta);
        ResumeCheckpointStore.Save(NodeDir(projectRoot, nodeId), new ResumeMetaDocument
        {
            NodeId = nodeId,
            Module = "classification",
            CompletedEpochs = finished,
            TargetEpochs = target,
            Seed = DetectionTrainingService.ReadSeedOrDefault(root, config.Seed),
            Device = meta.device,
            DeviceMode = DeviceModeName(config.DeviceMode),
            Architecture = config.Architecture.ToString(),
            WeightsFile = StudioFormat.ClassificationWeightsFileName,
            OptimizerFile = StudioFormat.ClassificationOptimizerFileName,
            Curves = curves.Points
        });

        var split = LoadSplitOrDefault(projectRoot, nodeId);
        var fp = $"{meta.architecture}|{meta.channelMode}|{meta.inputWidth}x{meta.inputHeight}|{finished}|{trainedUtc:O}";
        DatasetSplitService.ClearRecommendationsIfModelChanged(split, fp);
        SaveSplit(projectRoot, split);
    }

    private static string WriteSamples(string work, IReadOnlyList<ClassificationTrainSample> samples)
    {
        var sb = new StringBuilder();
        sb.Append("{\"samples\":[");
        for (int i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            var id = string.IsNullOrWhiteSpace(s.ImageId) ? i.ToString() : SegmentationService.ValidateId(s.ImageId, "影像識別碼");
            var imagePath = Path.Combine(work, id + ".rgb");
            File.WriteAllBytes(imagePath, s.Image);
            if (i > 0) sb.Append(',');
            sb.Append('{');
            sb.Append("\"width\":").Append(s.Width).Append(',');
            sb.Append("\"height\":").Append(s.Height).Append(',');
            sb.Append("\"channels\":").Append(s.Channels).Append(',');
            sb.Append("\"classId\":").Append(s.ClassId).Append(',');
            sb.Append("\"imagePath\":\"").Append(Escape(imagePath)).Append('"');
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

    private static string BuildTrainJson(ClassificationTrainConfig config, int numClasses, string dir, ComputeDeviceDecision device, bool usedPretrained = false, PartialWeightLoad.SourceStructure? source = null)
    {
        var g = config.Geometry;
        var p = config.Preprocess;
        int epochs = config.TrainMode == TrainMode.Resume && config.ExtraEpochs > 0 ? config.ExtraEpochs : config.Epochs;
        string trainMode = PretrainedTrainSupport.TrainModeName(config.TrainMode, usedPretrained);
        double lr = usedPretrained
            ? PretrainedWeightsLoader.ComputeEffectiveLearningRate(0.001, config.PretrainedModelPath, config.FineTuneLrScale)
            : 0.001;
        return $$"""
            {
              "architecture": "{{config.Architecture}}",
              "trainMode": "{{trainMode}}",
              "resume": {{(config.TrainMode == TrainMode.Resume ? "true" : "false")}},
              "channelMode": "{{(config.ChannelMode == ChannelMode.Grayscale ? "Gray" : "Color")}}",
              "epochs": {{epochs}},
              "batchSize": {{config.BatchSize}},
              "inputWidth": {{config.InputWidth}},
              "inputHeight": {{config.InputHeight}},
              "numClasses": {{numClasses}},
              "learningRate": {{lr.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}},
              "partialLoad": {{(usedPretrained ? "true" : "false")}},
              "pretrainedChannelMode": "{{Escape(source?.ChannelMode ?? "")}}",
              "pretrainedNumClasses": {{source?.NumClasses ?? 0}},
              "pretrainedArchitecture": "{{Escape(source?.Architecture ?? "")}}",
              "detectSmallObjects": {{(config.DetectSmallObjects ? "true" : "false")}},
              "contrastive": {{(config.ContrastiveLearning ? "true" : "false")}},
              "seed": {{config.Seed}},
              "deviceMode": "{{DeviceModeName(config.DeviceMode)}}",
              "cpuThreads": {{device.CpuThreads}},
              "weightsOut": "{{Escape(Path.Combine(dir, StudioFormat.ClassificationWeightsFileName))}}",
              "optimizerOut": "{{Escape(Path.Combine(dir, StudioFormat.ClassificationOptimizerFileName))}}",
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
        return PathGuard.ResolveInside(dir, image + StudioFormat.ClassificationPredictionSuffix, "分類推理快取檔名");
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
            throw new StudioException("找不到指定的分類節點。");
        if (!string.Equals(node.TypeId, TypeId, StringComparison.OrdinalIgnoreCase))
            throw new StudioException("只有分類節點可以訓練或推理。");
    }
}

/// <summary>分類訓練樣本。</summary>
public sealed class ClassificationTrainSample
{
    public string ImageId { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public int Channels { get; set; } = 3;
    public byte[] Image { get; set; } = [];
    public byte ClassId { get; set; }
    public byte[]? ReferenceImage { get; set; }
}
