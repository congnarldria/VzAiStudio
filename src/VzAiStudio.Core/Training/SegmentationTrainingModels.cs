using System.IO;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.Core.Training;

/// <summary>
/// P2-6：監督分割網路骨幹架構。
/// StandardUNet 為既有標準 UNet（預設，100% 向後相容）；
/// RepVgg 為 RepVGG 式多分支可重參數化骨幹（訓練期 3×3+1×1+恆等捷徑，推論期折疊為單一 3×3 卷積）。
/// </summary>
public enum SegmentationBackbone
{
    StandardUNet = 0,
    RepVgg = 1,
    /// <summary>輕量窄版 RepVGG（0.5× 通道數，算力需求約 1/4，適合產線極速檢測）。</summary>
    RepVggNarrow = 2
}

/// <summary>P2-6：監督分割骨幹名稱轉換與正規化工具。</summary>
public static class SegmentationBackboneHelper
{
    public static string ToWireName(SegmentationBackbone backbone) => backbone switch
    {
        SegmentationBackbone.RepVgg => "repvgg",
        SegmentationBackbone.RepVggNarrow => "repvgg_narrow",
        _ => "unet"
    };

    public static string NormalizeWireName(string? wire)
    {
        if (string.IsNullOrWhiteSpace(wire))
            return "unet";
        string s = wire.Trim().ToLowerInvariant();
        if (s is "repvgg_narrow" or "repvgg-narrow" or "repvggnarrow" or "narrow_repvgg" or "repvgg0.5")
            return "repvgg_narrow";
        return (s is "repvgg" or "repvgg_unet" or "reparam") ? "repvgg" : "unet";
    }

    public static SegmentationBackbone FromWireName(string? wire) => NormalizeWireName(wire) switch
    {
        "repvgg" => SegmentationBackbone.RepVgg,
        "repvgg_narrow" => SegmentationBackbone.RepVggNarrow,
        _ => SegmentationBackbone.StandardUNet
    };

    public static string DisplayName(SegmentationBackbone backbone) => backbone switch
    {
        SegmentationBackbone.RepVgg => "可重參數化 RepVGG",
        SegmentationBackbone.RepVggNarrow => "輕量窄版 RepVGG (0.5×)",
        _ => "標準 UNet"
    };

    public static string DisplayName(string? wire) => DisplayName(FromWireName(wire));
}

/// <summary>幾何增強（9 項）。</summary>
public sealed class GeometryAugmentConfig
{
    public bool FlipVertical { get; set; }
    public bool FlipHorizontal { get; set; }
    public bool Rotate90 { get; set; }
    public bool Rotate180 { get; set; }
    public bool CropOverflow { get; set; }
    public bool SlightRotate { get; set; }
    public bool ShiftVertical { get; set; }
    public bool ShiftHorizontal { get; set; }
    public bool Scale { get; set; }
    public bool Distort { get; set; }

    public GeometryAugmentConfig Clone() => (GeometryAugmentConfig)MemberwiseClone();
}

/// <summary>圖像預處理增強（6 項）。</summary>
public sealed class PreprocessAugmentConfig
{
    public double Lighting { get; set; }
    public double Contrast { get; set; }
    public double Noise { get; set; }
    public double Sharpen { get; set; }
    public double ColorFilter { get; set; }
    public double LightingGradient { get; set; }

    public PreprocessAugmentConfig Clone() => (PreprocessAugmentConfig)MemberwiseClone();
}

/// <summary>分割訓練參數。</summary>
public sealed class SegmentationTrainConfig
{
    public ChannelMode ChannelMode { get; set; } = ChannelMode.Color;
    public int Epochs { get; set; } = 20;
    public int BatchSize { get; set; } = 2;
    public TrainMode TrainMode { get; set; } = TrainMode.Regular;
    public int ExtraEpochs { get; set; }
    public int Seed { get; set; }

    /// <summary>P2-3：基礎學習率（預設 0.001，與原生舊版固定值相同；自動參數搜尋會在小範圍內調整此值）。</summary>
    public double LearningRate { get; set; } = 0.001;
    /// <summary>學習率排程模式（預設 CosineAnnealing 餘弦退火；可改為 Constant 固定學習率）。</summary>
    public LrScheduleMode LrScheduleMode { get; set; } = LrScheduleMode.CosineAnnealing;
    /// <summary>餘弦退火前的線性暖身輪數（預設 0，會依總輪數自動夾限於 0～Epochs-1）。</summary>
    public int WarmupEpochs { get; set; }
    /// <summary>餘弦退火最低學習率比例（相對於基礎學習率，預設 0.05 即降至 5%，可自訂如 0.01）。</summary>
    public double MinLrRatio { get; set; } = 0.05;
    public double HardExampleRate { get; set; }
    public PrecisionLevelMode PrecisionMode { get; set; } = PrecisionLevelMode.AutoRecommend;
    public int PrecisionLevel { get; set; } = 1;
    public int? CustomInputWidth { get; set; }
    public int? CustomInputHeight { get; set; }
    public SegmentationArchitecture Architecture { get; set; } = SegmentationArchitecture.SmallDefect;
    /// <summary>P2-6：網路骨幹架構（預設 StandardUNet，向後相容既有專案）。</summary>
    public SegmentationBackbone Backbone { get; set; } = SegmentationBackbone.StandardUNet;
    /// <summary>通道寬度倍率（預設 1.0；RepVggNarrow 自動使用 0.5，可設定 0.25～2.0）。</summary>
    public double WidthMultiplier { get; set; } = 1.0;
    public bool StableTransform { get; set; }
    public GeometryAugmentConfig Geometry { get; set; } = new();
    public PreprocessAugmentConfig Preprocess { get; set; } = new();
    /// <summary>Auto／CUDA／CPU。無顯卡時 Auto 會退回 CPU。</summary>
    public ComputeDeviceMode DeviceMode { get; set; } = ComputeDeviceMode.Auto;
    /// <summary>CPU 執行緒數；0 表示使用處理器核心數。</summary>
    public int CpuThreads { get; set; }
    /// <summary>舊欄位：false 等同強制 CPU。新程式請用 DeviceMode。</summary>
    public bool PreferCuda { get; set; } = true;
    /// <summary>P0-5：啟用 EMA（指數移動平均）權重平滑，提升小樣本訓練穩定度且不增加推論成本。</summary>
    public bool UseEma { get; set; } = true;
    /// <summary>P0-5：EMA 衰減率（0.5～0.9999，預設 0.995，搭配步數暖身）。</summary>
    public double EmaDecay { get; set; } = 0.995;
    /// <summary>P0-5：有驗證集時保留驗證損失最低的最佳檢查點作為最終輸出權重。</summary>
    public bool KeepBestValidationCheckpoint { get; set; } = true;

