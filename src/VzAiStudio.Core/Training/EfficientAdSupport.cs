using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;

namespace VzAiStudio.Core.Training;

/// <summary>訓練完成的 EfficientAD 模型摘要。</summary>
public sealed class EfficientAdModelInfo
{
    public string ModelSize { get; set; } = "";
    public string ChannelMode { get; set; } = "";
    public int InputWidth { get; set; }
    public int InputHeight { get; set; }
    public int TrainImages { get; set; }
    public int TrainSteps { get; set; }
    public double QaSt { get; set; }
    public double QbSt { get; set; }
    public double QaAe { get; set; }
    public double QbAe { get; set; }

    public string Describe() =>
        $"EfficientAD-{(ModelSize == EfficientAdConfig.Medium ? "M" : ModelSize == EfficientAdConfig.TestSize ? "tiny-test" : "S")}，輸入 {InputWidth}×{InputHeight}（{(ChannelMode == "Gray" ? "灰階" : "彩色")}），OK 圖 {TrainImages} 張，訓練 {TrainSteps} 步。分數已用 OK 圖 0.9／0.995 分位數正規化。";
}

/// <summary>EfficientAD 的 teacher 權重尋找、訓練組態與結果解讀。</summary>
public static class EfficientAdSupport
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("VZEFFAD1");

    public static string WeightsFileName(string modelSize) =>
        (modelSize == EfficientAdConfig.Medium ? "teacher_medium" : modelSize == EfficientAdConfig.TestSize ? "teacher_tiny" : "teacher_small") + ".vzead";

    /// <summary>任務指定的使用者資料夾，以及與 PatchCore 相同的備援根目錄。</summary>
    public static IEnumerable<string> SearchRoots()
    {
        foreach (var r in ExternalWeightsLocator.Roots())
        {
            yield return Path.Combine(r, "efficientad");
            yield return r;
        }
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(local))
            yield return Path.Combine(local, "VzAiStudio", "models", "efficientad");
    }

    public static string? FindTeacher(EfficientAdConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.TeacherWeightsPath))
            return File.Exists(config.TeacherWeightsPath) ? config.TeacherWeightsPath : null;
        if (config.ModelSize == EfficientAdConfig.TestSize) return null;
        var name = WeightsFileName(config.ModelSize);
        return SearchRoots().Select(r => Path.Combine(r, name)).FirstOrDefault(File.Exists);
    }

    public static string MissingTeacherMessage(EfficientAdConfig config) =>
        !string.IsNullOrWhiteSpace(config.TeacherWeightsPath)
            ? "找不到指定的 EfficientAD teacher 權重：" + config.TeacherWeightsPath
            : $"找不到 EfficientAD teacher 權重 {WeightsFileName(config.ModelSize)}。請自行下載授權允許商用的 Anomalib pretrained PDN，用 tools/convert_efficientad_teacher.py 轉成 .vzead 後放到下列任一資料夾，或按「指定權重」選擇檔案：\n"
              + string.Join("\n", SearchRoots().Distinct());

    public static bool IsEfficientAdFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buf = new byte[8];
            return fs.Read(buf, 0, 8) == 8 && buf.AsSpan().SequenceEqual(Magic);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public static EfficientAdModelInfo? ReadModelInfo(string nodeDir, string weightsFile)
    {
        if (!IsEfficientAdFile(BestCheckpointStore.ResolveInferWeights(nodeDir, weightsFile))) return null;
        try { return JsonSerializer.Deserialize<EfficientAdModelInfo>(File.ReadAllText(Path.Combine(nodeDir, StudioFormat.ModelMetaFileName)), JsonFileStore.Options); }
        catch (Exception ex) when (ex is IOException or JsonException) { return new EfficientAdModelInfo(); }
    }

    public static (int Width, int Height) ResolveInputSize(EfficientAdConfig config) =>
        config.InputWidth > 0 && config.InputHeight > 0 ? (config.InputWidth, config.InputHeight) : (256, 256);

    public static string DescribeProgress(int step, int total) =>
        (step <= 5 ? "EfficientAD：計算 teacher 特徵統計" : step <= 85 ? "EfficientAD：訓練 student 與 autoencoder" : step < 100 ? "EfficientAD：分位數正規化" : "EfficientAD：寫入模型")
        + $" {step}/{total}%";

    public static string DescribeTrainResult(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            var info = r.TryGetProperty("efficientad", out var p) ? p.Deserialize<EfficientAdModelInfo>(JsonFileStore.Options) : null;
            double ms = r.TryGetProperty("totalMs", out var t) ? t.GetDouble() : 0;
            string dev = r.TryGetProperty("device", out var d) ? d.GetString() ?? "" : "";
            return $"EfficientAD 訓練完成（{dev}，{ms / 1000:0.0} 秒）。{info?.Describe()}。{PatchCoreSupport.DeviceMessage(json)}";
        }
        catch (JsonException) { return "EfficientAD 訓練完成。"; }
    }

    internal sealed record Request(EfficientAdConfig Config, ChannelMode Channel, TrainMode Mode, int Epochs, int Batch, int Seed,
        ComputeDeviceMode Device, GeometryAugmentConfig Geometry, string? PretrainedModelPath);

    internal static string? CheckBeforeTrain(Request? q, NativeDeviceProbe probe, TrainMode mode, string weights)
    {
        if (q is not null) return Validate(q, probe);
        if (mode != TrainMode.Regular && IsEfficientAdFile(weights))
            return "目前節點的模型是 EfficientAD，無法用其他架構續訓或增量訓練，請改用一般訓練。";
        return null;
    }

    internal static string? Validate(Request q, NativeDeviceProbe probe)
    {
        if (!probe.SupportsEfficientAd) return "目前的 VzAiStudio.Native.dll 不支援 EfficientAD，請重新編譯並更新原生 DLL。";
        if (q.Mode == TrainMode.Resume) return "EfficientAD 目前沒有中斷續訓，請取消「中斷續訓」後重新訓練。";
        if (q.Mode == TrainMode.Incremental) return "EfficientAD 請使用一般訓練重新擬合 student 與 autoencoder。";
        if (!string.IsNullOrWhiteSpace(q.PretrainedModelPath)) return "EfficientAD 不使用微調起跑權重，請先清空該欄位。";
        if (q.Config.ModelSize != EfficientAdConfig.TestSize)
        {
            var teacher = FindTeacher(q.Config);
            if (teacher is null) return MissingTeacherMessage(q.Config);
            if (!IsEfficientAdFile(teacher)) return "指定的檔案不是 EfficientAD teacher 權重：" + teacher;
        }
        return null;
    }

    internal static string BuildTrainJson(Request q, IReadOnlyList<UnsupervisedTrainSample> samples, string weightsOut, int cpuThreads)
    {
        var c = q.Config;
        var (w, h) = ResolveInputSize(c);
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["architecture"] = EfficientAdConfig.NativeArchitecture,
            ["modelSize"] = c.ModelSize,
            ["teacherWeights"] = FindTeacher(c) ?? c.TeacherWeightsPath ?? "",
            ["trainMode"] = q.Mode.ToString(),
            ["channelMode"] = q.Channel == ChannelMode.Grayscale ? "Gray" : "auto",
            ["epochs"] = q.Epochs,
            ["trainSteps"] = c.TrainSteps,
            ["inputWidth"] = w,
            ["inputHeight"] = h,
            ["batchSize"] = 1,
            ["seed"] = q.Seed,
            ["deviceMode"] = UnsupervisedSegTrainingService.DeviceModeName(q.Device),
            ["cpuThreads"] = cpuThreads,
            ["weightsOut"] = weightsOut,
            ["geometry"] = new Dictionary<string, bool>
            {
                ["flipVertical"] = q.Geometry?.FlipVertical == true,
                ["flipHorizontal"] = q.Geometry?.FlipHorizontal == true,
                ["rotate180"] = q.Geometry?.Rotate180 == true
            }
        }, JsonFinite.Compact);
    }
}
