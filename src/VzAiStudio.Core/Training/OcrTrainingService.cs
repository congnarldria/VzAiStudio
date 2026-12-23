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

    public NativeCallResult Train(OpenProjectState project, string nodeId, OcrTrainConfig config, IReadOnlyList<OcrTrainSample> samples, Func<bool>? shouldStop = null, Action<int, int, double, double, double>? progress = null)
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
        var work = Path.Combine(dir, "train-cache");
        Directory.CreateDirectory(work);
        var result = _native.TrainOcr(BuildTrainJson(config, samples, dir, device), WriteSamples(work, samples), dir, shouldStop, progress);
        if (result.Success)
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(result.Json) ? "{}" : result.Json);
            int finished = doc.RootElement.TryGetProperty("epochsFinished", out var ef) ? ef.GetInt32() : config.Epochs;
            ResumeCheckpointStore.Save(dir, new ResumeMetaDocument
            {
                NodeId = nodeId,
                Module = "ocr",
                CompletedEpochs = finished,
                TargetEpochs = config.Epochs,
                WeightsFile = StudioFormat.OcrWeightsFileName,
                OptimizerFile = StudioFormat.OcrOptimizerFileName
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
        var weights = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.OcrWeightsFileName);
        var polarity = infer.Polarity.ToString();
        var mode = device.Resolved == ComputeDeviceMode.Cpu ? "cpu" : device.Resolved == ComputeDeviceMode.Cuda ? "cuda" : "auto";
        var cfg = $"{{\"weights\":\"{weights.Replace("\\", "\\\\")}\",\"numClasses\":62,\"inputWidth\":128,\"inputHeight\":128,\"polarity\":\"{polarity}\",\"deviceMode\":\"{mode}\",\"cpuThreads\":{device.CpuThreads},\"scoreFloor\":{infer.ConfidenceThreshold.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}";
        return _native.InferOcr(cfg, image, width, height, channels);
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

    private static string BuildTrainJson(OcrTrainConfig config, IReadOnlyList<OcrTrainSample> samples, string dir, ComputeDeviceDecision device)
    {
        int classes = Math.Max(1, samples.SelectMany(s => s.Boxes).Select(b => (int)b.ClassId).DefaultIfEmpty(1).Max());
        int epochs = config.TrainMode == TrainMode.Resume && config.ExtraEpochs > 0 ? config.ExtraEpochs : config.Epochs;
        return $$"""
            {
              "trainMode": "{{config.TrainMode}}",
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