    // ===== P0-3 高解析切片訓練＋羽化融合推論（預設關閉，舊專案行為不變） =====

    /// <summary>P0-3：啟用高解析切片訓練；推論端依 model-meta.json 自動切片並羽化融合。</summary>
    public bool EnableTiling { get; set; }
    /// <summary>P0-3：切片寬度（64～1024，預設 256）。</summary>
    public int TileWidth { get; set; } = 256;
    /// <summary>P0-3：切片高度（64～1024，預設 256）。</summary>
    public int TileHeight { get; set; } = 256;
    /// <summary>P0-3：相鄰切片重疊像素（預設 64）。</summary>
    public int TileOverlap { get; set; } = 64;
    /// <summary>P0-3：訓練時前景切片目標佔比（0～1，預設 0.5），用來節流純背景切片。</summary>
    public double ForegroundTileRatio { get; set; } = 0.5;

    // ===== P0-6 輸入色彩前處理 ＋ P0-4 前景瑕疵貼紙增強（預設標準 RGB／關閉，舊專案行為不變） =====

    /// <summary>P0-6：輸入色彩前處理模式（預設 StandardRgb）。訓練與推論使用相同設定，並寫入 model-meta.json。</summary>
    public VzAiStudio.Core.Segmentation.SegmentationColorPreprocessMode ColorPreprocessMode { get; set; } = VzAiStudio.Core.Segmentation.SegmentationColorPreprocessMode.StandardRgb;
    /// <summary>P0-4：啟用前景瑕疵貼紙（Copy-Paste）資料增強（預設 false）。</summary>
    public bool EnableDefectCopyPaste { get; set; }
    /// <summary>P0-4：每張目標訓練圖產生的增強張數（1～4，預設 1）。</summary>
    public int CopyPasteAugmentedCopies { get; set; } = 1;
    /// <summary>P0-4：排除純黑背景的亮度門檻（0～128，預設 20）。</summary>
    public int CopyPasteMinForegroundLuma { get; set; } = 20;

    // ===== P1-1 監督分割原生 CNN 損失升級：可選 Tversky 損失＋像素級困難樣本挖掘 OHEM =====

    /// <summary>P1-1：損失函數模式（預設 FocalDice＝加權 Focal 交叉熵＋前景 Soft Dice，與舊版完全相同）。</summary>
    public SegmentationLossMode LossMode { get; set; } = SegmentationLossMode.FocalDice;
    /// <summary>P1-1：Tversky Alpha（誤報 FP 懲罰權重，0.05～0.95，預設 0.3）。</summary>
    public double TverskyAlpha { get; set; } = 0.3;
    /// <summary>P1-1：Tversky Beta（漏檢 FN 懲罰權重，0.05～0.95，預設 0.7；大於 Alpha 時偏向提高召回）。</summary>
    public double TverskyBeta { get; set; } = 0.7;
    /// <summary>P1-1：啟用像素級困難樣本挖掘（預設 false）。</summary>
    public bool UsePixelOhem { get; set; }
    /// <summary>P1-1：背景像素中保留 Focal CE 損失最高的前 k 比例（0.05～1.0，預設 0.25）；前景像素一律全部保留。</summary>
    public double OhemTopKRatio { get; set; } = 0.25;

    // ===== P1-7 續訓舊樣本回放（Incremental Replay，預設關閉，對從頭訓練與舊專案無影響） =====

    /// <summary>P1-7：在續訓（TrainMode.Resume）時自動混入前版訓練樣本以防遺忘（預設 false）。</summary>
    public bool EnableReplayOnResume { get; set; }
    /// <summary>P1-7：續訓時從可用舊樣本中抽樣混入的比例（0.0～1.0，預設 0.5）。</summary>
    public double ReplayOldSampleRatio { get; set; } = 0.5;
    /// <summary>P1-7：在可用舊樣本足夠時，至少保留的舊樣本張數（0～10000，預設 0）。</summary>
    public int ReplayMinSamples { get; set; }
    /// <summary>P1-7：續訓回放分層抽樣種子（0 表示跟隨訓練 Seed，確保完全可重現）。</summary>
    public int ReplaySeed { get; set; }

    // ===== 預訓練權重微調（載入既有 .vzmodel／.pt 作為微調起跑權重） =====

    /// <summary>預訓練模型或權重路徑（支援 .vzmodel 與 .pt；留空表示從頭訓練）。</summary>
    public string? PretrainedModelPath { get; set; }
    /// <summary>微調學習率倍率（0.01～2.0，預設 0.25；僅在指定 PretrainedModelPath 時套用）。</summary>
    public double FineTuneLrScale { get; set; } = PretrainedWeightsLoader.DefaultFineTuneLrScale;

    /// <summary>取得本次訓練實際使用的學習率（指定預訓練權重時套用 FineTuneLrScale）。</summary>
    public double GetEffectiveLearningRate() =>
        PretrainedWeightsLoader.ComputeEffectiveLearningRate(LearningRate, PretrainedModelPath, FineTuneLrScale);

    /// <summary>P1-7：取出續訓舊樣本回放設定（已夾限）。</summary>
    public TrainingReplaySettings GetReplaySettings()
    {
        var s = new TrainingReplaySettings
        {
            EnableReplayOnResume = EnableReplayOnResume,
            ReplayOldSampleRatio = ReplayOldSampleRatio,
            ReplayMinSamples = ReplayMinSamples,
            ReplaySeed = ReplaySeed
        };
        s.Clamp();
        return s;
    }

    /// <summary>P1-1：取出損失設定（已正規化與夾限）。</summary>
    public SegmentationLossSettings GetLossSettings()
    {
        var s = new SegmentationLossSettings
        {
            LossMode = SegmentationLossSettings.ToNativeName(LossMode),
            TverskyAlpha = TverskyAlpha,
            TverskyBeta = TverskyBeta,
            UsePixelOhem = UsePixelOhem,
            OhemTopKRatio = OhemTopKRatio
        };
        s.Clamp();
        return s;
    }

    /// <summary>P0-4：取出瑕疵貼紙增強設定（已夾限）。</summary>
    public VzAiStudio.Core.Segmentation.DefectCopyPasteSettings GetCopyPasteSettings()
    {
        var s = new VzAiStudio.Core.Segmentation.DefectCopyPasteSettings
        {
            EnableDefectCopyPaste = EnableDefectCopyPaste,
            CopyPasteAugmentedCopies = CopyPasteAugmentedCopies,
            CopyPasteMinForegroundLuma = CopyPasteMinForegroundLuma
        };
        s.Clamp();
        return s;
    }

