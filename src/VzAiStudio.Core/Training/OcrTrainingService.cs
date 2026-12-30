using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.Training;

public sealed class OcrTrainingService
{
    private readonly NativeSegmentationBridge _native;
    public OcrTrainingService(NativeSegmentationBridge? native = null) => _native = native ?? new NativeSegmentationBridge();
    public NativeSegmentationBridge Native => _native;

    public static string NodeDir(string projectRoot, string nodeId) =>
        PathGuard.ResolveInside(ProjectLayout.ModelsDir(projectRoot), SegmentationService.ValidateId(nodeId, "OCR 節點識別碼"), "OCR 節點識別碼");

    public NativeCallResult Train(OpenProjectState project, string nodeId, OcrTrainConfig config, IReadOnlyList<OcrTrainSample> samples, Func<bool>? shouldStop = null, Action<int, int, double, double, double>? progress = null) =>
        config is null ? TrainCore(project, nodeId, config!, samples!, shouldStop, progress) : ExternalData.TrainingProvenanceStore.Guard(project, () => NodeDir(project.RootPath, nodeId), config.TrainMode, config.PretrainedModelPath,
            (samples ?? []).Select(s => s.ImageId), () => TrainCore(project, nodeId, config!, samples!, shouldStop, progress));

    private NativeCallResult TrainCore(OpenProjectState project, string nodeId, OcrTrainConfig config, IReadOnlyList<OcrTrainSample> samples, Func<bool>? shouldStop = null, Action<int, int, double, double, double>? progress = null)
    {
        config.Clamp();
        var ready = _native.EnsureReadyForCompute();
        if (!ready.Success)
            return ready;
        if (samples.Count == 0)
            return new NativeCallResult { Success = false, Message = "沒有 OCR 訓練樣本。" };
        var probe = _native.Probe();
        var device = HardwareRuntime.ResolveTrain(config.DeviceMode, probe.CudaAvailable, false, config.CpuThreads);
        if (!device.Success)
            return new NativeCallResult { Success = false, Message = device.Message };
        var dir = NodeDir(project.RootPath, nodeId);
        Directory.CreateDirectory(dir);
        if (config.TrainMode == TrainMode.Resume &&
            !ResumeCheckpointStore.CanResume(dir, StudioFormat.OcrWeightsFileName, StudioFormat.OcrOptimizerFileName))
        {
            return new NativeCallResult
            {
                Success = false,
                Message = "找不到完整續訓檢查點（model.vzocr.pt、optim.vzocr.pt、resume-meta.json），無法繼續訓練。"
            };
        }
        var work = Path.Combine(dir, "train-cache");
        Directory.CreateDirectory(work);
        var pretrained = PretrainedTrainSupport.PrepareIncremental(
            config.TrainMode, config.PretrainedModelPath,
            Path.Combine(dir, StudioFormat.OcrWeightsFileName), work);
        if (!pretrained.Success)
            return new NativeCallResult { Success = false, Message = pretrained.Message };
        NativeCallResult result;
        try
        {
            result = NativeProgressLog.RunTrain(project, nodeId, "OCR 訓練", device, shouldStop,
                () => _native.TrainOcr(BuildTrainJson(config!, samples, dir, device, pretrained.UsedPretrained), WriteSamples(work, samples), dir, shouldStop, progress));
        }
        finally
        {
            PretrainedWeightsLoader.CleanupIfTemporary(pretrained.Resolution);
        }
        if (result.Success && NativeSegmentationBridge.DidSaveCheckpoint(result.Json))
        {
            BestCheckpointStore.RetainAfterTrain(dir, StudioFormat.OcrWeightsFileName);
            var split = LoadSplitOrDefault(project.RootPath, nodeId);
            SaveSplit(project.RootPath, split);
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(result.Json) ? "{}" : result.Json);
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
                Module = "ocr",
                CompletedEpochs = finished,
                TargetEpochs = target,
                Seed = DetectionTrainingService.ReadSeedOrDefault(root, config.Seed),
                Device = device.Resolved == ComputeDeviceMode.Cuda ? "CUDA" : "CPU",
                DeviceMode = config.DeviceMode.ToString(),
                WeightsFile = StudioFormat.OcrWeightsFileName,
                OptimizerFile = StudioFormat.OcrOptimizerFileName,
                Curves = curves
            });
            // 原生 OCR 不寫 model-meta.json；由 C# 記錄訓練時的類別數、輸入尺寸、通道模式與極性，供推理時還原。
            int trainedClasses = Math.Max(1, samples.SelectMany(s => s.Boxes).Select(b => (int)b.ClassId).DefaultIfEmpty(1).Max());
            JsonFileStore.Write(Path.Combine(dir, StudioFormat.ModelMetaFileName), new
            {
                format = "vzmodel",
                formatVersion = 1,
                nodeId,
                module = "ocr",
                channelMode = config.ChannelMode == ChannelMode.Grayscale ? "Gray" : "Color",
                polarity = config.Polarity.ToString(),
                numClasses = trainedClasses,
                inputWidth = Math.Max(32, config.MaxSide),
                inputHeight = Math.Max(32, config.MaxSide),
                weightsFile = StudioFormat.OcrWeightsFileName,
                device = device.Resolved == ComputeDeviceMode.Cuda ? "CUDA" : "CPU",
                trainedUtc = DateTimeOffset.UtcNow,
                epochsFinished = finished
            });
        }

        return result;
    }

    public NativeCallResult Infer(string projectRoot, string nodeId, OcrTrainConfig train, OcrInferConfig infer, byte[] image, int width, int height, int channels)
    {
        var probe = _native.Probe();
        var device = HardwareRuntime.ResolveInfer(infer.DeviceMode, probe.CudaAvailable, false, 0);
        if (!device.Success)
            return new NativeCallResult { Success = false, Message = device.Message };
        var cfg = BuildInferConfigJson(projectRoot, nodeId, train, infer, device);
        return _native.InferOcr(cfg, image, width, height, channels);
    }

    /// <summary>
    /// 組合 OCR 推理 JSON 設定。優先讀取訓練時寫入的 model-meta.json（類別數、輸入尺寸、通道模式）；
    /// 舊模型沒有 model-meta.json 時，輸入尺寸沿用訓練設定預設值（MaxSide 512），不再硬寫 128×128。
    /// 極性屬於推理參數，維持呼叫端設定。
    /// </summary>
    public static string BuildInferConfigJson(string projectRoot, string nodeId, OcrTrainConfig train, OcrInferConfig infer, ComputeDeviceDecision device)
    {
        var dir = NodeDir(projectRoot, nodeId);
        var weights = BestCheckpointStore.ResolveInferWeights(dir, StudioFormat.OcrWeightsFileName);
        int numClasses = 62;
        int inputWidth = Math.Max(32, new OcrTrainConfig().MaxSide);
        int inputHeight = inputWidth;
        string channelMode = train.ChannelMode == ChannelMode.Grayscale ? "Gray" : "Color";
        var metaPath = Path.Combine(dir, StudioFormat.ModelMetaFileName);
        if (File.Exists(metaPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
                var root = doc.RootElement;
                if (root.TryGetProperty("numClasses", out var nc) && nc.TryGetInt32(out var ncv) && ncv > 0)
                    numClasses = ncv;
                if (root.TryGetProperty("inputWidth", out var iw) && iw.TryGetInt32(out var iwv) && iwv >= 32)
                    inputWidth = iwv;
                if (root.TryGetProperty("inputHeight", out var ih) && ih.TryGetInt32(out var ihv) && ihv >= 32)
                    inputHeight = ihv;
                if (root.TryGetProperty("channelMode", out var cm) && cm.ValueKind == JsonValueKind.String)
                    channelMode = DetectionTrainingService.IsGrayChannel(cm.GetString()) ? "Gray" : "Color";
            }
            catch (JsonException)
            {
                // model-meta.json 損毀時沿用預設值，原生端載入權重失敗會誠實回報。
            }
        }

        var polarity = infer.Polarity.ToString();
        var mode = device.Resolved == ComputeDeviceMode.Cpu ? "cpu" : device.Resolved == ComputeDeviceMode.Cuda ? "cuda" : "auto";
        var escaped = weights.Replace("\\", "\\\\");
        return $"{{\"weights\":\"{escaped}\",\"channelMode\":\"{channelMode}\",\"numClasses\":{numClasses},\"inputWidth\":{inputWidth},\"inputHeight\":{inputHeight},\"polarity\":\"{polarity}\",\"deviceMode\":\"{mode}\",\"cpuThreads\":{device.CpuThreads},\"scoreFloor\":{infer.ConfidenceThreshold.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}";
    }

    public bool CanResume(string projectRoot, string nodeId) =>
        ResumeCheckpointStore.CanResume(NodeDir(projectRoot, nodeId), StudioFormat.OcrWeightsFileName, StudioFormat.OcrOptimizerFileName);

    public void SyncWithFlow(OpenProjectState project)
    {
        var live = project.Flow.Nodes.Where(n => string.Equals(n.TypeId, "ocr", StringComparison.OrdinalIgnoreCase)).Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var modelsDir = ProjectLayout.ModelsDir(project.RootPath);
        if (!Directory.Exists(modelsDir))
            return;
        foreach (var dir in Directory.GetDirectories(modelsDir))
        {
            var nodeId = Path.GetFileName(dir);
            if (!live.Contains(nodeId) && File.Exists(Path.Combine(dir, StudioFormat.OcrWeightsFileName)))
            {
                var dest = Path.Combine(ProjectLayout.TempDir(project.RootPath), StudioFormat.DeletedModelsFolderName, nodeId);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                if (Directory.Exists(dest)) Directory.Delete(dest, true);
                Directory.Move(dir, dest);
            }
        }
    }

    public string ResetDefaultModelMessage() =>
        "本程式沒有內建大型預訓練字元權重，也不連接雲端預訓練服務。請以本專案標注重新訓練，或掛載外部權重檔（須為本程式 model.vzocr.pt 格式）。";

    public NativeCallResult MountExternalWeights(string projectRoot, string nodeId, string sourcePath)
    {
        if (!File.Exists(sourcePath))
            return new NativeCallResult { Success = false, Message = "找不到外部權重檔：" + sourcePath };
        var dir = NodeDir(projectRoot, nodeId);
        Directory.CreateDirectory(dir);
        File.Copy(sourcePath, Path.Combine(dir, StudioFormat.OcrWeightsFileName), overwrite: true);
        return new NativeCallResult { Success = true, Message = "已掛載外部 OCR 權重。" };
    }

    private static string WriteSamples(string work, IReadOnlyList<OcrTrainSample> samples)
    {
        var sb = new StringBuilder("{\"samples\":[");
        for (int i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            var imagePath = Path.Combine(work, i + ".rgb");
            File.WriteAllBytes(imagePath, s.Image);
            if (i > 0) sb.Append(',');
            sb.Append($"{{\"width\":{s.Width},\"height\":{s.Height},\"channels\":{s.Channels},\"imagePath\":\"{imagePath.Replace("\\", "\\\\")}\",\"chars\":[");
            for (int b = 0; b < s.Boxes.Count; b++)
            {
                var box = s.Boxes[b];
                if (b > 0) sb.Append(',');
                sb.Append($"{{\"classId\":{box.ClassId},\"x\":{box.X.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"y\":{box.Y.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"w\":{box.Width.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"h\":{box.Height.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}");
            }

            sb.Append("]}");
        }

        sb.Append("]}");
        return sb.ToString();
    }

    /// <summary>讀取 OCR 節點的訓練驗證切分。</summary>
    public DatasetSplitDocument LoadSplitOrDefault(string projectRoot, string nodeId) =>
        ModuleSplitStore.LoadOrDefault(NodeDir(projectRoot, nodeId), nodeId);

    /// <summary>寫入 OCR 節點的訓練驗證切分。</summary>
    public void SaveSplit(string projectRoot, DatasetSplitDocument document) =>
        ModuleSplitStore.Save(NodeDir(projectRoot, document.NodeId), document);

    private static string BuildTrainJson(OcrTrainConfig config, IReadOnlyList<OcrTrainSample> samples, string dir, ComputeDeviceDecision device, bool usedPretrained = false)
    {
        int classes = Math.Max(1, samples.SelectMany(s => s.Boxes).Select(b => (int)b.ClassId).DefaultIfEmpty(1).Max());
        int epochs = config.TrainMode == TrainMode.Resume && config.ExtraEpochs > 0 ? config.ExtraEpochs : config.Epochs;
        string trainMode = PretrainedTrainSupport.TrainModeName(config.TrainMode, usedPretrained);
        return $$"""
            {
              "trainMode": "{{trainMode}}",
              "resume": {{(config.TrainMode == TrainMode.Resume ? "true" : "false")}},
              "polarity": "{{config.Polarity}}",
              "channelMode": "{{(config.ChannelMode == ChannelMode.Grayscale ? "Gray" : "Color")}}",
              "epochs": {{epochs}},
              "batchSize": {{config.BatchSize}},
              "inputWidth": {{Math.Max(32, config.MaxSide)}},
              "inputHeight": {{Math.Max(32, config.MaxSide)}},
              "numClasses": {{classes}},
              "deviceMode": "{{(config.DeviceMode == ComputeDeviceMode.Cpu ? "cpu" : config.DeviceMode == ComputeDeviceMode.Cuda ? "cuda" : "auto")}}",
              "cpuThreads": {{device.CpuThreads}},
              "weightsOut": "{{Path.Combine(dir, StudioFormat.OcrWeightsFileName).Replace("\\", "\\\\")}}",
              "optimizerOut": "{{Path.Combine(dir, StudioFormat.OcrOptimizerFileName).Replace("\\", "\\\\")}}"
            }
            """;
    }
}
