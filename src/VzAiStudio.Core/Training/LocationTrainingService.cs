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

    public NativeCallResult Train(OpenProjectState project, string nodeId, LocationTrainConfig config, IReadOnlyList<LocationTrainSample> samples, Func<bool>? shouldStop = null, Action<int, int, double, double, double>? progress = null)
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
        var work = Path.Combine(dir, "train-cache");
        Directory.CreateDirectory(work);
        var samplesJson = WriteSamples(work, samples);
        int maxSide = config.AutoMaxSide ? 256 : config.MaxSide;
        var json = BuildTrainJson(config, samples, maxSide, dir, device);
        var result = _native.TrainLocation(json, samplesJson, dir, shouldStop, progress);
        if (result.Success)
            Persist(dir, nodeId, config, result, device);
        return result;
    }

    public NativeCallResult Infer(string projectRoot, string nodeId, LocationTrainConfig train, LocationInferConfig infer, byte[] image, int width, int height, int channels)
    {
        infer.Clamp();
        var probe = _native.Probe();
        var device = HardwareRuntime.ResolveInfer(infer.DeviceMode, probe.CudaAvailable, false, infer.CpuThreads);
        if (!device.Success)
            return new NativeCallResult { Success = false, Message = device.Message };
        var weights = Path.Combine(NodeDir(projectRoot, nodeId), StudioFormat.LocationWeightsFileName);
        var mode = device.Resolved == ComputeDeviceMode.Cpu ? "cpu" : device.Resolved == ComputeDeviceMode.Cuda ? "cuda" : "auto";
        var cfg = $"{{\"weights\":\"{weights.Replace("\\", "\\\\")}\",\"architecture\":\"{(train.NetworkKind == LocationNetworkKind.HighPrecision ? "HighPrecision" : "Fast")}\",\"predictAngle\":{(train.PredictAngle ? "true" : "false")},\"predictSize\":{(train.PredictSize ? "true" : "false")},\"numClasses\":8,\"inputWidth\":128,\"inputHeight\":128,\"deviceMode\":\"{mode}\",\"cpuThreads\":{device.CpuThreads},\"scoreFloor\":{infer.ConfidenceThreshold.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"searchDensity\":{infer.SearchDensity.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}";
        return _native.InferLocation(cfg, image, width, height, channels);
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
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(result.Json) ? "{}" : result.Json);
        var root = doc.RootElement;
        int finished = root.TryGetProperty("epochsFinished", out var ef) ? ef.GetInt32() : config.Epochs;
        ResumeCheckpointStore.Save(dir, new ResumeMetaDocument
        {
            NodeId = nodeId,
            Module = "location",
            CompletedEpochs = finished,
            TargetEpochs = config.Epochs,
            Seed = config.Seed,
            Device = device.Resolved.ToString(),
            DeviceMode = config.DeviceMode.ToString(),
            Architecture = config.NetworkKind.ToString(),
            WeightsFile = StudioFormat.LocationWeightsFileName,
            OptimizerFile = StudioFormat.LocationOptimizerFileName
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

    private static string BuildTrainJson(LocationTrainConfig config, IReadOnlyList<LocationTrainSample> samples, int maxSide, string dir, ComputeDeviceDecision device)
    {
        int classes = Math.Max(1, samples.SelectMany(s => s.Points).Select(p => (int)p.ClassId).DefaultIfEmpty(1).Max());
        int epochs = config.TrainMode == TrainMode.Resume && config.ExtraEpochs > 0 ? config.ExtraEpochs : config.Epochs;
        return $$"""
            {
              "architecture": "{{(config.NetworkKind == LocationNetworkKind.HighPrecision ? "HighPrecision" : "Fast")}}",
              "trainMode": "{{config.TrainMode}}",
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
}