    /// <summary>P0-3：取出切片設定（已夾限）。</summary>
    public VzAiStudio.Core.Segmentation.SegmentationTileSettings GetTileSettings()
    {
        var s = new VzAiStudio.Core.Segmentation.SegmentationTileSettings
        {
            EnableTiling = EnableTiling,
            TileWidth = TileWidth,
            TileHeight = TileHeight,
            TileOverlap = TileOverlap,
            ForegroundTileRatio = ForegroundTileRatio
        };
        s.Clamp();
        return s;
    }

    public void Clamp()
    {
        Epochs = Math.Clamp(Epochs, 1, 20000);
        BatchSize = Math.Clamp(BatchSize, 1, 512);
        HardExampleRate = Math.Clamp(HardExampleRate, 0, 1);
        PrecisionLevel = Math.Clamp(PrecisionLevel, 1, 20);
        Geometry ??= new GeometryAugmentConfig();
        Preprocess ??= new PreprocessAugmentConfig();
        Preprocess.Lighting = Math.Clamp(Preprocess.Lighting, 0, 2);
        Preprocess.Contrast = Math.Clamp(Preprocess.Contrast, 0, 2);
        Preprocess.Noise = Math.Clamp(Preprocess.Noise, 0, 2);
        Preprocess.Sharpen = Math.Clamp(Preprocess.Sharpen, -1, 1);
        Preprocess.ColorFilter = Math.Clamp(Preprocess.ColorFilter, 0, 2);
        Preprocess.LightingGradient = Math.Clamp(Preprocess.LightingGradient, 0, 2);
        if (ChannelMode == ChannelMode.Grayscale)
            Preprocess.ColorFilter = 0;
        CpuThreads = CpuThreads <= 0 ? 0 : Math.Clamp(CpuThreads, 1, 256);
        if (!PreferCuda && DeviceMode == ComputeDeviceMode.Auto)
            DeviceMode = ComputeDeviceMode.Cpu;
        if (double.IsNaN(EmaDecay) || double.IsInfinity(EmaDecay))
            EmaDecay = 0.995;
        EmaDecay = Math.Clamp(EmaDecay, 0.5, 0.9999);
        var tiling = GetTileSettings();
        TileWidth = tiling.TileWidth;
        TileHeight = tiling.TileHeight;
        TileOverlap = tiling.TileOverlap;
        ForegroundTileRatio = tiling.ForegroundTileRatio;
        ColorPreprocessMode = VzAiStudio.Core.Segmentation.SegmentationColorPreprocess.Normalize(ColorPreprocessMode);
        var copyPaste = GetCopyPasteSettings();
        CopyPasteAugmentedCopies = copyPaste.CopyPasteAugmentedCopies;
        CopyPasteMinForegroundLuma = copyPaste.CopyPasteMinForegroundLuma;
        var loss = GetLossSettings();
        LossMode = loss.Mode;
        TverskyAlpha = loss.TverskyAlpha;
        TverskyBeta = loss.TverskyBeta;
        OhemTopKRatio = loss.OhemTopKRatio;
        var replay = GetReplaySettings();
        ReplayOldSampleRatio = replay.ReplayOldSampleRatio;
        ReplayMinSamples = replay.ReplayMinSamples;
        // P2-3：學習率夾限在原生可接受範圍 1e-6～1.0；非法值回到預設 0.001。
        if (double.IsNaN(LearningRate) || double.IsInfinity(LearningRate) || LearningRate <= 0)
            LearningRate = 0.001;
        LearningRate = Math.Clamp(LearningRate, 1e-6, 1.0);
        if (!Enum.IsDefined(LrScheduleMode))
            LrScheduleMode = LrScheduleMode.CosineAnnealing;
        WarmupEpochs = Math.Clamp(WarmupEpochs, 0, 10000);
        if (double.IsNaN(MinLrRatio) || double.IsInfinity(MinLrRatio))
            MinLrRatio = 0.05;
        MinLrRatio = Math.Clamp(MinLrRatio, 0.0, 1.0);
        PretrainedModelPath = string.IsNullOrWhiteSpace(PretrainedModelPath) ? null : PretrainedModelPath.Trim();
        FineTuneLrScale = PretrainedWeightsLoader.ClampFineTuneLrScale(FineTuneLrScale);
    }
}

/// <summary>學習率排程名稱轉換與各輪學習率計算輔助（與原生 C++ 公式完全同步）。</summary>
public static class LrScheduleHelper
{
    public static string ToWireName(LrScheduleMode mode) => mode switch
    {
        LrScheduleMode.Constant => "constant",
        _ => "cosine_annealing"
    };

    public static LrScheduleMode FromWireName(string? wire)
    {
        if (string.IsNullOrWhiteSpace(wire))
            return LrScheduleMode.CosineAnnealing;
        string s = wire.Trim().ToLowerInvariant();
        return s is "constant" or "fixed" or "none"
            ? LrScheduleMode.Constant
            : LrScheduleMode.CosineAnnealing;
    }

    public static string DisplayName(LrScheduleMode mode) => mode switch
    {
        LrScheduleMode.Constant => "固定學習率（Constant）",
        _ => "餘弦退火（Cosine Annealing）"
    };

    /// <summary>計算第 epoch 輪（1-based）的實際學習率，公式與原生 C++ scheduled_lr 完全一致。</summary>
    public static double ComputeEpochLearningRate(
        int epoch,
        int totalEpochs,
        double baseLearningRate,
        LrScheduleMode mode,
        int warmupEpochs = 0,
        double minLrRatio = 0.05)
    {
        if (mode == LrScheduleMode.Constant)
            return baseLearningRate;
        double clampedRatio = double.IsFinite(minLrRatio) ? Math.Clamp(minLrRatio, 0.0, 1.0) : 0.05;
        double minLr = baseLearningRate * clampedRatio;
        if (totalEpochs <= 1)
            return baseLearningRate;
        int effectiveWarmup = Math.Clamp(warmupEpochs, 0, Math.Max(0, totalEpochs - 1));
        if (effectiveWarmup > 0 && epoch <= effectiveWarmup)
        {
            double frac = Math.Max(1, epoch) / (double)(effectiveWarmup + 1);
            return minLr + (baseLearningRate - minLr) * frac;
        }
        int decayStart = effectiveWarmup + 1;
        int decaySpan = totalEpochs - decayStart;
        if (decaySpan <= 0)
            return baseLearningRate;
        double t = Math.Clamp((epoch - decayStart) / (double)decaySpan, 0.0, 1.0);
        return minLr + 0.5 * (baseLearningRate - minLr) * (1.0 + Math.Cos(Math.PI * t));
    }
}

