using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Core.VlmDetection;

namespace VzAiStudio.Core.Training;

/// <summary>
/// VLM 檢測：雙軌推理、過濾重算、本機輕量微調、續訓與繼承上次模型。
/// 本機模型誠實標示為 LibTorch 輕量視覺提示微調，不是大型 Qwen／VLM 權重。
/// </summary>
public sealed class VlmTrainingService
{
    public const string TypeId = "vlm-detection";
    public const string LocalHonesty = "本機輕量視覺提示微調模型（LibTorch，非大型 Qwen/VLM 權重）";

    private readonly NativeSegmentationBridge _native;
    private readonly VlmOpenAiClient _vlm;
    private readonly string _settingsDirectory;

    public VlmTrainingService(NativeSegmentationBridge? native = null, VlmOpenAiClient? vlm = null, string? settingsDirectory = null)
    {
        _native = native ?? new NativeSegmentationBridge();
        _vlm = vlm ?? new VlmOpenAiClient();
        _settingsDirectory = settingsDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VzAiStudio");
        Directory.CreateDirectory(_settingsDirectory);
    }

    public NativeSegmentationBridge Native => _native;
    public VlmOpenAiClient Client => _vlm;

    public static string NodeDir(string projectRoot, string nodeId)
    {
        var safeId = SegmentationService.ValidateId(nodeId, "VLM 節點識別碼");
        return PathGuard.ResolveInside(ProjectLayout.ModelsDir(projectRoot), safeId, "VLM 節點識別碼");
    }

    public static string DeletedArchiveDir(string projectRoot, string nodeId)
    {
        var safeId = SegmentationService.ValidateId(nodeId, "VLM 節點識別碼");
        var dir = Path.Combine(ProjectLayout.TempDir(projectRoot), StudioFormat.DeletedModelsFolderName);
        return PathGuard.ResolveInside(dir, safeId, "已刪除 VLM 模型識別碼");
    }

    public void EnsureNodeDir(string projectRoot, string nodeId) => Directory.CreateDirectory(NodeDir(projectRoot, nodeId));

    public string SettingsPath => Path.Combine(_settingsDirectory, "vlm-endpoint-settings.json");

    public VlmEndpointSettings LoadEndpointSettings()
    {
        if (!File.Exists(SettingsPath))
            return new VlmEndpointSettings();
        try
        {
            var s = JsonFileStore.Read<VlmEndpointSettings>(SettingsPath, "VLM 端點設定");
            s.TimeoutSeconds = Math.Clamp(s.TimeoutSeconds <= 0 ? 60 : s.TimeoutSeconds, 5, 600);
            if (string.IsNullOrWhiteSpace(s.ApiKeyEnvironmentVariable))
                s.ApiKeyEnvironmentVariable = "VZ_VLM_API_KEY";
            return s;
        }
        catch
        {
            return new VlmEndpointSettings();
        }
    }

    public void SaveEndpointSettings(VlmEndpointSettings settings)
    {
        JsonFileStore.Write(SettingsPath, new VlmEndpointSettings
        {
            BaseUrl = settings.BaseUrl?.Trim() ?? "",
            ModelName = settings.ModelName?.Trim() ?? "",
            TimeoutSeconds = Math.Clamp(settings.TimeoutSeconds <= 0 ? 60 : settings.TimeoutSeconds, 5, 600),
            ApiKeyEnvironmentVariable = string.IsNullOrWhiteSpace(settings.ApiKeyEnvironmentVariable)
                ? "VZ_VLM_API_KEY"
                : settings.ApiKeyEnvironmentVariable.Trim()
        });
    }

