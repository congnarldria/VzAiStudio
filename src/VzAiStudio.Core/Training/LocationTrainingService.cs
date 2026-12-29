using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.Training;

/// <summary>定位／裝配檢查共用關鍵點模型訓練。無 LibTorch 時誠實失敗。</summary>
public sealed class LocationTrainingService
{
    private readonly NativeSegmentationBridge _native;
    public LocationTrainingService(NativeSegmentationBridge? native = null) => _native = native ?? new NativeSegmentationBridge();
    public NativeSegmentationBridge Native => _native;

    public static string NodeDir(string projectRoot, string nodeId) =>
        PathGuard.ResolveInside(ProjectLayout.ModelsDir(projectRoot), SegmentationService.ValidateId(nodeId, "定位節點識別碼"), "定位節點識別碼");

    public NativeCallResult Train(OpenProjectState project, string nodeId, LocationTrainConfig config, IReadOnlyList<LocationTrainSample> samples, Func<bool>? shouldStop = null, Action<int, int, double, double, double>? progress = null) =>
        config is null ? TrainCore(project, nodeId, config!, samples!, shouldStop, progress) : ExternalData.TrainingProvenanceStore.Guard(project, () => NodeDir(project.RootPath, nodeId), config.TrainMode, config.PretrainedModelPath,
            (samples ?? []).Select(s => s.ImageId), () => TrainCore(project, nodeId, config!, samples!, shouldStop, progress));

    private NativeCallResult TrainCore(OpenProjectState project, string nodeId, LocationTrainConfig config, IReadOnlyList<LocationTrainSample> samples, Func<bool>? shouldStop = null, Action<int, int, double, double, double>? progress = null)
    {
        config.Clamp();
        var ready = _native.EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        if (samples.Count == 0)
            return new NativeCallResult { Success = false, Message = "沒有定位訓練樣本。" };
        var probe = _native.Probe();
        var device = HardwareRuntime.ResolveTrain(config.DeviceMode, probe.CudaAvailable, false, config.CpuThreads);
        if (!device.Success)
            return new NativeCallResult { Success = false, Message = device.Message };
        var dir = NodeDir(project.RootPath, nodeId);
        Directory.CreateDirectory(dir);
        if (config.TrainMode == TrainMode.Resume &&
            !ResumeCheckpointStore.CanResume(dir, StudioFormat.LocationWeightsFileName, StudioFormat.LocationOptimizerFileName))
        {
            return new NativeCallResult
            {
                Success = false,
                Message = "找不到完整續訓檢查點（model.vzloc.pt、optim.vzloc.pt、resume-meta.json），無法繼續訓練。"
            };
        }
        var work = Path.Combine(dir, "train-cache");
        Directory.CreateDirectory(work);
        var pretrained = PretrainedTrainSupport.PrepareIncremental(
            config.TrainMode, config.PretrainedModelPath,
            Path.Combine(dir, StudioFormat.LocationWeightsFileName), work);
        if (!pretrained.Success)
            return new NativeCallResult { Success = false, Message = pretrained.Message };
        try
        {
            var samplesJson = WriteSamples(work, samples);
            int maxSide = config.AutoMaxSide ? 256 : config.MaxSide;
            var json = BuildTrainJson(config!, samples, maxSide, dir, device, pretrained.UsedPretrained);
            var result = NativeProgressLog.RunTrain(project, nodeId, "定位訓練", device, shouldStop,
                () => _native.TrainLocation(json, samplesJson, dir, shouldStop, progress));
            if (result.Success && NativeSegmentationBridge.DidSaveCheckpoint(result.Json))
            {
                BestCheckpointStore.RetainAfterTrain(dir, StudioFormat.LocationWeightsFileName);
                Persist(dir, nodeId, config, result, device);
                RecordChannelMode(dir, config);
                var split = LoadSplitOrDefault(project.RootPath, nodeId);
                SaveSplit(project.RootPath, split);
            }
            return result;
        }
        finally
        {
            PretrainedWeightsLoader.CleanupIfTemporary(pretrained.Resolution);
        }
    }