/// <summary>P1-1 監督分割損失函數模式。</summary>
public enum SegmentationLossMode
{
    /// <summary>標準：加權 Focal 交叉熵＋前景 Soft Dice（預設，與舊版相同）。</summary>
    FocalDice = 0,
    /// <summary>高召回：加權 Focal 交叉熵＋前景 Soft Tversky。</summary>
    FocalTversky = 1
}

/// <summary>
/// P1-1 損失設定（同時作為節點專案設定檔 loss-config.json 的內容）。
/// 舊專案沒有此檔或欄位時，全部回退預設：focal_dice、0.3、0.7、false、0.25。
/// </summary>
public sealed class SegmentationLossSettings
{
    /// <summary>節點專案設定檔檔名。</summary>
    public const string ProjectSettingsFileName = "loss-config.json";
    public const string FocalDiceName = "focal_dice";
    public const string FocalTverskyName = "focal_tversky";

    /// <summary>損失模式字串："focal_dice" 或 "focal_tversky"。</summary>
    public string LossMode { get; set; } = FocalDiceName;
    public double TverskyAlpha { get; set; } = 0.3;
    public double TverskyBeta { get; set; } = 0.7;
    public bool UsePixelOhem { get; set; }
    public double OhemTopKRatio { get; set; } = 0.25;

    // ===== P1-7 續訓舊樣本回放（Incremental Replay，預設關閉，對從頭訓練與舊專案無影響） =====

    /// <summary>P1-7：在續訓（TrainMode.Resume）時自動混入前版訓練樣本以防遺忘（預設 false）。</summary>
    public bool EnableReplayOnResume { get; set; }
    /// <summary>P1-7：續訓時從可用舊樣本中抽樣混入的比例（0.0～1.0，預設 0.5）。</summary>
    public double ReplayOldSampleRatio { get; set; } = 0.5;
    /// <summary>P1-7：在可用舊樣本足夠時，至少保留的舊樣本張數（0～10000，預設 0）。</summary>
    public int ReplayMinSamples { get; set; }
    /// <summary>P1-7：續訓回放分層抽樣種子（0 表示跟隨訓練 Seed，確保完全可重現）。</summary>
    public int ReplaySeed { get; set; }

    /// <summary>P1-7：取出續訓舊樣本回放設定（已夾限）。</summary>
    public TrainingReplaySettings GetReplaySettings()
    {
        var s = new TrainingReplaySettings
        {
            EnableReplayOnResume = EnableReplayOnResume,
            ReplayOldSampleRatio = ReplayOldSampleRatio,
            ReplayMinSamples = ReplayMinSamples,
            ReplaySeed = ReplaySeed
        };
        s.Clamp();
        return s;
    }

    /// <summary>正規化後的列舉模式。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public SegmentationLossMode Mode =>
        string.Equals(LossMode?.Trim(), FocalTverskyName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(LossMode?.Trim(), nameof(SegmentationLossMode.FocalTversky), StringComparison.OrdinalIgnoreCase)
            ? SegmentationLossMode.FocalTversky
            : SegmentationLossMode.FocalDice;

    public static string ToNativeName(SegmentationLossMode mode) =>
        mode == SegmentationLossMode.FocalTversky ? FocalTverskyName : FocalDiceName;

    /// <summary>未知模式回退 focal_dice；NaN／Inf 回退預設；其餘夾限到合法範圍。</summary>
    public void Clamp()
    {
        LossMode = ToNativeName(Mode);
        if (double.IsNaN(TverskyAlpha) || double.IsInfinity(TverskyAlpha)) TverskyAlpha = 0.3;
        if (double.IsNaN(TverskyBeta) || double.IsInfinity(TverskyBeta)) TverskyBeta = 0.7;
        if (double.IsNaN(OhemTopKRatio) || double.IsInfinity(OhemTopKRatio)) OhemTopKRatio = 0.25;
        TverskyAlpha = Math.Clamp(TverskyAlpha, 0.05, 0.95);
        TverskyBeta = Math.Clamp(TverskyBeta, 0.05, 0.95);
        OhemTopKRatio = Math.Clamp(OhemTopKRatio, 0.05, 1.0);
    }

    public SegmentationLossSettings Clone() => new()
    {
        LossMode = LossMode,
        TverskyAlpha = TverskyAlpha,
        TverskyBeta = TverskyBeta,
        UsePixelOhem = UsePixelOhem,
        OhemTopKRatio = OhemTopKRatio
    };

    /// <summary>讀取節點專案設定檔；不存在或損毀時回傳 null。</summary>
    public static SegmentationLossSettings? TryLoadProjectSettings(string nodeDir)
    {
        var path = Path.Combine(nodeDir, ProjectSettingsFileName);
        if (!File.Exists(path))
            return null;
        var s = VzAiStudio.Core.IO.JsonFileStore.TryRead<SegmentationLossSettings>(path, "損失函數設定檔", out _);
        s?.Clamp();
        return s;
    }

    /// <summary>把損失設定寫入節點專案設定檔。</summary>
    public static void SaveProjectSettings(string nodeDir, SegmentationLossSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var copy = settings.Clone();
        copy.Clamp();
        Directory.CreateDirectory(nodeDir);
        VzAiStudio.Core.IO.JsonFileStore.Write(Path.Combine(nodeDir, ProjectSettingsFileName), copy);
    }
}

/// <summary>單一類別的特徵閾值。</summary>
public sealed class ClassFeatureThreshold
{
    public byte ClassId { get; set; }
    public bool Enabled { get; set; }
    public int MinArea { get; set; }
    public int MaxArea { get; set; } = int.MaxValue;
    public double MinLongSide { get; set; }
    public double MaxLongSide { get; set; } = double.MaxValue;
    public double MinShortSide { get; set; }
    public double MaxShortSide { get; set; } = double.MaxValue;
}

/// <summary>測試／推理與閾值參數。</summary>
public sealed class SegmentationInferConfig
{
    public int BatchSize { get; set; } = 1;
    public InferMode InferMode { get; set; } = InferMode.FastStart;
    public double PixelThreshold { get; set; } = 0.5;
    public double RegionThreshold { get; set; } = 0.5;
    public ComputeDeviceMode DeviceMode { get; set; } = ComputeDeviceMode.Auto;
    public int CpuThreads { get; set; }
    public bool PreferCuda { get; set; } = true;
    public bool StableTransform { get; set; }
    public List<ClassFeatureThreshold> FeatureThresholds { get; set; } = new();

