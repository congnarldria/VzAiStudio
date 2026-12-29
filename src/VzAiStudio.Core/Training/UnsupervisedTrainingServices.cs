using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.Training;

/// <summary>非監督分割訓練、續訓、推理快取與閾值重算。</summary>
public sealed class UnsupervisedSegTrainingService
{
    public const string TypeId = "unsuper-segment";
    private readonly NativeSegmentationBridge _native;

    public UnsupervisedSegTrainingService(NativeSegmentationBridge? native = null) =>
        _native = native ?? new NativeSegmentationBridge();

    public NativeSegmentationBridge Native => _native;

    public static string NodeDir(string projectRoot, string nodeId) =>
        PathGuard.ResolveInside(ProjectLayout.ModelsDir(projectRoot), SegmentationService.ValidateId(nodeId, "非監督分割節點識別碼"), "非監督分割節點識別碼");

    public static string DeletedArchiveDir(string projectRoot, string nodeId) =>
        PathGuard.ResolveInside(Path.Combine(ProjectLayout.TempDir(projectRoot), StudioFormat.DeletedModelsFolderName), SegmentationService.ValidateId(nodeId, "非監督分割節點識別碼"), "已刪除非監督分割模型識別碼");

    public UnsupervisedSegInferConfig LoadInferOrDefault(string projectRoot, string nodeId)
    {
        var path = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ThresholdsFileName);
        if (!File.Exists(path)) return new UnsupervisedSegInferConfig();
        var cfg = JsonFileStore.Read<UnsupervisedSegInferConfig>(path, "非監督分割推理參數");
        cfg.Clamp();
        return cfg;
    }

    public void SaveInfer(string projectRoot, string nodeId, UnsupervisedSegInferConfig config)
    {
        config.Clamp();
        Directory.CreateDirectory(NodeDir(projectRoot, nodeId));
        JsonFileStore.Write(Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ThresholdsFileName), config);
    }

    public UnsupervisedSegTrainConfig LoadTrainConfigOrDefault(string projectRoot, string nodeId)
    {
        var dir = NodeDir(projectRoot, nodeId);
        var path = Path.Combine(dir, StudioFormat.UnsuperSegTrainConfigFileName);
        if (File.Exists(path))
        {
            var cfg = JsonFileStore.Read<UnsupervisedSegTrainConfig>(path, "非監督分割訓練參數");
            cfg.Clamp();
            return cfg;
        }

        var fallback = new UnsupervisedSegTrainConfig();
        var metaPath = Path.Combine(dir, StudioFormat.ModelMetaFileName);
        if (File.Exists(metaPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
                var root = doc.RootElement;
                if (root.TryGetProperty("architecture", out var a))
                {
                    var arch = a.GetString() ?? "Simple";
                    if (string.Equals(arch, PatchCoreConfig.NativeArchitecture, StringComparison.OrdinalIgnoreCase))
                    {
                        fallback.ModelMode = UnsupervisedSegModelMode.PatchCore;
                        fallback.PatchCore = new PatchCoreConfig
                        {
                            Backbone = root.TryGetProperty("backbone", out var bb) ? bb.GetString() ?? PatchCoreConfig.ResNet18 : PatchCoreConfig.ResNet18,
                            CoresetRatio = root.TryGetProperty("coresetRatio", out var cr) ? cr.GetDouble() : 0.1
                        };
                        fallback.Clamp();
                    }
                    else if (string.Equals(arch, EfficientAdConfig.NativeArchitecture, StringComparison.OrdinalIgnoreCase))
                    {
                        fallback.ModelMode = UnsupervisedSegModelMode.EfficientAd;
                        fallback.EfficientAd = new EfficientAdConfig
                        {
                            ModelSize = root.TryGetProperty("modelSize", out var ms) ? ms.GetString() ?? EfficientAdConfig.Small : EfficientAdConfig.Small
                        };
                        fallback.Clamp();
                    }
                    else if (string.Equals(arch, "draem", StringComparison.OrdinalIgnoreCase))
                        fallback.ModelMode = UnsupervisedSegModelMode.Draem;
                    else if (string.Equals(arch, "Complex", StringComparison.OrdinalIgnoreCase))
                        fallback.Architecture = UnsupervisedArchitecture.Complex;
                }
            }
            catch (JsonException)
            {
            }
        }

        return fallback;
    }

    public void SaveTrainConfig(string projectRoot, string nodeId, UnsupervisedSegTrainConfig config)
    {
        config.Clamp();
        Directory.CreateDirectory(NodeDir(projectRoot, nodeId));
        JsonFileStore.Write(Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.UnsuperSegTrainConfigFileName), config);
    }

    public DatasetSplitDocument LoadSplitOrDefault(string projectRoot, string nodeId)
    {
        var path = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.SplitFileName);
        if (!File.Exists(path)) return new DatasetSplitDocument { NodeId = nodeId };
        var doc = JsonFileStore.Read<DatasetSplitDocument>(path, "資料劃分檔");
        doc.TrainImageIds ??= [];
        doc.TestImageIds ??= [];
        return doc;
    }

    public void SaveSplit(string projectRoot, DatasetSplitDocument document)
    {
        document.Format = StudioFormat.SplitFormatId;
        Directory.CreateDirectory(NodeDir(projectRoot, document.NodeId));
        JsonFileStore.Write(Path.Combine(NodeDir(projectRoot, document.NodeId), StudioFormat.SplitFileName), document);
    }

    public NativeCallResult Train(
        OpenProjectState project,
        string nodeId,
        UnsupervisedSegTrainConfig config,
        IReadOnlyList<UnsupervisedTrainSample> samples,
        IReadOnlyCollection<string>? trainIds = null,
        Func<bool>? shouldStop = null,
        Action<int, int, double, double, double>? progress = null) =>
        config is null ? TrainCore(project, nodeId, config!, samples!, trainIds, shouldStop, progress) : ExternalData.TrainingProvenanceStore.Guard(project, () => NodeDir(project.RootPath, nodeId), config.TrainMode, config.PretrainedModelPath,
            (trainIds is { Count: > 0 } ? (IEnumerable<string>)trainIds : (samples ?? []).Select(s => s.ImageId)), () => TrainCore(project, nodeId, config!, samples!, trainIds, shouldStop, progress));

    private NativeCallResult TrainCore(
        OpenProjectState project,
        string nodeId,
        UnsupervisedSegTrainConfig config,
        IReadOnlyList<UnsupervisedTrainSample> samples,
        IReadOnlyCollection<string>? trainIds = null,
        Func<bool>? shouldStop = null,
        Action<int, int, double, double, double>? progress = null)
    {
        config.Clamp();
        RequireNode(project, nodeId, TypeId, "非監督分割");
        var guard = UnsupervisedOkGuard.Evaluate(samples, trainIds);
        if (!guard.Allowed)
            return new NativeCallResult { Success = false, Message = guard.Message };
        var ready = _native.EnsureReadyForCompute();
        if (!ready.Success) return ready;
        var probe = _native.Probe();
        var device = HardwareRuntime.ResolveTrain(config.DeviceMode, probe.CudaAvailable, false, config.CpuThreads);
        if (!device.Success)
            return new NativeCallResult { Success = false, Message = device.Message };

        var dir = NodeDir(project.RootPath, nodeId);
        Directory.CreateDirectory(dir);
        var patch = config.ModelMode == UnsupervisedSegModelMode.PatchCore
            ? new PatchCoreSupport.Request(config.PatchCore!, config.ChannelMode, config.TrainMode, config.BatchSize, config.Seed, config.DeviceMode, config.Geometry, config.PretrainedModelPath)
            : null;
        var ead = config.ModelMode == UnsupervisedSegModelMode.EfficientAd
            ? new EfficientAdSupport.Request(config.EfficientAd!, config.ChannelMode, config.TrainMode, config.Epochs, config.BatchSize, config.Seed, config.DeviceMode, config.Geometry, config.PretrainedModelPath)
            : null;
        if (PatchCoreSupport.CheckBeforeTrain(patch, probe, config.TrainMode, Path.Combine(dir, StudioFormat.UnsuperSegWeightsFileName)) is { } blocked)
            return new NativeCallResult { Success = false, Message = blocked };
        if (EfficientAdSupport.CheckBeforeTrain(ead, probe, config.TrainMode, Path.Combine(dir, StudioFormat.UnsuperSegWeightsFileName)) is { } eadBlocked)
        {
            StudioLogService.Default.Error("EfficientAD 訓練", eadBlocked);
            return new NativeCallResult { Success = false, Message = eadBlocked };
        }
        SaveTrainConfig(project.RootPath, nodeId, config);
        if (config.TrainMode == TrainMode.Resume &&
            !ResumeCheckpointStore.CanResume(dir, StudioFormat.UnsuperSegWeightsFileName, StudioFormat.UnsuperSegOptimizerFileName))
        {
            return new NativeCallResult { Success = false, Message = "找不到完整續訓檢查點（model.vzuseg.pt、optim.vzuseg.pt、resume-meta.json），無法繼續訓練。" };
        }

        var work = Path.Combine(ProjectLayout.TempDir(project.RootPath), "train-useg-" + nodeId);
        Directory.CreateDirectory(work);
        var pretrained = PretrainedTrainSupport.PrepareIncremental(
            config.TrainMode, config.PretrainedModelPath,
            Path.Combine(dir, StudioFormat.UnsuperSegWeightsFileName), work);
        if (!pretrained.Success)
            return new NativeCallResult { Success = false, Message = pretrained.Message };
        try
        {
            var used = trainIds is null ? samples : samples.Where(s => trainIds.Contains(s.ImageId)).ToList();
            var trainJson = ead is not null ? EfficientAdSupport.BuildTrainJson(ead, used, Path.Combine(dir, StudioFormat.UnsuperSegWeightsFileName), device.CpuThreads)
                : patch is null ? BuildTrainJson(config, dir, device, pretrained.UsedPretrained)
                : PatchCoreSupport.BuildTrainJson(patch, used, Path.Combine(dir, StudioFormat.UnsuperSegWeightsFileName), device.CpuThreads);
            var trainTitle = ead is not null ? "EfficientAD 訓練" : patch is null ? "非監督分割訓練" : "PatchCore 建模";
            var result = NativeProgressLog.RunTrain(project, nodeId, trainTitle, device, shouldStop,
                () => _native.TrainUnsuperSeg(trainJson, WriteSamples(work, used), dir, shouldStop, progress));
            if (!result.Success || !NativeSegmentationBridge.DidSaveCheckpoint(result.Json)) return result;
            BestCheckpointStore.RetainAfterTrain(dir, StudioFormat.UnsuperSegWeightsFileName);
            Persist(project.RootPath, nodeId, config, result, device);
            return result;
        }
        finally
        {
            PretrainedWeightsLoader.CleanupIfTemporary(pretrained.Resolution);
        }
    }

    /// <summary>組出送給原生引擎的推理設定；工作站推理與流程匯出共用。</summary>
    internal static string BuildInferConfigJson(string projectRoot, string nodeId, string weights, UnsupervisedSegInferConfig infer, UnsupervisedSegTrainConfig? hint, ComputeDeviceDecision device)
    {
        int iw = hint?.InputWidth ?? 128, ih = hint?.InputHeight ?? 128;
        string arch = hint?.ResolveNativeArchitecture() ?? "Simple";
        string chMode = hint?.ChannelMode == ChannelMode.Grayscale ? "Gray" : "Color";
        bool logic = infer.LogicDefect || hint?.LogicDefect == true;
        int precision = hint?.MaxPrecision ?? 1;
        var metaPath = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ModelMetaFileName);
        if (File.Exists(metaPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
            var root = doc.RootElement;
            iw = root.TryGetProperty("inputWidth", out var w) ? w.GetInt32() : iw;
            ih = root.TryGetProperty("inputHeight", out var h) ? h.GetInt32() : ih;
            arch = root.TryGetProperty("architecture", out var a) ? a.GetString() ?? arch : arch;
            chMode = root.TryGetProperty("channelMode", out var cm) ? cm.GetString() ?? chMode : chMode;
            logic = root.TryGetProperty("logicDefect", out var ld) ? ld.GetBoolean() : logic;
            precision = root.TryGetProperty("maxPrecision", out var mp) ? mp.GetInt32() : precision;
        }

        var cfg = $$"""
            {
              "weights": "{{Escape(weights)}}",
              "architecture": "{{arch}}",
              "channelMode": "{{chMode}}",
              "logicDefect": {{(logic ? "true" : "false")}},
              "inputWidth": {{iw}},
              "inputHeight": {{ih}},
              "maxPrecision": {{precision}},
              "deviceMode": "{{DeviceModeName(infer.DeviceMode)}}",
              "cpuThreads": {{device.CpuThreads}}
            }
            """;
        return cfg;
    }

    public NativeCallResult InferImage(OpenProjectState project, string nodeId, string imageId, byte[] image, int width, int height, int channels, UnsupervisedSegInferConfig infer, UnsupervisedSegTrainConfig? hint = null)
    {
        RequireNode(project, nodeId, TypeId, "非監督分割");
        infer.Clamp();
        var weights = BestCheckpointStore.ResolveInferWeights(NodeDir(project.RootPath, nodeId), StudioFormat.UnsuperSegWeightsFileName);
        if (!File.Exists(weights))
            return new NativeCallResult { Success = false, Message = "尚未訓練非監督分割模型，無法推理。" };
        var ready = _native.EnsureReadyForCompute();
        if (!ready.Success) return ready;
        var probe = _native.Probe();
        var device = HardwareRuntime.ResolveInfer(infer.DeviceMode, probe.CudaAvailable, false, infer.CpuThreads);
        if (!device.Success)
            return new NativeCallResult { Success = false, Message = device.Message };

        var cfg = BuildInferConfigJson(project.RootPath, nodeId, weights, infer, hint, device);
        var scores = new float[width * height];
        var call = _native.InferUnsuperSeg(cfg, image, width, height, channels, scores);
        if (!call.Success) return call;
        double imageScore = 0, elapsed = 0;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Json) ? "{}" : call.Json);
            imageScore = doc.RootElement.TryGetProperty("imageScore", out var s) ? s.GetDouble() : scores.DefaultIfEmpty(0).Max();
            elapsed = doc.RootElement.TryGetProperty("elapsedMs", out var e) ? e.GetDouble() : 0;
        }
        catch (JsonException)
        {
            return new NativeCallResult { Success = false, Message = "非監督分割推理回傳 JSON 無法解析。" };
        }

        SaveScoreCache(project.RootPath, nodeId, new UnsupervisedScoreCache
        {
            ImageId = imageId,
            Width = width,
            Height = height,
            ImageScore = imageScore,
            ElapsedMs = elapsed,
            Scores = scores
        });
        return call;
    }

    public UnsupervisedScoreCache? TryLoadScoreCache(string projectRoot, string nodeId, string imageId)
    {
        var path = ScoreCachePath(projectRoot, nodeId, imageId);
        return File.Exists(path) ? JsonFileStore.Read<UnsupervisedScoreCache>(path, "非監督分割得分快取") : null;
    }

    public UnsupervisedSegPostResult RecalcFromCache(string projectRoot, string nodeId, string imageId, UnsupervisedSegInferConfig infer)
    {
        var cache = TryLoadScoreCache(projectRoot, nodeId, imageId)
            ?? throw new StudioException("尚無推理快取，請先執行推理。變更閾值不會重跑 GPU。");
        return UnsupervisedSegPostProcess.Apply(cache.Scores, cache.Width, cache.Height, infer);
    }

    public void ArchiveDeletedNode(string projectRoot, string nodeId)
    {
        var source = NodeDir(projectRoot, nodeId);
        if (!Directory.Exists(source)) return;
        var dest = DeletedArchiveDir(projectRoot, nodeId);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        if (Directory.Exists(dest)) Directory.Delete(dest, true);
        Directory.Move(source, dest);
    }

    public void RestoreDeletedNode(string projectRoot, string nodeId)
    {
        var archive = DeletedArchiveDir(projectRoot, nodeId);
        if (!Directory.Exists(archive)) return;
        Directory.CreateDirectory(ProjectLayout.ModelsDir(projectRoot));
        var dest = NodeDir(projectRoot, nodeId);
        if (Directory.Exists(dest)) Directory.Delete(dest, true);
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
                if (!live.Contains(nodeId) && File.Exists(Path.Combine(dir, StudioFormat.UnsuperSegWeightsFileName)))
                    ArchiveDeletedNode(project.RootPath, nodeId);
            }
        }

        foreach (var nodeId in live)
            RestoreDeletedNode(project.RootPath, nodeId);
    }

    private void Persist(string projectRoot, string nodeId, UnsupervisedSegTrainConfig config, NativeCallResult result, ComputeDeviceDecision device)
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
                    Epoch = p.TryGetProperty("epoch", out var e) ? e.GetInt32() : 0,
                    Loss = p.TryGetProperty("loss", out var l) ? l.GetDouble() : 0
                });
            }
        }

        JsonFileStore.Write(Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.CurvesFileName), curves);
        int finished = root.TryGetProperty("epochsFinished", out var ef) ? ef.GetInt32() : config.Epochs;
        ResumeCheckpointStore.Save(NodeDir(projectRoot, nodeId), new ResumeMetaDocument
        {
            NodeId = nodeId,
            Module = "unsuper-segment",
            CompletedEpochs = finished,
            TargetEpochs = root.TryGetProperty("targetEpochs", out var te) ? te.GetInt32() : finished,
            Seed = config.Seed,
            Device = device.Resolved == ComputeDeviceMode.Cuda ? "CUDA" : "CPU",
            DeviceMode = DeviceModeName(config.DeviceMode),
            Architecture = config.ResolveNativeArchitecture(),
            WeightsFile = StudioFormat.UnsuperSegWeightsFileName,
            OptimizerFile = StudioFormat.UnsuperSegOptimizerFileName,
            Curves = curves.Points
        });
    }

    public static void SaveScoreCache(string projectRoot, string nodeId, UnsupervisedScoreCache cache)
    {
        var dir = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.PredictionsFolderName);
        Directory.CreateDirectory(dir);
        JsonFileStore.Write(Path.Combine(dir, SegmentationService.ValidateId(cache.ImageId, "影像識別碼") + StudioFormat.UnsuperSegPredictionSuffix), cache);
    }

    public static string ScoreCachePath(string projectRoot, string nodeId, string imageId) =>
        Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.PredictionsFolderName, SegmentationService.ValidateId(imageId, "影像識別碼") + StudioFormat.UnsuperSegPredictionSuffix);

    private static string WriteSamples(string work, IReadOnlyList<UnsupervisedTrainSample> samples)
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
            sb.Append($"{{\"width\":{s.Width},\"height\":{s.Height},\"channels\":{s.Channels},\"imagePath\":\"{Escape(imagePath)}\"" + (s.Stride > 0 ? $",\"stride\":{s.Stride}" : "") + "}");
        }

        sb.Append("]}");
        return sb.ToString();
    }

    private static string BuildTrainJson(UnsupervisedSegTrainConfig config, string dir, ComputeDeviceDecision device, bool usedPretrained = false)
    {
        var g = config.Geometry;
        var p = config.Preprocess;
        int epochs = config.TrainMode == TrainMode.Resume && config.ExtraEpochs > 0 ? config.ExtraEpochs : config.Epochs;
        string trainMode = PretrainedTrainSupport.TrainModeName(config.TrainMode, usedPretrained);
        return $$"""
            {
              "architecture": "{{config.ResolveNativeArchitecture()}}",
              "trainMode": "{{trainMode}}",
              "resume": {{(config.TrainMode == TrainMode.Resume ? "true" : "false")}},
              "channelMode": "{{(config.ChannelMode == ChannelMode.Grayscale ? "Gray" : "Color")}}",
              "logicDefect": {{(config.LogicDefect ? "true" : "false")}},
              "tileTrain": {{(config.TileTrain ? "true" : "false")}},
              "maxPrecision": {{config.MaxPrecision}},
              "epochs": {{epochs}},
              "batchSize": {{config.BatchSize}},
              "inputWidth": {{config.InputWidth}},
              "inputHeight": {{config.InputHeight}},
              "seed": {{config.Seed}},
              "deviceMode": "{{DeviceModeName(config.DeviceMode)}}",
              "cpuThreads": {{device.CpuThreads}},
              "weightsOut": "{{Escape(Path.Combine(dir, StudioFormat.UnsuperSegWeightsFileName))}}",
              "optimizerOut": "{{Escape(Path.Combine(dir, StudioFormat.UnsuperSegOptimizerFileName))}}",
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

    internal static void RequireNode(OpenProjectState project, string nodeId, string typeId, string name)
    {
        var node = FlowGraph.FindNode(project.Flow, nodeId) ?? throw new StudioException($"找不到指定的{name}節點。");
        if (!string.Equals(node.TypeId, typeId, StringComparison.OrdinalIgnoreCase))
            throw new StudioException($"只有{name}節點可以執行此操作。");
    }

    internal static string DeviceModeName(ComputeDeviceMode mode) => mode switch
    {
        ComputeDeviceMode.Cuda => "cuda",
        ComputeDeviceMode.Cpu => "cpu",
        _ => "auto"
    };

    internal static string Escape(string path) => path.Replace("\\", "\\\\").Replace("\"", "\\\"");
}

/// <summary>非監督分類訓練、續訓、推理與 NG 閾值重算。</summary>
public sealed class UnsupervisedClsTrainingService
{
    public const string TypeId = "unsuper-classify";
    private readonly NativeSegmentationBridge _native;

    public UnsupervisedClsTrainingService(NativeSegmentationBridge? native = null) =>
        _native = native ?? new NativeSegmentationBridge();

    public NativeSegmentationBridge Native => _native;

    public static string NodeDir(string projectRoot, string nodeId) =>
        PathGuard.ResolveInside(ProjectLayout.ModelsDir(projectRoot), SegmentationService.ValidateId(nodeId, "非監督分類節點識別碼"), "非監督分類節點識別碼");

    /// <summary>讀取非監督分類訓練驗證切分。</summary>
    public DatasetSplitDocument LoadSplitOrDefault(string projectRoot, string nodeId) =>
        ModuleSplitStore.LoadOrDefault(NodeDir(projectRoot, nodeId), nodeId);

    /// <summary>寫入非監督分類訓練驗證切分。</summary>
    public void SaveSplit(string projectRoot, DatasetSplitDocument document) =>
        ModuleSplitStore.Save(NodeDir(projectRoot, document.NodeId), document);

    public static string DeletedArchiveDir(string projectRoot, string nodeId) =>
        PathGuard.ResolveInside(Path.Combine(ProjectLayout.TempDir(projectRoot), StudioFormat.DeletedModelsFolderName), SegmentationService.ValidateId(nodeId, "非監督分類節點識別碼"), "已刪除非監督分類模型識別碼");

    public UnsupervisedClsInferConfig LoadInferOrDefault(string projectRoot, string nodeId)
    {
        var path = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ThresholdsFileName);
        if (!File.Exists(path)) return new UnsupervisedClsInferConfig();
        var cfg = JsonFileStore.Read<UnsupervisedClsInferConfig>(path, "非監督分類推理參數");
        cfg.Clamp();
        return cfg;
    }

    public void SaveInfer(string projectRoot, string nodeId, UnsupervisedClsInferConfig config)
    {
        config.Clamp();
        Directory.CreateDirectory(NodeDir(projectRoot, nodeId));
        JsonFileStore.Write(Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ThresholdsFileName), config);
    }

    public NativeCallResult Train(
        OpenProjectState project,
        string nodeId,
        UnsupervisedClsTrainConfig config,
        IReadOnlyList<UnsupervisedTrainSample> samples,
        IReadOnlyCollection<string>? trainIds = null,
        Func<bool>? shouldStop = null,
        Action<int, int, double, double, double>? progress = null) =>
        config is null ? TrainCore(project, nodeId, config!, samples!, trainIds, shouldStop, progress) : ExternalData.TrainingProvenanceStore.Guard(project, () => NodeDir(project.RootPath, nodeId), config.TrainMode, config.PretrainedModelPath,
            (trainIds is { Count: > 0 } ? (IEnumerable<string>)trainIds : (samples ?? []).Select(s => s.ImageId)), () => TrainCore(project, nodeId, config!, samples!, trainIds, shouldStop, progress));

    private NativeCallResult TrainCore(
        OpenProjectState project,
        string nodeId,
        UnsupervisedClsTrainConfig config,
        IReadOnlyList<UnsupervisedTrainSample> samples,
        IReadOnlyCollection<string>? trainIds = null,
        Func<bool>? shouldStop = null,
        Action<int, int, double, double, double>? progress = null)
    {
        config.Clamp();
        UnsupervisedSegTrainingService.RequireNode(project, nodeId, TypeId, "非監督分類");
        var guard = UnsupervisedOkGuard.Evaluate(samples, trainIds);
        if (!guard.Allowed)
            return new NativeCallResult { Success = false, Message = guard.Message };
        var ready = _native.EnsureReadyForCompute();
        if (!ready.Success) return ready;
        var probe = _native.Probe();
        var device = HardwareRuntime.ResolveTrain(config.DeviceMode, probe.CudaAvailable, false, config.CpuThreads);
        if (!device.Success)
            return new NativeCallResult { Success = false, Message = device.Message };
        var dir = NodeDir(project.RootPath, nodeId);
        Directory.CreateDirectory(dir);
        var patch = config.PatchCore is null ? null
            : new PatchCoreSupport.Request(config.PatchCore, config.ChannelMode, config.TrainMode, config.BatchSize, config.Seed, config.DeviceMode, config.Geometry, config.PretrainedModelPath);
        var ead = config.EfficientAd is null ? null
            : new EfficientAdSupport.Request(config.EfficientAd, config.ChannelMode, config.TrainMode, config.Epochs, config.BatchSize, config.Seed, config.DeviceMode, config.Geometry, config.PretrainedModelPath);
        if (PatchCoreSupport.CheckBeforeTrain(patch, probe, config.TrainMode, Path.Combine(dir, StudioFormat.UnsuperClsWeightsFileName)) is { } blocked)
            return new NativeCallResult { Success = false, Message = blocked };
        if (EfficientAdSupport.CheckBeforeTrain(ead, probe, config.TrainMode, Path.Combine(dir, StudioFormat.UnsuperClsWeightsFileName)) is { } eadBlocked)
        {
            StudioLogService.Default.Error("EfficientAD 訓練", eadBlocked);
            return new NativeCallResult { Success = false, Message = eadBlocked };
        }
        if (config.TrainMode == TrainMode.Resume &&
            !ResumeCheckpointStore.CanResume(dir, StudioFormat.UnsuperClsWeightsFileName, StudioFormat.UnsuperClsOptimizerFileName))
        {
            return new NativeCallResult { Success = false, Message = "找不到完整續訓檢查點（model.vzucls.pt、optim.vzucls.pt、resume-meta.json），無法繼續訓練。" };
        }

        var work = Path.Combine(ProjectLayout.TempDir(project.RootPath), "train-ucls-" + nodeId);
        Directory.CreateDirectory(work);
        var pretrained = PretrainedTrainSupport.PrepareIncremental(
            config.TrainMode, config.PretrainedModelPath,
            Path.Combine(dir, StudioFormat.UnsuperClsWeightsFileName), work);
        if (!pretrained.Success)
            return new NativeCallResult { Success = false, Message = pretrained.Message };
        try
        {
        var used = trainIds is null ? samples : samples.Where(s => trainIds.Contains(s.ImageId)).ToList();
        int epochs = config.TrainMode == TrainMode.Resume && config.ExtraEpochs > 0 ? config.ExtraEpochs : config.Epochs;
        string trainMode = PretrainedTrainSupport.TrainModeName(config.TrainMode, pretrained.UsedPretrained);
        var json = $$"""
            {
              "architecture": "{{config.Architecture}}",
              "trainMode": "{{trainMode}}",
              "resume": {{(config.TrainMode == TrainMode.Resume ? "true" : "false")}},
              "channelMode": "{{(config.ChannelMode == ChannelMode.Grayscale ? "Gray" : "Color")}}",
              "epochs": {{epochs}},
              "batchSize": {{config.BatchSize}},
              "inputWidth": {{config.InputWidth}},
              "inputHeight": {{config.InputHeight}},
              "seed": {{config.Seed}},
              "deviceMode": "{{UnsupervisedSegTrainingService.DeviceModeName(config.DeviceMode)}}",
              "cpuThreads": {{device.CpuThreads}},
              "weightsOut": "{{UnsupervisedSegTrainingService.Escape(Path.Combine(dir, StudioFormat.UnsuperClsWeightsFileName))}}",
              "optimizerOut": "{{UnsupervisedSegTrainingService.Escape(Path.Combine(dir, StudioFormat.UnsuperClsOptimizerFileName))}}",
              "geometry": { "flipVertical": {{(config.Geometry.FlipVertical ? "true" : "false")}}, "flipHorizontal": {{(config.Geometry.FlipHorizontal ? "true" : "false")}} },
              "preprocess": { "lighting": {{config.Preprocess.Lighting.ToString(System.Globalization.CultureInfo.InvariantCulture)}} }
            }
            """;
        if (ead is not null)
            json = EfficientAdSupport.BuildTrainJson(ead, used, Path.Combine(dir, StudioFormat.UnsuperClsWeightsFileName), device.CpuThreads);
        else if (patch is not null)
            json = PatchCoreSupport.BuildTrainJson(patch, used, Path.Combine(dir, StudioFormat.UnsuperClsWeightsFileName), device.CpuThreads);
        var trainTitle = ead is not null ? "EfficientAD 訓練" : patch is null ? "非監督分類訓練" : "PatchCore 建模";
        var result = NativeProgressLog.RunTrain(project, nodeId, trainTitle, device, shouldStop,
            () => _native.TrainUnsuperCls(json, WriteSamples(work, used), dir, shouldStop, progress));
        if (!result.Success || !NativeSegmentationBridge.DidSaveCheckpoint(result.Json)) return result;
        BestCheckpointStore.RetainAfterTrain(dir, StudioFormat.UnsuperClsWeightsFileName);
        Persist(project.RootPath, nodeId, config, result, device);
        return result;
        }
        finally
        {
            PretrainedWeightsLoader.CleanupIfTemporary(pretrained.Resolution);
        }
    }

    /// <summary>組出送給原生引擎的推理設定；工作站推理與流程匯出共用。</summary>
    internal static string BuildInferConfigJson(string projectRoot, string nodeId, string weights, UnsupervisedClsInferConfig infer, UnsupervisedClsTrainConfig? hint, ComputeDeviceDecision device)
    {
        int iw = hint?.InputWidth ?? 128, ih = hint?.InputHeight ?? 128;
        string arch = hint?.ResolveNativeArchitecture() ?? "Simple";
        // 架構與輸入尺寸以訓練寫入的 model-meta.json 為準；Complex 架構的通道數與 Simple 不同，錯配會導致載入權重失敗。
        var metaPath = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ModelMetaFileName);
        if (File.Exists(metaPath))
        {
            using var metaDoc = JsonDocument.Parse(File.ReadAllText(metaPath));
            var metaRoot = metaDoc.RootElement;
            if (metaRoot.TryGetProperty("inputWidth", out var mw) && mw.TryGetInt32(out var mwv) && mwv >= 32) iw = mwv;
            if (metaRoot.TryGetProperty("inputHeight", out var mh) && mh.TryGetInt32(out var mhv) && mhv >= 32) ih = mhv;
            if (metaRoot.TryGetProperty("architecture", out var ma) && ma.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ma.GetString()))
                arch = ma.GetString()!;
        }
        var cfg = $$"""
            {
              "weights": "{{UnsupervisedSegTrainingService.Escape(weights)}}",
              "architecture": "{{arch}}",
              "inputWidth": {{iw}},
              "inputHeight": {{ih}},
              "ngThreshold": {{infer.NgThreshold.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
              "autoRadius": {{(infer.AutoDefectRadius ? "true" : "false")}},
              "defectRadius": {{infer.DefectRadius.ToString(System.Globalization.CultureInfo.InvariantCulture)}},
              "deviceMode": "{{UnsupervisedSegTrainingService.DeviceModeName(infer.DeviceMode)}}",
              "cpuThreads": {{device.CpuThreads}},
              "centerPath": "{{UnsupervisedSegTrainingService.Escape(Path.Combine(NodeDir(projectRoot, nodeId), "latent-center.json"))}}"
            }
            """;
        return cfg;
    }

    public NativeCallResult InferImage(OpenProjectState project, string nodeId, string imageId, byte[] image, int width, int height, int channels, UnsupervisedClsInferConfig infer, UnsupervisedClsTrainConfig? hint = null)
    {
        UnsupervisedSegTrainingService.RequireNode(project, nodeId, TypeId, "非監督分類");
        infer.Clamp();
        var weights = BestCheckpointStore.ResolveInferWeights(NodeDir(project.RootPath, nodeId), StudioFormat.UnsuperClsWeightsFileName);
        if (!File.Exists(weights))
            return new NativeCallResult { Success = false, Message = "尚未訓練非監督分類模型，無法推理。" };
        var ready = _native.EnsureReadyForCompute();
        if (!ready.Success) return ready;
        var probe = _native.Probe();
        var device = HardwareRuntime.ResolveInfer(infer.DeviceMode, probe.CudaAvailable, false, infer.CpuThreads);
        if (!device.Success)
            return new NativeCallResult { Success = false, Message = device.Message };
        var cfg = BuildInferConfigJson(project.RootPath, nodeId, weights, infer, hint, device);
        var heat = new float[width * height];
        var call = _native.InferUnsuperCls(cfg, image, width, height, channels, heat);
        if (!call.Success) return call;
        var pred = new UnsupervisedClsPrediction { ImageId = imageId };
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Json) ? "{}" : call.Json);
            var root = doc.RootElement;
            pred.Score = root.TryGetProperty("score", out var s) ? s.GetDouble() : 0;
            pred.Judgment = pred.Score >= infer.NgThreshold ? "NG" : "OK";
            pred.DefectRadius = root.TryGetProperty("defectRadius", out var r) ? r.GetDouble() : infer.DefectRadius;
            pred.ElapsedMs = root.TryGetProperty("elapsedMs", out var e) ? e.GetDouble() : 0;
        }
        catch (JsonException)
        {
            return new NativeCallResult { Success = false, Message = "非監督分類推理回傳 JSON 無法解析。" };
        }

        var dir = Path.Combine(NodeDir(project.RootPath, nodeId), StudioFormat.PredictionsFolderName);
        Directory.CreateDirectory(dir);
        JsonFileStore.Write(Path.Combine(dir, SegmentationService.ValidateId(imageId, "影像識別碼") + StudioFormat.UnsuperClsPredictionSuffix), pred);
        return call;
    }

    public UnsupervisedClsPrediction? TryLoadPrediction(string projectRoot, string nodeId, string imageId)
    {
        var path = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.PredictionsFolderName, SegmentationService.ValidateId(imageId, "影像識別碼") + StudioFormat.UnsuperClsPredictionSuffix);
        return File.Exists(path) ? JsonFileStore.Read<UnsupervisedClsPrediction>(path, "非監督分類推理快取") : null;
    }

    public void ArchiveDeletedNode(string projectRoot, string nodeId)
    {
        var source = NodeDir(projectRoot, nodeId);
        if (!Directory.Exists(source)) return;
        var dest = DeletedArchiveDir(projectRoot, nodeId);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        if (Directory.Exists(dest)) Directory.Delete(dest, true);
        Directory.Move(source, dest);
    }

    public void RestoreDeletedNode(string projectRoot, string nodeId)
    {
        var archive = DeletedArchiveDir(projectRoot, nodeId);
        if (!Directory.Exists(archive)) return;
        Directory.CreateDirectory(ProjectLayout.ModelsDir(projectRoot));
        var dest = NodeDir(projectRoot, nodeId);
        if (Directory.Exists(dest)) Directory.Delete(dest, true);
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
                if (!live.Contains(nodeId) && File.Exists(Path.Combine(dir, StudioFormat.UnsuperClsWeightsFileName)))
                    ArchiveDeletedNode(project.RootPath, nodeId);
            }
        }

        foreach (var nodeId in live)
            RestoreDeletedNode(project.RootPath, nodeId);
    }

    private void Persist(string projectRoot, string nodeId, UnsupervisedClsTrainConfig config, NativeCallResult result, ComputeDeviceDecision device)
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
                    Epoch = p.TryGetProperty("epoch", out var e) ? e.GetInt32() : 0,
                    Loss = p.TryGetProperty("loss", out var l) ? l.GetDouble() : 0
                });
            }
        }

        JsonFileStore.Write(Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.CurvesFileName), curves);
        int finished = root.TryGetProperty("epochsFinished", out var ef) ? ef.GetInt32() : config.Epochs;
        ResumeCheckpointStore.Save(NodeDir(projectRoot, nodeId), new ResumeMetaDocument
        {
            NodeId = nodeId,
            Module = "unsuper-classify",
            CompletedEpochs = finished,
            TargetEpochs = root.TryGetProperty("targetEpochs", out var te) ? te.GetInt32() : finished,
            Seed = config.Seed,
            Device = device.Resolved == ComputeDeviceMode.Cuda ? "CUDA" : "CPU",
            DeviceMode = UnsupervisedSegTrainingService.DeviceModeName(config.DeviceMode),
            Architecture = config.ResolveNativeArchitecture(),
            WeightsFile = StudioFormat.UnsuperClsWeightsFileName,
            OptimizerFile = StudioFormat.UnsuperClsOptimizerFileName,
            Curves = curves.Points
        });
    }

    private static string WriteSamples(string work, IReadOnlyList<UnsupervisedTrainSample> samples)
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
            sb.Append($"{{\"width\":{s.Width},\"height\":{s.Height},\"channels\":{s.Channels},\"imagePath\":\"{UnsupervisedSegTrainingService.Escape(imagePath)}\"" + (s.Stride > 0 ? $",\"stride\":{s.Stride}" : "") + "}");
        }

        sb.Append("]}");
        return sb.ToString();
    }
}

