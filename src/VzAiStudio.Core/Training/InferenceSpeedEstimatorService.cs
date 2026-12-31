using VzAiStudio.Core.IO;
using System.Globalization;
using System.Text;
using System.Text.Json;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Training;

/// <summary>
/// P2-2：訓練前推理速度預估結果（全部為原生 LibTorch 真實前向實測數值，非寫死公式）。
/// </summary>
public sealed class InferenceSpeedEstimateResult
{
    public bool Success { get; init; }
    public string ErrorMessage { get; init; } = "";

    public string Module { get; init; } = "";
    public string Architecture { get; init; } = "";
    /// <summary>P2-6：監督分割骨幹名稱（"unet" 或 "repvgg"）。</summary>
    public string Backbone { get; init; } = "unet";
    public string SpeedPreset { get; init; } = "";
    public string SpeedPresetDisplay { get; init; } = "";

    public string ActualDevice { get; init; } = "cpu";
    public bool FellBackToCpu { get; init; }
    public string DeviceStatusText { get; init; } = "";

    public int InputWidth { get; init; }
    public int InputHeight { get; init; }
    public int Channels { get; init; }
    public int NumClasses { get; init; }
    public long ParamCount { get; init; }

    /// <summary>單次網路前向中位數耗時（毫秒）。</summary>
    public double MedianMs { get; init; }
    public double MinMs { get; init; }
    public double P90Ms { get; init; }
    /// <summary>單次網路前向對應 FPS（1000 / MedianMs）。</summary>
    public double Fps { get; init; }
    public bool ConvBnFused { get; init; }
    /// <summary>P2-6：RepVGG 骨幹是否已執行推論期重參數化單卷積折疊。</summary>
    public bool ReparamFused { get; init; }
    public int Runs { get; init; }
    public int WarmupRuns { get; init; }

    /// <summary>高解析切片設定資訊（僅監督分割啟用切片時為 true）。</summary>
    public bool TilingEnabled { get; init; }
    public int TileCount { get; init; } = 1;
    public int TileWidth { get; init; }
    public int TileHeight { get; init; }
    public int TileOverlap { get; init; }
    public int SampleImageWidth { get; init; }
    public int SampleImageHeight { get; init; }

    /// <summary>整張影像預估耗時（未開切片等於 MedianMs；開切片等於 MedianMs × TileCount）。</summary>
    public double EstimatedFullImageMs { get; init; }
    /// <summary>整張影像預估 FPS（1000 / EstimatedFullImageMs）。</summary>
    public double EstimatedFps { get; init; }

    public string PreprocessNote { get; init; } = "";
    public string SummaryText { get; init; } = "";
}

/// <summary>
/// P2-2：訓練前推理速度預估服務。
/// 在使用者按下「開始訓練」前，依目前設定建立對應真實原生模型（含 eval() 與 Conv+BN 融合），
/// 執行記憶體內前向基準量測並回傳真實 ms／FPS，絕不落盤也不更動既有模型或推論快取。
/// </summary>
public sealed class InferenceSpeedEstimatorService
{
    private readonly NativeSegmentationBridge _native;

    public InferenceSpeedEstimatorService(NativeSegmentationBridge? native = null)
    {
        _native = native ?? new NativeSegmentationBridge();
    }

    /// <summary>
    /// 直接送出原生速度預估 JSON（供進階驗證或無效參數測試使用）。
    /// </summary>
    public InferenceSpeedEstimateResult BenchmarkRawJson(string configJson)
    {
        var call = _native.BenchmarkInferenceSpeed(configJson);
        if (!call.Success)
            return Fail(call.Message);
        return ParseNativeJson(call.Json, tilingEnabled: false, tileCount: 1, tileW: 0, tileH: 0, tileOverlap: 0,
            sampleW: 0, sampleH: 0, speedPresetDisplay: "", preprocessNote: "");
    }