    // ===== P0-1 連通域後處理與缺陷過濾（預設全部不啟用，舊專案行為不變） =====

    /// <summary>連通域前的形態學運算（預設 None）。</summary>
    public SegmentationMorphologyOperation MorphologyOperation { get; set; } = SegmentationMorphologyOperation.None;

    /// <summary>形態學結構元素半徑（像素），0 代表不套用。</summary>
    public int MorphologyRadius { get; set; }

    /// <summary>全域最小面積（像素），0 代表不限。</summary>
    public int MinArea { get; set; }

    /// <summary>全域最大面積（像素），0 代表不限。</summary>
    public int MaxArea { get; set; }

    /// <summary>連通域內平均信心下限，0 代表不限。</summary>
    public double MinMeanConfidence { get; set; }

    /// <summary>長寬比（長邊／短邊）下限，0 代表不限。</summary>
    public double MinAspectRatio { get; set; }

    /// <summary>長寬比（長邊／短邊）上限，0 代表不限。</summary>
    public double MaxAspectRatio { get; set; }

    /// <summary>區域與周圍背景環平均灰階差下限，0 代表不限；未提供原圖灰階時略過。</summary>
    public double MinBackgroundGrayDiff { get; set; }

    /// <summary>是否在疊圖與清單上顯示「已過濾」區域（只影響顯示，不影響判定）。</summary>
    public bool ShowFilteredRegions { get; set; } = true;
    public AutoSplitSettings AutoSplit { get; set; } = new();

    public void Clamp()
    {
        BatchSize = Math.Clamp(BatchSize, 1, 512);
        PixelThreshold = Math.Clamp(PixelThreshold, 0, 1);
        RegionThreshold = Math.Clamp(RegionThreshold, 0, 1);
        FeatureThresholds ??= new List<ClassFeatureThreshold>();
        if (!Enum.IsDefined(MorphologyOperation))
            MorphologyOperation = SegmentationMorphologyOperation.None;
        MorphologyRadius = Math.Clamp(MorphologyRadius, 0, 64);
        MinArea = Math.Max(0, MinArea);
        MaxArea = Math.Max(0, MaxArea);
        MinMeanConfidence = double.IsNaN(MinMeanConfidence) ? 0 : Math.Clamp(MinMeanConfidence, 0, 1);
        MinAspectRatio = double.IsNaN(MinAspectRatio) ? 0 : Math.Max(0, MinAspectRatio);
        MaxAspectRatio = double.IsNaN(MaxAspectRatio) ? 0 : Math.Max(0, MaxAspectRatio);
        MinBackgroundGrayDiff = double.IsNaN(MinBackgroundGrayDiff) ? 0 : Math.Clamp(MinBackgroundGrayDiff, 0, 255);
        AutoSplit ??= new AutoSplitSettings();
        if (InferMode == InferMode.FastStart)
            BatchSize = Math.Max(1, BatchSize);
        CpuThreads = CpuThreads <= 0 ? 0 : Math.Clamp(CpuThreads, 1, 256);
        if (!PreferCuda && DeviceMode == ComputeDeviceMode.Auto)
            DeviceMode = ComputeDeviceMode.Cpu;
    }

    /// <summary>推論數值精度模式（Default 沿用 InferMode；Auto/Fp16 在 CUDA 啟用 FP16，CPU 一律回退 FP32）。</summary>
    public InferencePrecisionMode PrecisionMode { get; set; } = InferencePrecisionMode.Default;

    /// <summary>極速判定模式：僅於裝置端計算 OK/NG、缺陷面積與外接框，不拷貝整張 float32 機率熱圖回主記憶體。</summary>
    public bool FastDecisionMode { get; set; }

    /// <summary>極速判定模式下視為 NG 的最小缺陷像素總面積（預設 1）。</summary>
    public int MinDefectArea { get; set; } = 1;

    /// <summary>切片／多段推論時是否啟用批次一次前向（預設 true，大幅壓低多塊推論延遲）。</summary>
    public bool UseBatchedTileInference { get; set; } = true;

    /// <summary>是否請求 FP16；實際是否啟用由裝置決策決定，CPU 一律關閉。</summary>
    public bool UseFp16 => PrecisionMode switch
    {
        InferencePrecisionMode.Fp32 => false,
        InferencePrecisionMode.Auto or InferencePrecisionMode.Fp16 => true,
        _ => InferMode == InferMode.UltraFast
    };