    public VlmInferConfig LoadThresholdsOrDefault(string projectRoot, string nodeId)
    {
        var path = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ThresholdsFileName);
        if (!File.Exists(path))
        {
            var fallback = new VlmInferConfig();
            if (File.Exists(Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.VlmWeightsFileName)))
                fallback.Backend = VlmBackendKind.LocalLibTorchAdapter;
            return fallback;
        }
        var cfg = JsonFileStore.Read<VlmInferConfig>(path, "VLM 過濾檔");
        cfg.Clamp();
        return cfg;
    }

    public void SaveThresholds(string projectRoot, string nodeId, VlmInferConfig config)
    {
        config.Clamp();
        EnsureNodeDir(projectRoot, nodeId);
        JsonFileStore.Write(Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ThresholdsFileName), config);
    }

    public VlmPredictionCache? TryLoadPrediction(string projectRoot, string nodeId, string imageId)
    {
        var path = PredictionPath(projectRoot, nodeId, imageId);
        if (!File.Exists(path))
            return null;
        return JsonFileStore.Read<VlmPredictionCache>(path, "VLM 推理快取");
    }

    public void SavePrediction(string projectRoot, string nodeId, VlmPredictionCache cache)
    {
        var path = PredictionPath(projectRoot, nodeId, cache.ImageId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        JsonFileStore.Write(path, cache);
    }

    public List<VlmBox> RecalcFromCache(string projectRoot, string nodeId, string imageId, VlmInferConfig infer)
    {
        var cache = TryLoadPrediction(projectRoot, nodeId, imageId)
                    ?? throw new StudioException("沒有 VLM 推理快取，無法只改過濾重算。請先執行推理。");
        return VlmFilterEngine.Apply(cache.RawBoxes, infer);
    }

    public static void EnsureClassFilters(VlmInferConfig infer, VlmPalette palette)
    {
        infer.ClassFilters ??= [];
        foreach (var cls in palette.Classes)
        {
            if (infer.ClassFilters.All(f => f.ClassId != cls.Id))
                infer.ClassFilters.Add(new VlmClassFilter { ClassId = cls.Id, ScoreThreshold = 0.3 });
        }
    }

    public VlmEvalReport Evaluate(
        OpenProjectState project,
        string nodeId,
        VlmAnnotationDocument document,
        VlmInferConfig infer)
    {
        infer.Clamp();
        EnsureClassFilters(infer, document.Palette);
        var names = document.Palette.Classes.ToDictionary(c => c.Id, c => c.Name);
        var viewConverters = new ViewConverterService();
        var images = new List<VlmEvalImage>();
        foreach (var pair in document.Images)
        {
            var targets = UpstreamViewResolver.ResolveExecutionTargets(
                project.Flow, nodeId, pair.Key, vcId => viewConverters.PeekOrDefault(project.RootPath, vcId));
            foreach (var target in targets)
            {
                var cacheId = targets.Count == 1 ? pair.Key : UpstreamViewResolver.MakeSampleId(pair.Key, target.ViewId);
                var cache = TryLoadPrediction(project.RootPath, nodeId, cacheId);
                var gt = pair.Value.Views.TryGetValue(target.ViewId, out var view) ? view.Boxes : [];
                images.Add(new VlmEvalImage
                {
                    ImageId = cacheId,
                    FileName = targets.Count == 1 ? pair.Key : $"{pair.Key} [{target.DisplayText}]",
                    ElapsedMs = cache?.ElapsedMs ?? 0,
                    Error = cache?.Error,
                    GroundTruth = gt.Select(b => b.Clone()).ToList(),
                    Prediction = cache is null ? [] : VlmFilterEngine.Apply(cache.RawBoxes, infer)
                });
            }
        }

        return VlmEvaluationEngine.Evaluate(images, names, infer.EvalIouThreshold);
    }

    public NativeCallResult Train(
        OpenProjectState project,
        string nodeId,
        VlmTrainConfig config,
        VlmPalette palette,
        IReadOnlyList<VlmTrainSample> samples,
        Func<bool>? shouldStop = null,
        Action<int, int, double, double, double>? progress = null) =>
        config is null ? TrainCore(project, nodeId, config!, palette, samples!, shouldStop, progress) : ExternalData.TrainingProvenanceStore.Guard(project, () => NodeDir(project.RootPath, nodeId), config.TrainMode, config.InheritWeightsPath,
            (samples ?? []).Select(s => s.ImageId), () => TrainCore(project, nodeId, config!, palette, samples!, shouldStop, progress));

    private NativeCallResult TrainCore(
        OpenProjectState project,
        string nodeId,
        VlmTrainConfig config,
        VlmPalette palette,
        IReadOnlyList<VlmTrainSample> samples,
        Func<bool>? shouldStop = null,
        Action<int, int, double, double, double>? progress = null)
    {
        config.Clamp();
        RequireNode(project, nodeId);
        var ready = _native.EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        var probe = _native.Probe();
        var device = HardwareRuntime.ResolveTrain(config.DeviceMode, probe.CudaAvailable, false, config.CpuThreads);
        if (!device.Success)
            return new NativeCallResult { Success = false, Message = device.Message };
        if (samples.Count == 0)
            return new NativeCallResult { Success = false, Message = "沒有 VLM 微調訓練樣本。" };

        EnsureNodeDir(project.RootPath, nodeId);
        var dir = NodeDir(project.RootPath, nodeId);
        if (config.TrainMode == TrainMode.Resume &&
            !ResumeCheckpointStore.CanResume(dir, StudioFormat.VlmWeightsFileName, StudioFormat.VlmOptimizerFileName))
        {
            return new NativeCallResult { Success = false, Message = "找不到完整續訓檢查點（model.vzvlm.pt、optim.vzvlm.pt、resume-meta.json），無法繼續訓練。" };
        }

        var work = Path.Combine(ProjectLayout.TempDir(project.RootPath), "train-vlm-" + nodeId);
        Directory.CreateDirectory(work);
        var sampleJson = WriteSamples(work, samples);
        int numClasses = Math.Max(1, palette.Classes.Count);
        var json = BuildTrainJson(config!, palette, numClasses, dir, device);
        var result = NativeProgressLog.RunTrain(project, nodeId, "VLM 本機微調訓練", device, shouldStop,
            () => _native.TrainVlmAdapter(json, sampleJson, dir, shouldStop, progress));
        if (!result.Success || !NativeSegmentationBridge.DidSaveCheckpoint(result.Json))
            return result;
        PersistTrainResult(project.RootPath, nodeId, config, palette, result, device);
        return result;
    }

    public async Task<VlmInferResult> InferImageAsync(
        OpenProjectState project,
        string nodeId,
        string imageId,
        RgbImageBuffer image,
        VlmPalette palette,
        VlmInferConfig infer,
        CancellationToken cancellationToken = default)
    {
        RequireNode(project, nodeId);
        infer.Clamp();
        cancellationToken.ThrowIfCancellationRequested();
        VlmInferResult outcome;
        if (infer.Backend == VlmBackendKind.OpenAiCompatible)
        {
            var settings = LoadEndpointSettings();
            outcome = await _vlm.InferAsync(settings, palette, image, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            outcome = InferLocal(project, nodeId, image, palette, infer);
        }
        // 被取消的推理不覆寫先前的快取。
        cancellationToken.ThrowIfCancellationRequested();

        var cache = new VlmPredictionCache
        {
            ImageId = imageId,
            Width = image.Width,
            Height = image.Height,
            ElapsedMs = outcome.ElapsedMs,
            Backend = infer.Backend == VlmBackendKind.OpenAiCompatible ? "openai-compatible" : "local-libtorch-adapter",
            Honesty = outcome.Honesty,
            Error = outcome.Success ? null : outcome.Message,
            RawBoxes = outcome.Success ? outcome.Boxes : []
        };
        SavePrediction(project.RootPath, nodeId, cache);
        return outcome;
    }

    public NativeCallResult InferLocalRaw(OpenProjectState project, string nodeId, byte[] image, int width, int height, int channels, VlmPalette palette, VlmInferConfig infer)
    {
        var local = InferLocal(project, nodeId, new RgbImageBuffer(width, height, channels == 1 ? ExpandGray(image, width, height) : image), palette, infer);
        return new NativeCallResult
        {
            Success = local.Success,
            Message = local.Message,
            Json = JsonSerializer.Serialize(local.Boxes, JsonFinite.Compact)
        };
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
                if (!live.Contains(nodeId) && IsVlmModelDir(dir))
                    ArchiveDeletedNode(project.RootPath, nodeId);
            }
        }

        foreach (var nodeId in live)
            RestoreDeletedNode(project.RootPath, nodeId);
    }

    private static bool IsVlmModelDir(string dir)
    {
        if (File.Exists(Path.Combine(dir, StudioFormat.VlmWeightsFileName)) ||
            File.Exists(Path.Combine(dir, StudioFormat.VlmOptimizerFileName)) ||
            File.Exists(Path.Combine(dir, "inherit-meta.json")))
            return true;
        var pred = Path.Combine(dir, StudioFormat.PredictionsFolderName);
        return Directory.Exists(pred) && Directory.GetFiles(pred, "*" + StudioFormat.VlmPredictionSuffix).Length > 0;
    }

    public bool CanResume(string projectRoot, string nodeId) =>
        ResumeCheckpointStore.CanResume(NodeDir(projectRoot, nodeId), StudioFormat.VlmWeightsFileName, StudioFormat.VlmOptimizerFileName);

    public ResumeMetaDocument? TryLoadResumeMeta(string projectRoot, string nodeId)
    {
        var dir = NodeDir(projectRoot, nodeId);
        if (!File.Exists(Path.Combine(dir, StudioFormat.ResumeMetaFileName)))
            return null;
        return ResumeCheckpointStore.Load(dir);
    }

    private VlmInferResult InferLocal(OpenProjectState project, string nodeId, RgbImageBuffer image, VlmPalette palette, VlmInferConfig infer)
    {
        var result = new VlmInferResult { Honesty = LocalHonesty };
        var weights = Path.Combine(NodeDir(project.RootPath, nodeId), StudioFormat.VlmWeightsFileName);
        if (!File.Exists(weights))
        {
            result.Success = false;
            result.Message = "尚未完成本機輕量視覺提示微調，無法推理。請先訓練，或改用 OpenAI-compatible VLM 端點。";
            return result;
        }

        var ready = _native.EnsureReadyForCompute();
        if (!ready.Success)
        {
            result.Success = false;
            result.Message = ready.Message;
            return result;
        }

        var probe = _native.Probe();
        var device = HardwareRuntime.ResolveInfer(infer.DeviceMode, probe.CudaAvailable, false, infer.CpuThreads);
        if (!device.Success)
        {
            result.Success = false;
            result.Message = device.Message;
            return result;
        }

        var metaPath = Path.Combine(NodeDir(project.RootPath, nodeId), StudioFormat.ModelMetaFileName);
        int numClasses = Math.Max(1, palette.Classes.Count), iw = infer.InferSize, ih = infer.InferSize;
        string arch = "Simple";
        if (File.Exists(metaPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
            var root = doc.RootElement;
            numClasses = root.TryGetProperty("numClasses", out var nc) ? nc.GetInt32() : numClasses;
            iw = root.TryGetProperty("inputWidth", out var w) ? w.GetInt32() : iw;
            ih = root.TryGetProperty("inputHeight", out var h) ? h.GetInt32() : ih;
            arch = root.TryGetProperty("architecture", out var a) ? a.GetString() ?? "Simple" : "Simple";
        }

        var cfg = BuildInferJson(weights, arch, numClasses, iw, ih, infer, device, palette);
        var call = _native.InferVlmAdapter(cfg, image.Rgb, image.Width, image.Height, 3);
        result.Success = call.Success;
        result.Message = call.Message;
        if (!call.Success)
            return result;
        ParseBoxes(call.Json, palette, image.Width, image.Height, result);
        return result;
    }

    private void PersistTrainResult(string projectRoot, string nodeId, VlmTrainConfig config, VlmPalette palette, NativeCallResult result, ComputeDeviceDecision device)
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
                    ElapsedMs = p.TryGetProperty("elapsedMs", out var em) ? em.GetDouble() : 0
                });
            }
        }

        if (curves.Points.Count == 0)
            throw new StudioException("VLM 微調沒有產生真實曲線，已拒絕寫入假結果。");

        JsonFileStore.Write(Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.CurvesFileName), curves);
        int finished = root.TryGetProperty("epochsFinished", out var ef) ? ef.GetInt32() : curves.Points.Count;
        int target = root.TryGetProperty("targetEpochs", out var te) ? te.GetInt32() : config.Epochs;
        string inherit = root.TryGetProperty("inheritWeightsPath", out var ih) ? ih.GetString() ?? config.InheritWeightsPath : config.InheritWeightsPath;
        var meta = new
        {
            format = "vzmodel",
            formatVersion = 1,
            nodeId,
            module = "vlm-adapter",
            honesty = LocalHonesty,
            architecture = config.Architecture.ToString(),
            numClasses = palette.Classes.Count,
            inputWidth = config.InferSize,
            inputHeight = config.InferSize,
            weightsFile = StudioFormat.VlmWeightsFileName,
            inheritWeightsPath = inherit,
            inheritedTensors = root.TryGetProperty("inheritedTensors", out var it) ? it.GetInt32() : 0,
            device = device.Resolved == ComputeDeviceMode.Cuda ? "CUDA" : "CPU",
            trainedUtc = DateTimeOffset.UtcNow,
            epochsFinished = finished,
            classes = palette.Classes.Select(c => new { c.Id, c.Name, c.Prompt }).ToList()
        };
        JsonFileStore.Write(Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.ModelMetaFileName), meta);

        var resume = new ResumeMetaDocument
        {
            NodeId = nodeId,
            Module = "vlm-adapter",
            CompletedEpochs = finished,
            TargetEpochs = target,
            Seed = config.Seed,
            Device = meta.device,
            DeviceMode = DeviceModeName(config.DeviceMode),
            Architecture = config.Architecture.ToString(),
            WeightsFile = StudioFormat.VlmWeightsFileName,
            OptimizerFile = StudioFormat.VlmOptimizerFileName,
            Curves = curves.Points
        };
        ResumeCheckpointStore.Save(NodeDir(projectRoot, nodeId), resume);
        if (!string.IsNullOrWhiteSpace(inherit))
        {
            JsonFileStore.Write(Path.Combine(NodeDir(projectRoot, nodeId), "inherit-meta.json"), new
            {
                inheritWeightsPath = inherit,
                inheritedTensors = meta.inheritedTensors,
                recordedUtc = DateTimeOffset.UtcNow
            });
        }
    }

    private static void ParseBoxes(string json, VlmPalette palette, int width, int height, VlmInferResult result)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        var root = doc.RootElement;
        result.ElapsedMs = root.TryGetProperty("elapsedMs", out var e) ? e.GetDouble() : 0;
        if (root.TryGetProperty("honesty", out var h))
            result.Honesty = h.GetString() ?? result.Honesty;
        if (!root.TryGetProperty("boxes", out var boxes) || boxes.ValueKind != JsonValueKind.Array)
            return;
        foreach (var b in boxes.EnumerateArray())
        {
            var box = new VlmBox
            {
                ClassId = (byte)(b.TryGetProperty("classId", out var c) ? c.GetInt32() : 1),
                ClassName = b.TryGetProperty("className", out var n) ? n.GetString() ?? "" : "",
                Score = b.TryGetProperty("score", out var s) ? s.GetDouble() : 0,
                X = b.TryGetProperty("x", out var x) ? x.GetDouble() : 0,
                Y = b.TryGetProperty("y", out var y) ? y.GetDouble() : 0,
                Width = b.TryGetProperty("w", out var w) ? w.GetDouble() : 0,
                Height = b.TryGetProperty("h", out var hh) ? hh.GetDouble() : 0,
                Reason = b.TryGetProperty("reason", out var r) ? r.GetString() ?? "" : ""
            };
            if (string.IsNullOrWhiteSpace(box.ClassName))
                box.ClassName = palette.Classes.FirstOrDefault(p => p.Id == box.ClassId)?.Name ?? $"類別{box.ClassId}";
            box.ClampTo(width, height);
            result.Boxes.Add(box);
        }
    }

    private static string WriteSamples(string work, IReadOnlyList<VlmTrainSample> samples)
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
            File.WriteAllBytes(ignorePath, s.Ignore.Length == 0 ? new byte[s.Width * s.Height] : s.Ignore);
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
                    .Append(",\"className\":\"").Append(Escape(box.ClassName)).Append('"')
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

    private static string BuildTrainJson(VlmTrainConfig config, VlmPalette palette, int numClasses, string dir, ComputeDeviceDecision device)
    {
        int epochs = config.TrainMode == TrainMode.Resume && config.ExtraEpochs > 0 ? config.ExtraEpochs : config.Epochs;
        var inherit = string.IsNullOrWhiteSpace(config.InheritWeightsPath) ? "" : config.InheritWeightsPath;
        var classes = string.Join(",", palette.Classes.Select(c =>
            $"{{\"id\":{c.Id},\"name\":\"{Escape(c.Name)}\",\"prompt\":\"{Escape(c.Prompt)}\"}}"));
        return $$"""
            {
              "architecture": "{{config.Architecture}}",
              "trainMode": "{{config.TrainMode}}",
              "resume": {{(config.TrainMode == TrainMode.Resume ? "true" : "false")}},
              "channelMode": "Color",
              "epochs": {{epochs}},
              "batchSize": {{config.BatchSize}},
              "inputWidth": {{config.InferSize}},
              "inputHeight": {{config.InferSize}},
              "numClasses": {{numClasses}},
              "seed": {{config.Seed}},
              "deviceMode": "{{DeviceModeName(config.DeviceMode)}}",
              "cpuThreads": {{device.CpuThreads}},
              "weightsOut": "{{Escape(Path.Combine(dir, StudioFormat.VlmWeightsFileName))}}",
              "optimizerOut": "{{Escape(Path.Combine(dir, StudioFormat.VlmOptimizerFileName))}}",
              "inheritWeightsPath": "{{Escape(inherit)}}",
              "classes": [{{classes}}]
            }
            """;
    }

    private static string BuildInferJson(string weights, string arch, int numClasses, int iw, int ih, VlmInferConfig infer, ComputeDeviceDecision device, VlmPalette palette)
    {
        var classes = string.Join(",", palette.Classes.Select(c =>
            $"{{\"id\":{c.Id},\"name\":\"{Escape(c.Name)}\",\"prompt\":\"{Escape(c.Prompt)}\"}}"));
        return $$"""
            {
              "weights": "{{Escape(weights)}}",
              "architecture": "{{arch}}",
              "channelMode": "Color",
              "numClasses": {{numClasses}},
              "inputWidth": {{iw}},
              "inputHeight": {{ih}},
              "useFp16": false,
              "deviceMode": "{{DeviceModeName(infer.DeviceMode)}}",
              "cpuThreads": {{device.CpuThreads}},
              "scoreFloor": 0.05,
              "classes": [{{classes}}]
            }
            """;
    }

    private static string PredictionPath(string projectRoot, string nodeId, string imageId)
    {
        var image = SegmentationService.ValidateId(imageId, "影像識別碼");
        var dir = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.PredictionsFolderName);
        return PathGuard.ResolveInside(dir, image + StudioFormat.VlmPredictionSuffix, "VLM 推理快取檔名");
    }

    private static string DeviceModeName(ComputeDeviceMode mode) => mode switch
    {
        ComputeDeviceMode.Cuda => "cuda",
        ComputeDeviceMode.Cpu => "cpu",
        _ => "auto"
    };

    private static string Escape(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static byte[] ExpandGray(byte[] gray, int width, int height)
    {
        var rgb = new byte[width * height * 3];
        for (int i = 0; i < width * height && i < gray.Length; i++)
        {
            rgb[i * 3] = gray[i];
            rgb[i * 3 + 1] = gray[i];
            rgb[i * 3 + 2] = gray[i];
        }

        return rgb;
    }

    private static void RequireNode(OpenProjectState project, string nodeId)
    {
        var node = FlowGraph.FindNode(project.Flow, nodeId);
        if (node is null)
            throw new StudioException("找不到指定的 VLM 檢測節點。");
        if (!string.Equals(node.TypeId, TypeId, StringComparison.OrdinalIgnoreCase))
            throw new StudioException("只有 VLM 檢測節點可以訓練或推理。");
    }
}