    /// <summary>
    /// 監督分割訓練前推理速度預估：與 SegmentationTrainingService 使用完全一致的輸入解析度與切片網格計算。
    /// </summary>
    public InferenceSpeedEstimateResult EstimateSegmentation(
        SegmentationTrainConfig config,
        int sampleImageWidth,
        int sampleImageHeight,
        int numClasses = 2,
        int warmupRuns = 2,
        int runs = 6)
    {
        if (config is null)
            return Fail("監督分割訓練設定不可為空。");
        if (numClasses < 1 || numClasses > 1024)
            return Fail("類別數無效（須介於 1～1024）。");

        int imgW = sampleImageWidth > 0 ? sampleImageWidth : 512;
        int imgH = sampleImageHeight > 0 ? sampleImageHeight : 512;

        var tiling = config.GetTileSettings();
        int tileCount = 1;
        (int Width, int Height) inputSize;
        if (tiling.EnableTiling)
        {
            var tiles = SegmentationTileEngine.GenerateGrid(imgW, imgH, tiling);
            tileCount = Math.Max(1, tiles.Count);
            bool hasCustomInput = config.CustomInputWidth is > 0 && config.CustomInputHeight is > 0;
            inputSize = hasCustomInput
                ? PrecisionLevelRecommender.ResolveInputSize(config, imgW, imgH)
                : PrecisionLevelRecommender.ResolveInputSize(config, tiling.TileWidth, tiling.TileHeight);
        }
        else
        {
            inputSize = PrecisionLevelRecommender.ResolveInputSize(config, imgW, imgH);
        }

        string arch = config.Architecture.ToString();
        string channelMode = config.ChannelMode == ChannelMode.Grayscale ? "Grayscale" : "Color";
        int channels = channelMode == "Grayscale" ? 1 : 3;
        if (config.Architecture == SegmentationArchitecture.Contrast)
            channels *= 2;
        if (YoloArchitectureHelper.IsYoloSeg(config.Architecture))
            inputSize = (640, 640);
        if (RfDetrSegArchitectureHelper.IsRfDetrSeg(config.Architecture))
        {
            int edge = RfDetrSegArchitectureHelper.DefaultInputSize(config.Architecture);
            inputSize = (edge, edge);
        }
        string yoloWeights = "";
        if (YoloArchitectureHelper.IsYoloSeg(config.Architecture))
        {
            var yolo = YoloWeightCatalog.Probe(config.Architecture);
            if (!yolo.Ready)
                return Fail(yolo.Message);
            yoloWeights = yolo.InferTorchScriptPath ?? "";
        }

        string deviceWire = ToDeviceWire(config.DeviceMode, config.PreferCuda);
        int cpuThreads = config.CpuThreads <= 0 ? 0 : Math.Clamp(config.CpuThreads, 1, 256);

        var json = BuildJson(new Dictionary<string, object>
        {
            ["module"] = "segment",
            ["architecture"] = arch,
            ["weights"] = yoloWeights,
            ["backbone"] = SegmentationBackboneHelper.ToWireName(config.Backbone),
            ["channelMode"] = channelMode,
            ["channels"] = channels,
            ["inputWidth"] = inputSize.Width,
            ["inputHeight"] = inputSize.Height,
            ["numClasses"] = numClasses,
            ["device"] = deviceWire,
            ["preferCuda"] = config.PreferCuda,
            ["cpuThreads"] = cpuThreads,
            ["useFp16"] = false,
            ["warmupRuns"] = Math.Clamp(warmupRuns, 1, 10),
            ["runs"] = Math.Clamp(runs, 1, 30)
        });

        var call = _native.BenchmarkInferenceSpeed(json);
        if (!call.Success)
            return Fail(call.Message);

        var colorMode = SegmentationColorPreprocess.Normalize(config.ColorPreprocessMode);
        string preprocessNote = colorMode switch
        {
            SegmentationColorPreprocessMode.RustLabChroma =>
                "另含生鏽 Lab 色度前處理與後處理開銷",
            SegmentationColorPreprocessMode.ThreadPeriodicResidual =>
                "另含螺牙週期殘差前處理與後處理開銷",
            _ =>
                "僅計原生網路前向，未含影像解碼與後處理"
        };

        return ParseNativeJson(
            call.Json,
            tilingEnabled: tiling.EnableTiling,
            tileCount: tileCount,
            tileW: tiling.TileWidth,
            tileH: tiling.TileHeight,
            tileOverlap: tiling.TileOverlap,
            sampleW: imgW,
            sampleH: imgH,
            speedPresetDisplay: "",
            preprocessNote: preprocessNote);
    }