    public string InferModeHonestyNote =>
        "未連結 TensorRT。快速啟動＝批次 1／FP32；極速推理（高精度）＝較大批次／FP32；極速推理＝較大批次，且僅 CUDA 才用 FP16。CPU 一律 float32。";
}

/// <summary>資料劃分文件。</summary>
public sealed class DatasetSplitDocument
{
    public string Format { get; set; } = "vzsplit";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public DatasetSplitMode Mode { get; set; } = DatasetSplitMode.Ratio;
    public double TrainRatio { get; set; } = 0.8;
    public int TrainCount { get; set; }
    public int ClassBalanceBudget { get; set; }
    public List<string> TrainImageIds { get; set; } = new();
    public List<string> TestImageIds { get; set; } = new();
    public List<string> RecommendedImageIds { get; set; } = new();
    public string ModelFingerprint { get; set; } = "";
}

/// <summary>單輪訓練曲線點。</summary>
public sealed class TrainingCurvePoint
{
    public int Epoch { get; set; }
    public double Loss { get; set; }
    public double PixelRecall { get; set; }
    public double PixelPrecision { get; set; }
    public double ElapsedMs { get; set; }
    /// <summary>該輪驗證集損失（無驗證集時為 null）。</summary>
    public double? ValLoss { get; set; }
    /// <summary>該輪驗證集前景 Dice（無驗證集時為 null）。</summary>
    public double? ValDice { get; set; }
    /// <summary>該輪實際套用的學習率（舊曲線無此欄位時為 null）。</summary>
    public double? LearningRate { get; set; }
    /// <summary>召回率是否可計算。舊曲線沒有此欄位時視為可計算。</summary>
    public bool PixelRecallAvailable { get; set; } = true;
    /// <summary>精確率是否可計算。舊曲線沒有此欄位時視為可計算。</summary>
    public bool PixelPrecisionAvailable { get; set; } = true;
    /// <summary>召回率無法計算時的原因。</summary>
    public string PixelRecallUnavailableReason { get; set; } = "";
    /// <summary>精確率無法計算時的原因。</summary>
    public string PixelPrecisionUnavailableReason { get; set; } = "";
    /// <summary>驗證集像素召回率（無驗證集時為 null）。</summary>
    public double? ValPixelRecall { get; set; }
    /// <summary>驗證集像素精確率（無驗證集時為 null）。</summary>
    public double? ValPixelPrecision { get; set; }
    /// <summary>驗證集召回率是否可計算。</summary>
    public bool? ValPixelRecallAvailable { get; set; }
    /// <summary>驗證集精確率是否可計算。</summary>
    public bool? ValPixelPrecisionAvailable { get; set; }
}

/// <summary>訓練曲線文件。</summary>
public sealed class TrainingCurveDocument
{
    public string Format { get; set; } = "vzcurve";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public List<TrainingCurvePoint> Points { get; set; } = new();
}

/// <summary>模型中繼資料。</summary>
public sealed class ModelMetaDocument
{
    public string Format { get; set; } = "vzmodel";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public string Architecture { get; set; } = "SmallDefect";
    /// <summary>P2-6：訓練使用的骨幹架構（"unet" 或 "repvgg"，舊模型無此欄位預設 "unet"）。</summary>
    public string Backbone { get; set; } = "unet";
    /// <summary>通道寬度倍率（預設 1.0；repvgg_narrow 為 0.5）。</summary>
    public double WidthMultiplier { get; set; } = 1.0;
    public string ChannelMode { get; set; } = "Color";
    public int NumClasses { get; set; } = 2;
    public int InputWidth { get; set; } = 256;
    public int InputHeight { get; set; } = 256;
    public string WeightsFile { get; set; } = "model.vzseg.pt";
    public string TorchVersion { get; set; } = "";
    public string Device { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public DateTimeOffset TrainedUtc { get; set; }
    public int EpochsFinished { get; set; }
    /// <summary>P0-5：是否啟用 EMA 權重平滑。</summary>
    public bool UseEma { get; set; }
    /// <summary>P0-5：EMA 衰減率。</summary>
    public double EmaDecay { get; set; }
    /// <summary>P0-5：是否啟用驗證集最佳檢查點保留。</summary>
    public bool KeepBestValidationCheckpoint { get; set; }
    /// <summary>P0-5：最終輸出權重採用的輪數。</summary>
    public int BestEpoch { get; set; }
    /// <summary>P0-5：最終輸出權重對應的驗證損失（無驗證集時為 null）。</summary>
    public double? BestValLoss { get; set; }
    /// <summary>P0-5：最終輸出權重對應的驗證前景 Dice（無驗證集時為 null）。</summary>
    public double? BestValDice { get; set; }
    /// <summary>P0-5：最終輸出權重來源（"ema" 或 "raw"）。</summary>
    public string BestWeightSource { get; set; } = "";
    /// <summary>P0-5：參與驗證評估的樣本數。</summary>
    public int ValidationSampleCount { get; set; }

    // ===== P0-3 高解析切片設定（舊 model-meta.json 沒有這些欄位時預設關閉） =====

    /// <summary>P0-3：此模型是否以高解析切片訓練，推論時需切片並羽化融合。</summary>
    public bool EnableTiling { get; set; }
    /// <summary>P0-3：切片寬度。</summary>
    public int TileWidth { get; set; } = 256;
    /// <summary>P0-3：切片高度。</summary>
    public int TileHeight { get; set; } = 256;
    /// <summary>P0-3：相鄰切片重疊像素。</summary>
    public int TileOverlap { get; set; } = 64;
    /// <summary>P0-3：訓練時前景切片目標佔比。</summary>
    public double ForegroundTileRatio { get; set; } = 0.5;

    // ===== P0-6 輸入色彩前處理（舊 model-meta.json 沒有此欄位時預設標準 RGB） =====

    /// <summary>P0-6：訓練此模型時使用的輸入色彩前處理模式；推論時自動套用相同前處理。</summary>
    public VzAiStudio.Core.Segmentation.SegmentationColorPreprocessMode ColorPreprocessMode { get; set; } = VzAiStudio.Core.Segmentation.SegmentationColorPreprocessMode.StandardRgb;
    /// <summary>P0-4：訓練此模型時是否啟用前景瑕疵貼紙增強（僅記錄，推論不使用）。</summary>
    public bool EnableDefectCopyPaste { get; set; }
    /// <summary>P0-4：訓練時每張目標訓練圖的增強份數。</summary>
    public int CopyPasteAugmentedCopies { get; set; } = 1;

    // ===== P1-1 損失設定（舊 model-meta.json 沒有這些欄位時預設 focal_dice、0.3、0.7、false、0.25） =====

    /// <summary>P1-1：訓練此模型使用的損失模式（"focal_dice" 或 "focal_tversky"）。</summary>
    public string LossMode { get; set; } = "focal_dice";
    /// <summary>P1-1：Tversky Alpha（誤報權重）。</summary>
    public double TverskyAlpha { get; set; } = 0.3;
    /// <summary>P1-1：Tversky Beta（漏檢權重）。</summary>
    public double TverskyBeta { get; set; } = 0.7;
    /// <summary>P1-1：是否啟用像素級困難樣本挖掘。</summary>
    public bool UsePixelOhem { get; set; }
    /// <summary>P1-1：困難背景保留比例。</summary>
    public double OhemTopKRatio { get; set; } = 0.25;

    // ===== P1-7 續訓舊樣本回放（Incremental Replay，預設關閉，對從頭訓練與舊專案無影響） =====

    /// <summary>P1-7：在續訓（TrainMode.Resume）時自動混入前版訓練樣本以防遺忘（預設 false）。</summary>
    public bool EnableReplayOnResume { get; set; }
    /// <summary>P1-7：續訓時從可用舊樣本中抽樣混入的比例（0.0～1.0，預設 0.5）。</summary>
    public double ReplayOldSampleRatio { get; set; } = 0.5;
    /// <summary>P1-7：在可用舊樣本足夠時，至少保留的舊樣本張數（0～10000，預設 0）。</summary>
    public int ReplayMinSamples { get; set; }
    /// <summary>P1-7：續訓回放分層抽樣種子（0 表示跟隨訓練 Seed，確保完全可重現）。</summary>
    public int ReplaySeed { get; set; }

    // ===== 預訓練權重微調（載入既有 .vzmodel／.pt 作為微調起跑權重） =====

    /// <summary>預訓練模型或權重路徑（支援 .vzmodel 與 .pt；留空表示從頭訓練）。</summary>
    public string? PretrainedModelPath { get; set; }
    /// <summary>微調學習率倍率（0.01～2.0，預設 0.25；僅在指定 PretrainedModelPath 時套用）。</summary>
    public double FineTuneLrScale { get; set; } = PretrainedWeightsLoader.DefaultFineTuneLrScale;

    /// <summary>取得本次訓練實際使用的學習率（指定預訓練權重時套用 FineTuneLrScale）。</summary>
    public double GetEffectiveLearningRate() =>
        PretrainedWeightsLoader.ComputeEffectiveLearningRate(LearningRate, PretrainedModelPath, FineTuneLrScale);

    /// <summary>P1-7：取出續訓舊樣本回放設定（已夾限）。</summary>
    public TrainingReplaySettings GetReplaySettings()
    {
        var s = new TrainingReplaySettings
        {
            EnableReplayOnResume = EnableReplayOnResume,
            ReplayOldSampleRatio = ReplayOldSampleRatio,
            ReplayMinSamples = ReplayMinSamples,
            ReplaySeed = ReplaySeed
        };
        s.Clamp();
        return s;
    }
    /// <summary>P0-4：訓練時瑕疵貼紙增強實際產生的合成樣本數。</summary>
    public int CopyPasteGeneratedCount { get; set; }
    /// <summary>P1-7：目前活躍模型對應的版本快照識別碼（舊專案無此欄位時為空字串）。</summary>
    public string ActiveVersionId { get; set; } = "";
    /// <summary>訓練時使用的基礎學習率（舊模型無此欄位預設 0.001）。</summary>
    public double LearningRate { get; set; } = 0.001;
    /// <summary>學習率排程模式（"cosine_annealing" 或 "constant"）。</summary>
    public string LrScheduleMode { get; set; } = "cosine_annealing";
    /// <summary>餘弦退火前的線性暖身輪數。</summary>
    public int WarmupEpochs { get; set; }
    /// <summary>餘弦退火最低學習率比例（預設 0.05）。</summary>
    public double MinLrRatio { get; set; } = 0.05;

    /// <summary>P0-3：取出切片設定（已夾限）。</summary>
    public VzAiStudio.Core.Segmentation.SegmentationTileSettings GetTileSettings()
    {
        var s = new VzAiStudio.Core.Segmentation.SegmentationTileSettings
        {
            EnableTiling = EnableTiling,
            TileWidth = TileWidth,
            TileHeight = TileHeight,
            TileOverlap = TileOverlap,
            ForegroundTileRatio = ForegroundTileRatio
        };
        s.Clamp();
        return s;
    }
}

/// <summary>模型耗時統計。</summary>
public sealed class ModelTimingStats
{
    public double TotalMs { get; set; }
    public double ImageAvgMs { get; set; }
    public double ImageMaxMs { get; set; }
    public double EpochAvgMs { get; set; }
    public double EpochMaxMs { get; set; }
}

/// <summary>「更多」表的一列（訓練集或測試集）。</summary>
public sealed class EvaluationMoreRow
{
    public string SplitName { get; set; } = "";
    public double PixelRecall { get; set; }
    public double PixelPrecision { get; set; }
    public int LabeledCount { get; set; }
    public int RecalledCount { get; set; }
    public double RegionPrecision { get; set; }
    public double RegionRecall { get; set; }
    public bool PixelRecallAvailable { get; set; } = true;
    public bool PixelPrecisionAvailable { get; set; } = true;
    public string PixelRecallUnavailableReason { get; set; } = "";
    public string PixelPrecisionUnavailableReason { get; set; } = "";
    public bool RegionPrecisionAvailable { get; set; } = true;
    public bool RegionRecallAvailable { get; set; } = true;
    public string RegionPrecisionUnavailableReason { get; set; } = "";
    public string RegionRecallUnavailableReason { get; set; } = "";
}

/// <summary>類別概覽。</summary>
public sealed class ClassOverviewRow
{
    public byte ClassId { get; set; }
    public string ClassName { get; set; } = "";
    public int MissCount { get; set; }
    public int OverCount { get; set; }
    public double Precision { get; set; }
    public double Recall { get; set; }
    public bool PrecisionAvailable { get; set; } = true;
    public bool RecallAvailable { get; set; } = true;
    public string PrecisionUnavailableReason { get; set; } = "";
    public string RecallUnavailableReason { get; set; } = "";
    /// <summary>類別概覽顯示用：可計算時為百分比，否則為無法計算原因。</summary>
    public string PrecisionText => PixelMetricCalculator.FormatPercent(PrecisionAvailable, Precision, PrecisionUnavailableReason);
    /// <summary>類別概覽顯示用：可計算時為百分比，否則為無法計算原因。</summary>
    public string RecallText => PixelMetricCalculator.FormatPercent(RecallAvailable, Recall, RecallUnavailableReason);
}

/// <summary>綜合指標。</summary>
public sealed class AggregateMetrics
{
    public double TrainPrecision { get; set; }
    public double TrainRecall { get; set; }
    public double TestPrecision { get; set; }
    public double TestRecall { get; set; }
    public bool TrainPrecisionAvailable { get; set; } = true;
    public bool TrainRecallAvailable { get; set; } = true;
    public bool TestPrecisionAvailable { get; set; } = true;
    public bool TestRecallAvailable { get; set; } = true;
    public string TrainPrecisionUnavailableReason { get; set; } = "";
    public string TrainRecallUnavailableReason { get; set; } = "";
    public string TestPrecisionUnavailableReason { get; set; } = "";
    public string TestRecallUnavailableReason { get; set; } = "";
    /// <summary>訓練後診斷：模型是否幾乎沒有預測出前景。</summary>
    public string ForegroundWarning { get; set; } = "";
    public int ImageCorrect { get; set; }
    public int ImageWrong { get; set; }
    public double ImageCorrectRatio { get; set; }
    public double ImageWrongRatio { get; set; }
    public List<string> CorrectImageIds { get; set; } = new();
    public List<string> WrongImageIds { get; set; } = new();
    public int RegionMiss { get; set; }
    public int RegionOver { get; set; }
    public List<string> MissImageIds { get; set; } = new();
    public List<string> OverImageIds { get; set; } = new();
}

/// <summary>混淆矩陣儲存格。</summary>
public sealed class ConfusionCell
{
    public string GroundTruth { get; set; } = "";
    public string Prediction { get; set; } = "";
    public int Count { get; set; }
    public double Probability { get; set; }
    public List<string> ImageIds { get; set; } = new();
}

/// <summary>混淆矩陣。</summary>
public sealed class ConfusionMatrixResult
{
    public List<string> Labels { get; set; } = new();
    public List<ConfusionCell> Cells { get; set; } = new();
    public ConfusionLevel Level { get; set; }
    public ConfusionDisplayMode DisplayMode { get; set; }
    public ConfusionScope Scope { get; set; }
}

/// <summary>完整評估報告。</summary>
public sealed class EvaluationReport
{
    public string Format { get; set; } = "vzeval";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public AggregateMetrics Aggregate { get; set; } = new();
    public List<ClassOverviewRow> ClassOverview { get; set; } = new();
    public ModelTimingStats Timing { get; set; } = new();
    public List<EvaluationMoreRow> MoreTable { get; set; } = new();
    public ConfusionMatrixResult? LastMatrix { get; set; }
}

/// <summary>單張影像的評估輸入。</summary>
public sealed class EvaluationImageSample
{
    public string ImageId { get; set; } = "";
    public string FileName { get; set; } = "";
    public List<string> ImageTagIds { get; set; } = new();
    public List<string> ViewTagIds { get; set; } = new();
    public bool InTrainSet { get; set; }
    public bool InTestSet { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public ushort[] GroundTruth { get; set; } = [];
    public ushort[] Prediction { get; set; } = [];
    public byte[]? Ignore { get; set; }

    /// <summary>P1-3：真實推理機率圖快取（沒有推理快取時為 null，該影像不列入升級評估）。</summary>
    public ProbabilityMap? Probability { get; set; }

    /// <summary>P1-3：與影像同尺寸的原圖灰階（啟用背景灰階差過濾時使用，可為 null）。</summary>
    public byte[]? Gray { get; set; }
}

/// <summary>閾值後的區域。</summary>
public sealed class PredictedRegion
{
    public byte ClassId { get; set; }
    public int Area { get; set; }
    public double LongSide { get; set; }
    public double ShortSide { get; set; }
    public double Score { get; set; }
    public int MinX { get; set; }
    public int MinY { get; set; }
    public int MaxX { get; set; }
    public int MaxY { get; set; }
    public List<int> PixelIndices { get; set; } = new();