    /// <summary>讀取定位／裝配節點的訓練驗證切分。</summary>
    public DatasetSplitDocument LoadSplitOrDefault(string projectRoot, string nodeId) =>
        ModuleSplitStore.LoadOrDefault(NodeDir(projectRoot, nodeId), nodeId);

    /// <summary>寫入定位／裝配節點的訓練驗證切分。</summary>
    public void SaveSplit(string projectRoot, DatasetSplitDocument document) =>
        ModuleSplitStore.Save(NodeDir(projectRoot, document.NodeId), document);

    public NativeCallResult Infer(string projectRoot, string nodeId, LocationTrainConfig train, LocationInferConfig infer, byte[] image, int width, int height, int channels)
    {
        infer.Clamp();
        var probe = _native.Probe();
        var device = HardwareRuntime.ResolveInfer(infer.DeviceMode, probe.CudaAvailable, false, infer.CpuThreads);
        if (!device.Success)
            return new NativeCallResult { Success = false, Message = device.Message };
        var cfg = BuildInferConfigJson(projectRoot, nodeId, train, infer, device);
        return _native.InferLocation(cfg, image, width, height, channels);
    }

    /// <summary>
    /// 組合定位推理 JSON 設定，優先讀取訓練產生的 model-meta.json（架構、角度/尺寸預測旗標、類別數與輸入尺寸），
    /// 避免一鍵推理或 SDK 傳入預設 LocationTrainConfig 時與實際訓練權重維度不一致。
    /// </summary>
    public static string BuildInferConfigJson(string projectRoot, string nodeId, LocationTrainConfig train, LocationInferConfig infer, ComputeDeviceDecision device)
    {
        var nodeDir = NodeDir(projectRoot, nodeId);
        var weights = BestCheckpointStore.ResolveInferWeights(nodeDir, StudioFormat.LocationWeightsFileName);
        var metaPath = Path.Combine(nodeDir, StudioFormat.ModelMetaFileName);

        string arch = train.NetworkKind == LocationNetworkKind.HighPrecision ? "HighPrecision" : "Fast";
        bool predictAngle = train.PredictAngle;
        bool predictSize = train.PredictSize;
        int numClasses = 8;
        int inputWidth = 128;
        int inputHeight = 128;
        string channelMode = train.ChannelMode == ChannelMode.Grayscale ? "Gray" : "Color";

        if (File.Exists(metaPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
            var root = doc.RootElement;
            if (root.TryGetProperty("architecture", out var a) && a.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(a.GetString()))
                arch = a.GetString()!;
            if (root.TryGetProperty("predictAngle", out var pa) && (pa.ValueKind == JsonValueKind.True || pa.ValueKind == JsonValueKind.False))
                predictAngle = pa.GetBoolean();
            if (root.TryGetProperty("predictSize", out var ps) && (ps.ValueKind == JsonValueKind.True || ps.ValueKind == JsonValueKind.False))
                predictSize = ps.GetBoolean();
            if (root.TryGetProperty("numClasses", out var nc) && nc.TryGetInt32(out var ncVal) && ncVal > 0)
                numClasses = ncVal;
            if (root.TryGetProperty("inputWidth", out var iw) && iw.TryGetInt32(out var iwVal) && iwVal >= 32)
                inputWidth = iwVal;
            if (root.TryGetProperty("inputHeight", out var ih) && ih.TryGetInt32(out var ihVal) && ihVal >= 32)
                inputHeight = ihVal;
            if (root.TryGetProperty("channelMode", out var chm) && chm.ValueKind == JsonValueKind.String)
                channelMode = DetectionTrainingService.IsGrayChannel(chm.GetString()) ? "Gray" : "Color";
        }

        var mode = device.Resolved == ComputeDeviceMode.Cpu ? "cpu" : device.Resolved == ComputeDeviceMode.Cuda ? "cuda" : "auto";
        return $"{{\"weights\":\"{weights.Replace("\\", "\\\\")}\",\"architecture\":\"{arch}\",\"predictAngle\":{(predictAngle ? "true" : "false")},\"predictSize\":{(predictSize ? "true" : "false")},\"channelMode\":\"{channelMode}\",\"numClasses\":{numClasses},\"inputWidth\":{inputWidth},\"inputHeight\":{inputHeight},\"deviceMode\":\"{mode}\",\"cpuThreads\":{device.CpuThreads},\"scoreFloor\":{infer.ConfidenceThreshold.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"searchDensity\":{infer.SearchDensity.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}";
    }

    /// <summary>原生定位 model-meta.json 未記錄通道模式；訓練成功後補寫 channelMode，讓灰階模型推理時建立相同輸入通道數的網路。</summary>
    private static void RecordChannelMode(string dir, LocationTrainConfig config)
    {
        var metaPath = Path.Combine(dir, StudioFormat.ModelMetaFileName);
        if (!File.Exists(metaPath))
            return;
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(metaPath)) as System.Text.Json.Nodes.JsonObject;
            if (node is null)
                return;
            node["channelMode"] = config.ChannelMode == ChannelMode.Grayscale ? "Gray" : "Color";
            File.WriteAllText(metaPath, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (JsonException)
        {
            // model-meta.json 無法解析時不改寫，推理沿用彩色預設。
        }
    }

    /// <summary>定位推理快取路徑：models/{nodeId}/predictions/{imageId}.vzlocprd.json。</summary>
    public static string PredictionPath(string projectRoot, string nodeId, string imageId)
    {
        var dir = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.PredictionsFolderName);
        return PathGuard.ResolveInside(dir, SegmentationService.ValidateId(imageId, "影像識別碼") + StudioFormat.LocationPredictionSuffix, "定位推理快取檔名");
    }