    /// <summary>
    /// 目標檢測訓練前推理速度預估：與 DetectionTrainingService.ResolveInput 使用完全一致的輸入尺寸規則。
    /// </summary>
    public InferenceSpeedEstimateResult EstimateDetection(
        DetectionTrainConfig config,
        int sampleImageWidth,
        int sampleImageHeight,
        int numClasses = 1,
        int warmupRuns = 2,
        int runs = 6)
    {
        if (config is null)
            return Fail("目標檢測訓練設定不可為空。");
        if (numClasses < 1 || numClasses > 1024)
            return Fail("類別數無效（須介於 1～1024）。");

        var (inputW, inputH) = YoloArchitectureHelper.IsYoloDetect(config.Architecture)
            ? (640, 640)
            : DetectionArchitectureHelper.IsDetrFamily(config.Architecture)
                ? (DetrWeightCatalog.DefaultInputSizeFor(config.Architecture), DetrWeightCatalog.DefaultInputSizeFor(config.Architecture))
                : ResolveDetectionInputSize(config, sampleImageWidth, sampleImageHeight);
        string arch = config.Architecture.ToString();
        string yoloWeights = "";
        if (YoloArchitectureHelper.IsYoloDetect(config.Architecture))
        {
            var yolo = YoloWeightCatalog.Probe(config.Architecture);
            if (!yolo.Ready)
                return Fail(yolo.Message);
            yoloWeights = yolo.InferTorchScriptPath ?? "";
        }
        string presetWire = DetectionSpeedPresetHelper.ToWireName(config.SpeedPreset);
        string presetDisplay = DetectionSpeedPresetHelper.DisplayName(config.SpeedPreset);
        string channelMode = config.ChannelMode == ChannelMode.Grayscale ? "Grayscale" : "Color";
        int channels = channelMode == "Grayscale" ? 1 : 3;
        string deviceWire = ToDeviceWire(config.DeviceMode, preferCuda: true);
        int cpuThreads = config.CpuThreads <= 0 ? 0 : Math.Clamp(config.CpuThreads, 1, 256);

        string detrWeights = "";
        if (DetectionArchitectureHelper.IsDetrFamily(config.Architecture))
        {
            var probe = DetrWeightCatalog.Probe(config.Architecture, numClasses, channels);
            if (!probe.Ready)
                return Fail(probe.Message);
            detrWeights = probe.InferTorchScriptPath ?? probe.TorchScriptPath ?? "";
        }

        var json = BuildJson(new Dictionary<string, object>
        {
            ["module"] = "detection",
            ["architecture"] = arch,
            ["weights"] = !string.IsNullOrWhiteSpace(detrWeights) ? detrWeights : yoloWeights,
            ["speedPreset"] = presetWire,
            ["highPrecision"] = config.HighPrecision,
            ["channelMode"] = channelMode,
            ["channels"] = channels,
            ["inputWidth"] = inputW,
            ["inputHeight"] = inputH,
            ["numClasses"] = numClasses,
            ["device"] = deviceWire,
            ["preferCuda"] = config.DeviceMode != ComputeDeviceMode.Cpu,
            ["cpuThreads"] = cpuThreads,
            ["useFp16"] = false,
            ["warmupRuns"] = Math.Clamp(warmupRuns, 1, 10),
            ["runs"] = Math.Clamp(runs, 1, 30)
        });

        var call = _native.BenchmarkInferenceSpeed(json);
        if (!call.Success)
            return Fail(call.Message);

        return ParseNativeJson(
            call.Json,
            tilingEnabled: false,
            tileCount: 1,
            tileW: 0,
            tileH: 0,
            tileOverlap: 0,
            sampleW: sampleImageWidth > 0 ? sampleImageWidth : inputW,
            sampleH: sampleImageHeight > 0 ? sampleImageHeight : inputH,
            speedPresetDisplay: presetDisplay,
            preprocessNote: "僅計原生網路前向，未含影像解碼與 NMS 後處理");
    }