    /// <summary>長寬比＝外接框長邊／短邊。</summary>
    public double AspectRatio { get; set; } = 1;

    /// <summary>區域平均灰階（未提供原圖灰階時為 -1）。</summary>
    public double MeanGray { get; set; } = -1;

    /// <summary>與周圍背景環的平均灰階差絕對值（未計算時為 -1）。</summary>
    public double BackgroundGrayDiff { get; set; } = -1;

    /// <summary>被過濾的繁體中文原因（有效區域為空字串）。</summary>
    public string FilterReason { get; set; } = "";
}

/// <summary>閾值引擎輸出。</summary>
public sealed class ThresholdApplyResult
{
    public ushort[] Mask { get; set; } = [];
    public List<PredictedRegion> Regions { get; set; } = new();

    /// <summary>被後處理過濾掉的區域（含繁體中文 FilterReason），供 UI 如實顯示「已過濾」。</summary>
    public List<PredictedRegion> FilteredRegions { get; set; } = new();

    /// <summary>啟用背景灰階差但未取得原圖灰階而略過該條件時為 true。</summary>
    public bool BackgroundGrayDiffSkipped { get; set; }
}

/// <summary>原生裝置探測結果。</summary>
public sealed class NativeDeviceProbe
{
    public bool HasLibTorch { get; set; }
    public string TorchVersion { get; set; } = "";
    public bool CudaAvailable { get; set; }
    public int DeviceCount { get; set; }
    public string DeviceName { get; set; } = "";
    public double VramTotalMb { get; set; }
    public double VramFreeMb { get; set; }
    public string Message { get; set; } = "";
    public bool DllLoaded { get; set; }
    public bool NvCudaPresent { get; set; }
    public bool LibTorchHasCuda { get; set; }
    public string LoadFailureKind { get; set; } = "";
    public string ResolvedDevice { get; set; } = "";
}

/// <summary>訓練樣本（已解碼緩衝）。</summary>
public sealed class SegmentationTrainSample
{
    public string ImageId { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public int Channels { get; set; } = 3;
    public byte[] Image { get; set; } = [];
    public ushort[] Label { get; set; } = [];
    public byte[] Focus { get; set; } = [];
    public byte[] Ignore { get; set; } = [];
    public byte[]? ReferenceImage { get; set; }
}

/// <summary>機率圖。</summary>
public sealed class ProbabilityMap
{
    public int Width { get; set; }
    public int Height { get; set; }
    public int NumClasses { get; set; }
    public float[] Scores { get; set; } = []; // [c, y, x]
    public double ElapsedMs { get; set; }

