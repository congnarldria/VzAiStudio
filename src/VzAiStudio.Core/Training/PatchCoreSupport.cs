using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;

namespace VzAiStudio.Core.Training;

/// <summary>預先轉好的預訓練權重放置位置（不進儲存庫）。</summary>
public static class ExternalWeightsLocator
{
    public const string EnvironmentVariable = "VZ_WEIGHTS_DIR";

    /// <summary>依序搜尋：環境變數 VZ_WEIGHTS_DIR、程式目錄 weights、使用者資料夾、D:\third_party\vz-weights。</summary>
    public static IEnumerable<string> Roots()
    {
        var env = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(env)) yield return env.Trim();
        yield return Path.Combine(AppContext.BaseDirectory, "weights");
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(local)) yield return Path.Combine(local, "VzAiStudio", "weights");
        if (OperatingSystem.IsWindows()) yield return @"D:\third_party\vz-weights";
    }
}

/// <summary>訓練完成的 PatchCore 模型摘要。</summary>
public sealed class PatchCoreModelInfo
{
    public string Backbone { get; set; } = "";
    public string ChannelMode { get; set; } = "";
    public int InputWidth { get; set; }
    public int InputHeight { get; set; }
    public int FeatureDim { get; set; }
    public int MemoryBankSize { get; set; }
    public int TrainImages { get; set; }
    public double CoresetRatio { get; set; }
    public string Calibration { get; set; } = "";

    public string Describe() =>
        $"記憶庫 {MemoryBankSize} 筆×{FeatureDim} 維，輸入 {InputWidth}×{InputHeight}（{(ChannelMode == "Gray" ? "灰階" : "彩色")}），OK 圖 {TrainImages} 張"
        + (Calibration == "second-neighbor" ? "。OK 圖少於 3 張，預設門檻只是粗估，建議補到 20 張以上" : "");
}