    /// <summary>
    /// 計算目標檢測實際送入網路的寬高（與 DetectionTrainingService.ResolveInput 保持一致）。
    /// </summary>
    public static (int Width, int Height) ResolveDetectionInputSize(
        DetectionTrainConfig config,
        int imageW,
        int imageH)
    {
        if (config.CustomInputWidth is > 0 && config.CustomInputHeight is > 0)
            return (config.CustomInputWidth.Value, config.CustomInputHeight.Value);

        int maxSide = config.HighPrecision ? Math.Max(config.MaxSide, 768) : config.MaxSide;
        maxSide = Math.Clamp(maxSide, 64, 2048);
        if (imageW <= 0 || imageH <= 0)
        {
            int def = Math.Min(DetectionSpeedPresetHelper.DefaultInputSize(config.SpeedPreset), maxSide);
            def = Math.Max(32, (def + 15) / 16 * 16);
            return (def, def);
        }

        double scale = Math.Min(1.0, maxSide / (double)Math.Max(imageW, imageH));
        int w = Math.Max(32, (int)Math.Round(imageW * scale));
        int h = Math.Max(32, (int)Math.Round(imageH * scale));
        w = (w + 15) / 16 * 16;
        h = (h + 15) / 16 * 16;
        return (w, h);
    }

    private static string ToDeviceWire(ComputeDeviceMode mode, bool preferCuda)
    {
        if (mode == ComputeDeviceMode.Cpu)
            return "cpu";
        if (mode == ComputeDeviceMode.Cuda)
            return "cuda";
        return preferCuda ? "auto" : "cpu";
    }

    private static string BuildJson(Dictionary<string, object> fields) =>
        JsonSerializer.Serialize(fields, JsonFinite.Compact);

    private static InferenceSpeedEstimateResult Fail(string message) =>
        new()
        {
            Success = false,
            ErrorMessage = string.IsNullOrWhiteSpace(message) ? "訓練前推理速度預估失敗。" : message,
            SummaryText = "預估失敗：" + (string.IsNullOrWhiteSpace(message) ? "未知錯誤。" : message)
        };

    private static InferenceSpeedEstimateResult ParseNativeJson(
        string json,
        bool tilingEnabled,
        int tileCount,
        int tileW,
        int tileH,
        int tileOverlap,
        int sampleW,
        int sampleH,
        string speedPresetDisplay,
        string preprocessNote)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            var root = doc.RootElement;
            bool ok = root.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
            if (!ok)
                return Fail("原生前向基準量測未回傳成功結果。");

            string module = root.TryGetProperty("module", out var mEl) ? mEl.GetString() ?? "" : "";
            string arch = root.TryGetProperty("architecture", out var aEl) ? aEl.GetString() ?? "" : "";
            string backbone = root.TryGetProperty("backbone", out var bbEl)
                ? SegmentationBackboneHelper.NormalizeWireName(bbEl.GetString())
                : "unet";
            string speedPreset = root.TryGetProperty("speedPreset", out var spEl) ? spEl.GetString() ?? "" : "";
            string actualDevice = root.TryGetProperty("actualDevice", out var dEl) ? dEl.GetString() ?? "cpu" : "cpu";
            bool fellBack = root.TryGetProperty("fellBackToCpu", out var fbEl) && fbEl.GetBoolean();
            string deviceStatus = root.TryGetProperty("deviceStatusText", out var dsEl) ? dsEl.GetString() ?? "" : "";
            int iw = root.TryGetProperty("inputWidth", out var iwEl) ? iwEl.GetInt32() : 0;
            int ih = root.TryGetProperty("inputHeight", out var ihEl) ? ihEl.GetInt32() : 0;
            int ch = root.TryGetProperty("channels", out var chEl) ? chEl.GetInt32() : 3;
            int nc = root.TryGetProperty("numClasses", out var ncEl) ? ncEl.GetInt32() : 1;
            long paramCount = root.TryGetProperty("paramCount", out var pcEl) ? pcEl.GetInt64() : 0;
            double medianMs = root.TryGetProperty("medianMs", out var medEl) ? medEl.GetDouble() : 0;
            double minMs = root.TryGetProperty("minMs", out var minEl) ? minEl.GetDouble() : 0;
            double p90Ms = root.TryGetProperty("p90Ms", out var p90El) ? p90El.GetDouble() : 0;
            double fps = root.TryGetProperty("fps", out var fpsEl) ? fpsEl.GetDouble() : (medianMs > 1e-9 ? 1000.0 / medianMs : 0);
            bool fused = root.TryGetProperty("convBnFused", out var fEl) && fEl.GetBoolean();
            bool reparamFused = root.TryGetProperty("reparamFused", out var rfEl) && rfEl.GetBoolean();
            int runs = root.TryGetProperty("runs", out var rEl) ? rEl.GetInt32() : 0;
            int warmup = root.TryGetProperty("warmupRuns", out var wEl) ? wEl.GetInt32() : 0;