    public float At(int c, int x, int y) => Scores[(c * Height + y) * Width + x];
}

/// <summary>原生呼叫結果。</summary>
public sealed class NativeCallResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public string Json { get; init; } = "";
}

/// <summary>P0-1 分割後處理形態學運算種類。</summary>
public enum SegmentationMorphologyOperation
{
    /// <summary>不套用。</summary>
    None = 0,
    /// <summary>開運算（先腐蝕再膨脹），去除孤立雜點。</summary>
    Open = 1,
    /// <summary>閉運算（先膨脹再腐蝕），補齊細縫。</summary>
    Close = 2,
    /// <summary>先開後閉。</summary>
    OpenThenClose = 3,
    /// <summary>先閉後開。</summary>
    CloseThenOpen = 4
}

/// <summary>極速判定模式中單一前景類別的缺陷統計。</summary>
public sealed class FastDecisionClassStat
{
    public int ClassId { get; set; }
    public long Area { get; set; }
    public double MaxScore { get; set; }
    public int BboxX { get; set; }
    public int BboxY { get; set; }
    public int BboxWidth { get; set; }
    public int BboxHeight { get; set; }
}

/// <summary>極速判定模式中單張影像的判定結果（免拷貝機率熱圖）。</summary>
public sealed class FastDecisionItem
{
    public int Index { get; set; }
    public bool IsNg { get; set; }
    public long TotalDefectPixels { get; set; }
    public double MaxScore { get; set; }
    public List<FastDecisionClassStat> Classes { get; set; } = new();
}

/// <summary>極速判定模式完整回應。</summary>
public sealed class FastDecisionResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public double ElapsedMs { get; set; }
    public bool Fp16 { get; set; }
    public string Precision { get; set; } = "fp32";
    public string PrecisionMessage { get; set; } = "";
    public string Device { get; set; } = "";
    public string ResolvedDevice { get; set; } = "";
    public bool ModelCacheHit { get; set; }
    public List<FastDecisionItem> Items { get; set; } = new();
}