    /// <summary>讀取指定影像的定位推理快取；沒有快取時回傳 null。</summary>
    public LocationPredictionCache? TryLoadPrediction(string projectRoot, string nodeId, string imageId)
    {
        var path = PredictionPath(projectRoot, nodeId, imageId);
        if (!File.Exists(path))
            return null;
        var cache = JsonFileStore.Read<LocationPredictionCache>(path, "定位推理快取");
        cache.RawPoints ??= [];
        cache.Poses ??= [];
        return cache;
    }

    /// <summary>寫入指定影像的定位推理快取。</summary>
    public void SavePrediction(string projectRoot, string nodeId, LocationPredictionCache cache)
    {
        var path = PredictionPath(projectRoot, nodeId, cache.ImageId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        JsonFileStore.Write(path, cache);
    }

    /// <summary>
    /// 對指定影像執行定位推理，成功時把真實推理點寫入該影像的推理快取，
    /// 供標注視窗「保存測試結果為標注」讀取。失敗時不寫入、不覆蓋舊快取。
    /// </summary>
    public NativeCallResult InferImage(string projectRoot, string nodeId, string imageId, LocationTrainConfig train, LocationInferConfig infer, byte[] image, int width, int height, int channels)
    {
        var result = Infer(projectRoot, nodeId, train, infer, image, width, height, channels);
        if (result.Success)
            SavePrediction(projectRoot, nodeId, ParseLocationCache(imageId, result.Json));
        return result;
    }

    /// <summary>解析原生定位推理 JSON（points：classId、score、x、y、angleDeg、w、h）。</summary>
    public static LocationPredictionCache ParseLocationCache(string imageId, string json)
    {
        var cache = new LocationPredictionCache { ImageId = imageId };
        using var doc = JsonDocument.Parse(SanitizeNativeJson(json));
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return cache;
        cache.ElapsedMs = root.TryGetProperty("elapsedMs", out var e) && e.ValueKind == JsonValueKind.Number ? e.GetDouble() : 0;
        JsonElement pts = default;
        bool has = (root.TryGetProperty("points", out pts) || root.TryGetProperty("keypoints", out pts)) && pts.ValueKind == JsonValueKind.Array;
        if (has)
        {
            foreach (var b in pts.EnumerateArray())
            {
                if (b.ValueKind != JsonValueKind.Object)
                    continue;
                double Num(string name, double fallback) =>
                    b.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;
                double w = Num("w", Num("width", 8));
                cache.RawPoints.Add(new LocationPoint
                {
                    ClassId = (byte)Math.Clamp((int)Num("classId", 1), 1, 255),
                    Score = Num("score", 1),
                    X = Num("x", 0),
                    Y = Num("y", 0),
                    AngleDeg = Num("angleDeg", Num("angle", 0)),
                    Width = w,
                    Height = Num("h", Num("height", w))
                });
            }
        }

        return cache;
    }

    public bool CanResume(string projectRoot, string nodeId) =>
        ResumeCheckpointStore.CanResume(NodeDir(projectRoot, nodeId), StudioFormat.LocationWeightsFileName, StudioFormat.LocationOptimizerFileName);

    public void SyncWithFlow(OpenProjectState project)
    {
        var live = project.Flow.Nodes.Where(n => n.TypeId is "location" or "assembly-check").Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var modelsDir = ProjectLayout.ModelsDir(project.RootPath);
        if (!Directory.Exists(modelsDir))
            return;
        foreach (var dir in Directory.GetDirectories(modelsDir))
        {
            var nodeId = Path.GetFileName(dir);
            if (!live.Contains(nodeId) && File.Exists(Path.Combine(dir, StudioFormat.LocationWeightsFileName)))
            {
                var dest = Path.Combine(ProjectLayout.TempDir(project.RootPath), StudioFormat.DeletedModelsFolderName, nodeId);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                if (Directory.Exists(dest)) Directory.Delete(dest, true);
                Directory.Move(dir, dest);
            }
        }
    }

    private static void Persist(string dir, string nodeId, LocationTrainConfig config, NativeCallResult result, ComputeDeviceDecision device)
    {
        using var doc = JsonDocument.Parse(SanitizeNativeJson(result.Json));
        var root = doc.RootElement;
        var curves = new List<TrainingCurvePoint>();
        if (root.TryGetProperty("curves", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in arr.EnumerateArray())
            {
                curves.Add(new TrainingCurvePoint
                {
                    Epoch = p.TryGetProperty("epoch", out var ep) ? ep.GetInt32() : curves.Count + 1,
                    Loss = p.TryGetProperty("loss", out var ls) ? ls.GetDouble() : 0,
                    PixelRecall = p.TryGetProperty("recall", out var rc) ? rc.GetDouble() : 0,
                    PixelPrecision = p.TryGetProperty("precision", out var pr) ? pr.GetDouble() : 0,
                    ElapsedMs = p.TryGetProperty("elapsedMs", out var em) ? em.GetDouble() : 0
                });
            }
        }
        int finished = root.TryGetProperty("epochsFinished", out var ef) ? ef.GetInt32() : curves.Count;
        int target = root.TryGetProperty("targetEpochs", out var te) ? te.GetInt32() : Math.Max(finished, config.Epochs);
        ResumeCheckpointStore.Save(dir, new ResumeMetaDocument
        {
            NodeId = nodeId,
            Module = "location",
            CompletedEpochs = finished,
            TargetEpochs = target,
            Seed = DetectionTrainingService.ReadSeedOrDefault(root, config.Seed),
            Device = device.Resolved == ComputeDeviceMode.Cuda ? "CUDA" : "CPU",
            DeviceMode = config.DeviceMode.ToString(),
            Architecture = config.NetworkKind.ToString(),
            WeightsFile = StudioFormat.LocationWeightsFileName,
            OptimizerFile = StudioFormat.LocationOptimizerFileName,
            Curves = curves
        });
    }

    private static string WriteSamples(string work, IReadOnlyList<LocationTrainSample> samples)
    {
        var sb = new StringBuilder("{\"samples\":[");
        for (int i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            var imagePath = Path.Combine(work, i + ".rgb");
            var ignorePath = Path.Combine(work, i + ".ign");
            File.WriteAllBytes(imagePath, s.Image);
            File.WriteAllBytes(ignorePath, s.Ignore.Length == 0 ? new byte[s.Width * s.Height] : s.Ignore);
            if (i > 0) sb.Append(',');
            sb.Append($"{{\"width\":{s.Width},\"height\":{s.Height},\"channels\":{s.Channels},\"imagePath\":\"{imagePath.Replace("\\", "\\\\")}\",\"ignorePath\":\"{ignorePath.Replace("\\", "\\\\")}\",\"keypoints\":[");
            for (int p = 0; p < s.Points.Count; p++)
            {
                var pt = s.Points[p];
                if (p > 0) sb.Append(',');
                sb.Append($"{{\"classId\":{pt.ClassId},\"x\":{pt.X.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"y\":{pt.Y.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"angle\":{pt.AngleDeg.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"w\":{pt.Width.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"h\":{pt.Height.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}");
            }

            sb.Append("]}");
        }

        sb.Append("]}");
        return sb.ToString();
    }

    private static string BuildTrainJson(LocationTrainConfig config, IReadOnlyList<LocationTrainSample> samples, int maxSide, string dir, ComputeDeviceDecision device, bool usedPretrained = false)
    {
        int classes = Math.Max(1, samples.SelectMany(s => s.Points).Select(p => (int)p.ClassId).DefaultIfEmpty(1).Max());
        int epochs = config.TrainMode == TrainMode.Resume && config.ExtraEpochs > 0 ? config.ExtraEpochs : config.Epochs;
        string trainMode = PretrainedTrainSupport.TrainModeName(config.TrainMode, usedPretrained);
        return $$"""
            {
              "architecture": "{{(config.NetworkKind == LocationNetworkKind.HighPrecision ? "HighPrecision" : "Fast")}}",
              "trainMode": "{{trainMode}}",
              "resume": {{(config.TrainMode == TrainMode.Resume ? "true" : "false")}},
              "predictAngle": {{(config.PredictAngle ? "true" : "false")}},
              "predictSize": {{(config.PredictSize ? "true" : "false")}},
              "channelMode": "{{(config.ChannelMode == ChannelMode.Grayscale ? "Gray" : "Color")}}",
              "epochs": {{epochs}},
              "batchSize": {{config.BatchSize}},
              "inputWidth": {{Math.Max(32, maxSide)}},
              "inputHeight": {{Math.Max(32, maxSide)}},
              "numClasses": {{classes}},
              "seed": {{config.Seed}},
              "deviceMode": "{{(config.DeviceMode == ComputeDeviceMode.Cpu ? "cpu" : config.DeviceMode == ComputeDeviceMode.Cuda ? "cuda" : "auto")}}",
              "cpuThreads": {{device.CpuThreads}},
              "weightsOut": "{{Path.Combine(dir, StudioFormat.LocationWeightsFileName).Replace("\\", "\\\\")}}",
              "optimizerOut": "{{Path.Combine(dir, StudioFormat.LocationOptimizerFileName).Replace("\\", "\\\\")}}",
              "geometry": { "flipHorizontal": {{(config.Geometry.FlipHorizontal ? "true" : "false")}} },
              "preprocess": { "lighting": {{config.Preprocess.Lighting.ToString(System.Globalization.CultureInfo.InvariantCulture)}} }
            }
            """;
    }

    /// <summary>把原生 JSON 中的 NaN／Infinity 換成 0，避免 System.Text.Json 解析失敗。</summary>
    private static string SanitizeNativeJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return "{}";
        return json
            .Replace(": -nan", ": 0", StringComparison.OrdinalIgnoreCase)
            .Replace(": nan", ": 0", StringComparison.OrdinalIgnoreCase)
            .Replace(": -inf", ": 0", StringComparison.OrdinalIgnoreCase)
            .Replace(": inf", ": 0", StringComparison.OrdinalIgnoreCase)
            .Replace(":-nan", ":0", StringComparison.OrdinalIgnoreCase)
            .Replace(":nan", ":0", StringComparison.OrdinalIgnoreCase)
            .Replace(":-inf", ":0", StringComparison.OrdinalIgnoreCase)
            .Replace(":inf", ":0", StringComparison.OrdinalIgnoreCase);
    }
}