            int effTileCount = tilingEnabled ? Math.Max(1, tileCount) : 1;
            double fullImageMs = medianMs * effTileCount;
            double fullFps = fullImageMs > 1e-9 ? 1000.0 / fullImageMs : 0;

            string fusionLabel = module == "segment" && backbone == "repvgg"
                ? (reparamFused ? "實測前向估算（含 RepVGG 重參數化單卷積融合）" : "實測前向估算（RepVGG 未融合三分支）")
                : (fused ? "實測前向估算（含 Conv+BN 融合）" : "實測前向估算（未啟用 Conv+BN 融合）");
            string deviceBadge = actualDevice.Equals("cuda", StringComparison.OrdinalIgnoreCase)
                ? "CUDA (GPU)"
                : (fellBack ? "CPU（無顯卡自動回退，FP32）" : "CPU（FP32）");

            var sb = new StringBuilder();
            if (module == "detection")
            {
                string presetText = string.IsNullOrWhiteSpace(speedPresetDisplay) ? speedPreset : speedPresetDisplay;
                sb.AppendFormat(
                    CultureInfo.InvariantCulture,
                    "{0}｜檔位：{1}（{2}）｜裝置：{3}\n輸入：{4}×{5}×{6}｜參數量：{7:N0}\n單張中位數：{8:F2} ms（P90：{9:F2} ms，約 {10:F1} FPS）",
                    fusionLabel, presetText, arch, deviceBadge,
                    iw, ih, ch, paramCount,
                    medianMs, p90Ms, fps);
            }
            else
            {
                string backboneDisplay = SegmentationBackboneHelper.DisplayName(backbone);
                sb.AppendFormat(
                    CultureInfo.InvariantCulture,
                    "{0}｜架構：{1}｜骨幹：{2}｜裝置：{3}\n單次輸入：{4}×{5}×{6}｜參數量：{7:N0}\n單次前向中位數：{8:F2} ms（P90：{9:F2} ms，約 {10:F1} FPS）",
                    fusionLabel, arch, backboneDisplay, deviceBadge,
                    iw, ih, ch, paramCount,
                    medianMs, p90Ms, fps);
                if (tilingEnabled)
                {
                    sb.AppendFormat(
                        CultureInfo.InvariantCulture,
                        "\n高解析切片（{0}×{1}，每片 {2}×{3}，重疊 {4}）：共 {5} 片 → 整圖預估約 {6:F1} ms（約 {7:F1} FPS）",
                        sampleW, sampleH, tileW, tileH, tileOverlap, effTileCount, fullImageMs, fullFps);
                }
            }

            if (!string.IsNullOrWhiteSpace(preprocessNote))
                sb.Append("\n備註：").Append(preprocessNote);

            return new InferenceSpeedEstimateResult
            {
                Success = true,
                Module = module,
                Architecture = arch,
                Backbone = backbone,
                SpeedPreset = speedPreset,
                SpeedPresetDisplay = speedPresetDisplay,
                ActualDevice = actualDevice,
                FellBackToCpu = fellBack,
                DeviceStatusText = deviceStatus,
                InputWidth = iw,
                InputHeight = ih,
                Channels = ch,
                NumClasses = nc,
                ParamCount = paramCount,
                MedianMs = medianMs,
                MinMs = minMs,
                P90Ms = p90Ms,
                Fps = fps,
                ConvBnFused = fused,
                ReparamFused = reparamFused,
                Runs = runs,
                WarmupRuns = warmup,
                TilingEnabled = tilingEnabled,
                TileCount = effTileCount,
                TileWidth = tileW,
                TileHeight = tileH,
                TileOverlap = tileOverlap,
                SampleImageWidth = sampleW,
                SampleImageHeight = sampleH,
                EstimatedFullImageMs = fullImageMs,
                EstimatedFps = fullFps,
                PreprocessNote = preprocessNote,
                SummaryText = sb.ToString()
            };
        }
        catch (Exception ex)
        {
            return Fail("解析原生速度預估結果失敗：" + ex.Message);
        }
    }
}