/// <summary>PatchCore 的權重尋找、訓練組態與結果解讀。</summary>
public static class PatchCoreSupport
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("VZPATCH1");

    public static string WeightsFileName(string backbone) => backbone + ".vzbb";

    public static string? FindBackbone(PatchCoreConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.BackboneWeightsPath))
            return File.Exists(config.BackboneWeightsPath) ? config.BackboneWeightsPath : null;
        if (config.Backbone == PatchCoreConfig.TestBackbone) return null;
        return ExternalWeightsLocator.Roots()
            .Select(r => Path.Combine(r, "patchcore", WeightsFileName(config.Backbone)))
            .FirstOrDefault(File.Exists);
    }

    public static string MissingBackboneMessage(PatchCoreConfig config) =>
        !string.IsNullOrWhiteSpace(config.BackboneWeightsPath)
            ? "找不到指定的 PatchCore 骨幹權重：" + config.BackboneWeightsPath
            : $"找不到 PatchCore 預訓練骨幹權重 {WeightsFileName(config.Backbone)}。請把權重檔放到下列任一資料夾，或按「指定權重」選擇檔案：\n"
              + string.Join("\n", ExternalWeightsLocator.Roots().Select(r => Path.Combine(r, "patchcore")));

    /// <summary>依檔頭判斷是否為 PatchCore 容器。</summary>
    public static bool IsPatchCoreFile(string path)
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

    /// <summary>讀取節點目前推論用的 PatchCore 模型摘要；不是 PatchCore 時回傳 null。</summary>
    public static PatchCoreModelInfo? ReadModelInfo(string nodeDir, string weightsFile)
    {
        if (!IsPatchCoreFile(BestCheckpointStore.ResolveInferWeights(nodeDir, weightsFile))) return null;
        try { return JsonSerializer.Deserialize<PatchCoreModelInfo>(File.ReadAllText(Path.Combine(nodeDir, StudioFormat.ModelMetaFileName)), JsonFileStore.Options); }
        catch (Exception ex) when (ex is IOException or JsonException) { return new PatchCoreModelInfo(); }
    }

    /// <summary>自動輸入尺寸：保留長寬比，總像素約 256×256，並對齊 32。</summary>
    public static (int Width, int Height) ResolveInputSize(PatchCoreConfig config, int width, int height)
    {
        if (config.InputWidth > 0 && config.InputHeight > 0) return (config.InputWidth, config.InputHeight);
        if (width <= 0 || height <= 0) return (256, 256);
        double aspect = Math.Clamp((double)width / height, 0.25, 4);
        if (aspect is > 0.8 and < 1.25) return (256, 256);
        static int Align(double v) => Math.Clamp((int)Math.Round(v / 32) * 32, 128, 512);
        return (Align(256 * Math.Sqrt(aspect)), Align(256 / Math.Sqrt(aspect)));
    }

    /// <summary>進度 0～100 對應的階段文字。</summary>
    public static string DescribeProgress(int step, int total) =>
        (step <= 50 ? "PatchCore：擷取 OK 圖特徵" : step <= 90 ? "PatchCore：coreset 子取樣建立記憶庫" : step < 100 ? "PatchCore：校準預設門檻" : "PatchCore：寫入模型")
        + $" {step}/{total}%";

    /// <summary>把訓練回傳 JSON 轉成狀態列文字，含實際裝置與 CPU 回退訊息。</summary>
    public static string DescribeTrainResult(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            var info = r.TryGetProperty("patchcore", out var p) ? p.Deserialize<PatchCoreModelInfo>(JsonFileStore.Options) : null;
            double ms = r.TryGetProperty("totalMs", out var t) ? t.GetDouble() : 0;
            string dev = r.TryGetProperty("device", out var d) ? d.GetString() ?? "" : "";
            return $"PatchCore 建模完成（{dev}，{ms / 1000:0.0} 秒）。{info?.Describe()}。{DeviceMessage(json)}";
        }
        catch (JsonException) { return "PatchCore 建模完成。"; }
    }

    public static string DeviceMessage(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("deviceMessage", out var m) ? m.GetString() ?? "" : "";
        }
        catch (JsonException) { return ""; }
    }

    internal sealed record Request(PatchCoreConfig Config, ChannelMode Channel, TrainMode Mode, int Batch, int Seed,
        ComputeDeviceMode Device, GeometryAugmentConfig Geometry, string? PretrainedModelPath);

    internal static string? CheckBeforeTrain(Request? q, NativeDeviceProbe probe, TrainMode mode, string weights)
    {
        if (q is not null) return Validate(q, probe);
        if (mode != TrainMode.Regular && IsPatchCoreFile(weights))
            return "目前節點的模型是 PatchCore，無法用其他架構續訓或增量訓練，請改用一般訓練。";
        return EfficientAdSupport.CheckBeforeTrain(null, probe, mode, weights);
    }

    /// <summary>訓練前檢查；通過時回傳 null。</summary>
    internal static string? Validate(Request q, NativeDeviceProbe probe)
    {
        if (!probe.SupportsPatchCore) return "目前的 VzAiStudio.Native.dll 不支援 PatchCore，請重新編譯並更新原生 DLL。";
        if (q.Mode == TrainMode.Resume) return "PatchCore 一次建立記憶庫，沒有中斷續訓，請取消「中斷續訓」後重新訓練。";
        if (!string.IsNullOrWhiteSpace(q.PretrainedModelPath)) return "PatchCore 不使用微調起跑權重，請先清空該欄位。";
        if (q.Mode != TrainMode.Incremental && FindBackbone(q.Config) is null) return MissingBackboneMessage(q.Config);
        return null;
    }

    internal static string BuildTrainJson(Request q, IReadOnlyList<UnsupervisedTrainSample> samples, string weightsOut, int cpuThreads)
    {
        var c = q.Config;
        var (w, h) = ResolveInputSize(c, samples[0].Width, samples[0].Height);
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["architecture"] = PatchCoreConfig.NativeArchitecture,
            ["backbone"] = c.Backbone,
            ["backboneWeights"] = FindBackbone(c) ?? "",
            ["trainMode"] = q.Mode.ToString(),
            ["channelMode"] = q.Channel == ChannelMode.Grayscale ? "Gray" : "auto",
            ["coresetRatio"] = c.CoresetRatio,
            ["maxMemoryBank"] = c.MaxMemoryBank,
            ["featureDim"] = c.FeatureDim,
            ["thresholdMargin"] = c.ThresholdMargin,
            ["inputWidth"] = w,
            ["inputHeight"] = h,
            ["batchSize"] = q.Batch,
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

    /// <summary>把缺陷區域以綠色半透明疊在原圖上，區域邊界畫實線。</summary>
    public static byte[] OverlayRegions(byte[] rgb, int width, int height, byte[] mask)
    {
        var o = (byte[])rgb.Clone();
        if (mask.Length < width * height || rgb.Length < width * height * 3) return o;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int i = y * width + x;
                if (mask[i] == 0) continue;
                bool edge = x == 0 || y == 0 || x == width - 1 || y == height - 1
                    || mask[i - 1] == 0 || mask[i + 1] == 0 || mask[i - width] == 0 || mask[i + width] == 0;
                int p = i * 3;
                o[p] = edge ? (byte)0 : (byte)(rgb[p] * 0.6);
                o[p + 1] = edge ? (byte)230 : (byte)(rgb[p + 1] * 0.6 + 92);
                o[p + 2] = edge ? (byte)60 : (byte)(rgb[p + 2] * 0.6 + 24);
            }
        return o;
    }
}
