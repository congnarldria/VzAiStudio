using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Anomaly;

public enum UnsupervisedArchitecture
{
    Simple = 0,
    Complex = 1
}

/// <summary>非監督分割模型模式：快速重建自編碼器（預設）或高精度 DRAEM 雙子網路。</summary>
public enum UnsupervisedSegModelMode
{
    Autoencoder = 0,
    Draem = 1,
    /// <summary>PatchCore：預訓練骨幹特徵記憶庫＋最近鄰距離，只做一次特徵擷取，沒有 epoch 迭代。</summary>
    PatchCore = 2,
    /// <summary>EfficientAD：凍結 teacher PDN、訓練 student 與 autoencoder，只用 OK 圖。</summary>
    EfficientAd = 3
}

/// <summary>EfficientAD 訓練參數。輸入尺寸 0 表示使用 256×256。</summary>
public sealed class EfficientAdConfig
{
    public const string NativeArchitecture = "efficientad";
    public const string Small = "small";
    public const string Medium = "medium";
    public const string TestSize = "tiny-test";

    public string ModelSize { get; set; } = Small;
    /// <summary>teacher 權重檔（.vzead）。空白時到預設資料夾尋找。</summary>
    public string? TeacherWeightsPath { get; set; }
    public int InputWidth { get; set; }
    public int InputHeight { get; set; }
    /// <summary>訓練步數。0 表示依 Epochs × OK 圖張數決定。</summary>
    public int TrainSteps { get; set; }

    public void Clamp()
    {
        ModelSize = (ModelSize ?? "").Trim().ToLowerInvariant();
        if (ModelSize is "s" or "efficientad-s") ModelSize = Small;
        if (ModelSize is "m" or "efficientad-m") ModelSize = Medium;
        if (ModelSize != Medium && ModelSize != TestSize) ModelSize = Small;
        TeacherWeightsPath = string.IsNullOrWhiteSpace(TeacherWeightsPath) ? null : TeacherWeightsPath!.Trim();
        InputWidth = InputWidth <= 0 || InputHeight <= 0 ? 0 : Math.Clamp(InputWidth, 256, 2048);
        InputHeight = InputWidth == 0 ? 0 : Math.Clamp(InputHeight, 256, 2048);
        TrainSteps = Math.Clamp(TrainSteps, 0, 200000);
    }
}

/// <summary>PatchCore 訓練參數。輸入尺寸 0 表示依影像長寬比自動決定（約 256×256 的像素量）。</summary>
public sealed class PatchCoreConfig
{
    public const string NativeArchitecture = "patchcore";
    public const string ResNet18 = "resnet18";
    public const string WideResNet50 = "wide_resnet50_2";
    public const string TestBackbone = "tiny-test";

    public string Backbone { get; set; } = ResNet18;
    /// <summary>骨幹權重檔（.vzbb）。空白時到預設資料夾尋找。</summary>
    public string? BackboneWeightsPath { get; set; }
    public double CoresetRatio { get; set; } = 0.1;
    public int MaxMemoryBank { get; set; } = 3000;
    /// <summary>特徵降維後的維度，0 表示依骨幹自動決定。</summary>
    public int FeatureDim { get; set; }
    public int InputWidth { get; set; }
    public int InputHeight { get; set; }
    /// <summary>預設門檻相對 OK 圖距離上限的倍率。</summary>
    public double ThresholdMargin { get; set; } = 1.05;

    public void Clamp()
    {
        Backbone = (Backbone ?? "").Trim().ToLowerInvariant();
        if (Backbone != WideResNet50 && Backbone != TestBackbone) Backbone = ResNet18;
        BackboneWeightsPath = string.IsNullOrWhiteSpace(BackboneWeightsPath) ? null : BackboneWeightsPath!.Trim();
        CoresetRatio = double.IsNaN(CoresetRatio) ? 0.1 : Math.Clamp(CoresetRatio, 0.001, 1.0);
        MaxMemoryBank = Math.Clamp(MaxMemoryBank, 16, 200000);
        FeatureDim = FeatureDim <= 0 ? 0 : Math.Clamp(FeatureDim, 8, 1536);
        InputWidth = InputWidth <= 0 || InputHeight <= 0 ? 0 : Math.Clamp(InputWidth, 32, 2048);
        InputHeight = InputWidth == 0 ? 0 : Math.Clamp(InputHeight, 32, 2048);
        ThresholdMargin = double.IsNaN(ThresholdMargin) ? 1.05 : Math.Clamp(ThresholdMargin, 0.5, 5.0);
    }
}

public enum UnsupervisedImageStatus
{
    Unlabeled = 0,
    Ok = 1,
    Ng = 2
}

/// <summary>非監督分割訓練參數。</summary>
public sealed class UnsupervisedSegTrainConfig
{
    public UnsupervisedSegModelMode ModelMode { get; set; } = UnsupervisedSegModelMode.Autoencoder;
    public UnsupervisedArchitecture Architecture { get; set; } = UnsupervisedArchitecture.Simple;

    /// <summary>解析傳給原生引擎的 architecture 名稱（DRAEM 回傳 draem，其餘沿用既有 Simple/Complex）。</summary>
    public string ResolveNativeArchitecture() => ModelMode == UnsupervisedSegModelMode.EfficientAd ? EfficientAdConfig.NativeArchitecture
        : ModelMode == UnsupervisedSegModelMode.PatchCore ? PatchCoreConfig.NativeArchitecture
        : ModelMode == UnsupervisedSegModelMode.Draem ? "draem" : Architecture.ToString();
    public PatchCoreConfig? PatchCore { get; set; }
    public EfficientAdConfig? EfficientAd { get; set; }
    public bool LogicDefect { get; set; }
    public bool TileTrain { get; set; }
    public int MaxPrecision { get; set; } = 1;
    public ChannelMode ChannelMode { get; set; } = ChannelMode.Color;
    public int Epochs { get; set; } = 20;
    public int BatchSize { get; set; } = 8;
    public int InputWidth { get; set; } = 128;
    public int InputHeight { get; set; } = 128;
    public TrainMode TrainMode { get; set; } = TrainMode.Regular;
    public int ExtraEpochs { get; set; }
    public ComputeDeviceMode DeviceMode { get; set; } = ComputeDeviceMode.Auto;
    public int CpuThreads { get; set; }
    public int Seed { get; set; }
    public GeometryAugmentConfig Geometry { get; set; } = new();
    public PreprocessAugmentConfig Preprocess { get; set; } = new();
    /// <summary>跨模組預訓練微調權重（.vzmodel 或 .pt）。空白表示從頭訓練。</summary>
    public string? PretrainedModelPath { get; set; }
    /// <summary>微調學習率倍率（僅在指定 PretrainedModelPath 時套用）。</summary>
    public double FineTuneLrScale { get; set; } = PretrainedWeightsLoader.DefaultFineTuneLrScale;

    public void Clamp()
    {
        MaxPrecision = Math.Clamp(MaxPrecision, 1, 20);
        Epochs = Math.Clamp(Epochs, 1, 20000);
        BatchSize = Math.Clamp(BatchSize, 1, 512);
        InputWidth = Math.Clamp(InputWidth, 32, 10240);
        InputHeight = Math.Clamp(InputHeight, 32, 10240);
        CpuThreads = Math.Clamp(CpuThreads, 0, 256);
        ExtraEpochs = Math.Clamp(ExtraEpochs, 0, 20000);
        PretrainedModelPath = string.IsNullOrWhiteSpace(PretrainedModelPath) ? null : PretrainedModelPath.Trim();
        FineTuneLrScale = PretrainedWeightsLoader.ClampFineTuneLrScale(FineTuneLrScale);
        if (ModelMode == UnsupervisedSegModelMode.PatchCore) PatchCore ??= new PatchCoreConfig();
        PatchCore?.Clamp();
        if (ModelMode == UnsupervisedSegModelMode.EfficientAd) EfficientAd ??= new EfficientAdConfig();
        EfficientAd?.Clamp();
    }
}

/// <summary>非監督分割測試與後處理參數。變更閾值只重算，不重跑 GPU。</summary>
public sealed class UnsupervisedSegInferConfig
{
    public int InferBatch { get; set; } = 1;
    public double PixelThreshold { get; set; } = 0.5;
    public double RegionThreshold { get; set; } = 0.5;
    public double MinDefectDiameter { get; set; } = 1;
    public double FeatureMinArea { get; set; }
    public double FeatureMaxArea { get; set; } = 1_000_000;
    public double FeatureMinLongSide { get; set; }
    public double FeatureMaxLongSide { get; set; } = 100_000;
    public double FeatureMinShortSide { get; set; }
    public double FeatureMaxShortSide { get; set; } = 100_000;
    public ComputeDeviceMode DeviceMode { get; set; } = ComputeDeviceMode.Auto;
    public int CpuThreads { get; set; }
    public bool LogicDefect { get; set; }

    public double ScoreMax => ScoreDistributionEngine.ResolveScoreMax(LogicDefect);

    public void Clamp()
    {
        InferBatch = Math.Clamp(InferBatch, 1, 512);
        double max = ScoreMax;
        PixelThreshold = Math.Clamp(PixelThreshold, 0, max);
        RegionThreshold = Math.Clamp(RegionThreshold, 0, max);
        MinDefectDiameter = Math.Max(0, MinDefectDiameter);
        FeatureMinArea = Math.Max(0, FeatureMinArea);
        FeatureMaxArea = Math.Max(FeatureMinArea, FeatureMaxArea);
        FeatureMinLongSide = Math.Max(0, FeatureMinLongSide);
        FeatureMaxLongSide = Math.Max(FeatureMinLongSide, FeatureMaxLongSide);
        FeatureMinShortSide = Math.Max(0, FeatureMinShortSide);
        FeatureMaxShortSide = Math.Max(FeatureMinShortSide, FeatureMaxShortSide);
        CpuThreads = Math.Clamp(CpuThreads, 0, 256);
    }
}

/// <summary>非監督分類訓練參數。</summary>
public sealed class UnsupervisedClsTrainConfig
{
    public UnsupervisedArchitecture Architecture { get; set; } = UnsupervisedArchitecture.Simple;
    /// <summary>非 null 時改用 PatchCore 建模。</summary>
    public PatchCoreConfig? PatchCore { get; set; }
    /// <summary>非 null 時改用 EfficientAD 訓練。</summary>
    public EfficientAdConfig? EfficientAd { get; set; }
    public string ResolveNativeArchitecture() => EfficientAd != null ? EfficientAdConfig.NativeArchitecture
        : PatchCore != null ? PatchCoreConfig.NativeArchitecture : Architecture.ToString();
    public ChannelMode ChannelMode { get; set; } = ChannelMode.Color;
    public int Epochs { get; set; } = 20;
    public int BatchSize { get; set; } = 8;
    public int InputWidth { get; set; } = 128;
    public int InputHeight { get; set; } = 128;
    public TrainMode TrainMode { get; set; } = TrainMode.Regular;
    public int ExtraEpochs { get; set; }
    public ComputeDeviceMode DeviceMode { get; set; } = ComputeDeviceMode.Auto;
    public int CpuThreads { get; set; }
    public int Seed { get; set; }
    public GeometryAugmentConfig Geometry { get; set; } = new();
    public PreprocessAugmentConfig Preprocess { get; set; } = new();
    /// <summary>跨模組預訓練微調權重（.vzmodel 或 .pt）。空白表示從頭訓練。</summary>
    public string? PretrainedModelPath { get; set; }
    /// <summary>微調學習率倍率（僅在指定 PretrainedModelPath 時套用）。</summary>
    public double FineTuneLrScale { get; set; } = PretrainedWeightsLoader.DefaultFineTuneLrScale;

    public void Clamp()
    {
        Epochs = Math.Clamp(Epochs, 1, 20000);
        BatchSize = Math.Clamp(BatchSize, 1, 512);
        InputWidth = Math.Clamp(InputWidth, 32, 10240);
        InputHeight = Math.Clamp(InputHeight, 32, 10240);
        CpuThreads = Math.Clamp(CpuThreads, 0, 256);
        ExtraEpochs = Math.Clamp(ExtraEpochs, 0, 20000);
        PretrainedModelPath = string.IsNullOrWhiteSpace(PretrainedModelPath) ? null : PretrainedModelPath.Trim();
        FineTuneLrScale = PretrainedWeightsLoader.ClampFineTuneLrScale(FineTuneLrScale);
        PatchCore?.Clamp();
        EfficientAd?.Clamp();
    }
}

/// <summary>非監督分類測試參數。分數 &lt; NG 閾值為 OK，&gt;= 為 NG。</summary>
public sealed class UnsupervisedClsInferConfig
{
    public int InferBatch { get; set; } = 1;
    public double NgThreshold { get; set; } = 0.5;
    public bool AutoDefectRadius { get; set; } = true;
    public double DefectRadius { get; set; } = 8;
    public ComputeDeviceMode DeviceMode { get; set; } = ComputeDeviceMode.Auto;
    public int CpuThreads { get; set; }

    public void Clamp()
    {
        InferBatch = Math.Clamp(InferBatch, 1, 512);
        NgThreshold = Math.Clamp(NgThreshold, 0, 1);
        DefectRadius = Math.Max(0, DefectRadius);
        CpuThreads = Math.Clamp(CpuThreads, 0, 256);
    }
}

public sealed class UnsupervisedImageRecord
{
    public string ImageId { get; set; } = "";
    public UnsupervisedImageStatus Status { get; set; } = UnsupervisedImageStatus.Unlabeled;
    public bool HasDefectMask { get; set; }
}

public sealed class UnsupervisedSegAnnotationDocument
{
    public string Format { get; set; } = "vzuseg";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public Dictionary<string, UnsupervisedImageRecord> Images { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class UnsupervisedClsAnnotationDocument
{
    public string Format { get; set; } = "vzucls";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public Dictionary<string, UnsupervisedImageRecord> Images { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class UnsupervisedScoreCache
{
    public string ImageId { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public double ImageScore { get; set; }
    public double ElapsedMs { get; set; }
    public float[] Scores { get; set; } = [];
}

public sealed class UnsupervisedClsPrediction
{
    public string ImageId { get; set; } = "";
    public double Score { get; set; }
    public string Judgment { get; set; } = "OK";
    public double DefectRadius { get; set; }
    public double ElapsedMs { get; set; }
}

public sealed class UnsupervisedRegion
{
    public int Area { get; set; }
    public double LongSide { get; set; }
    public double ShortSide { get; set; }
    public double Score { get; set; }
    public double Diameter { get; set; }
    public int MinX { get; set; }
    public int MinY { get; set; }
    public int MaxX { get; set; }
    public int MaxY { get; set; }
    public List<int> PixelIndices { get; set; } = [];
}

public sealed class UnsupervisedSegPostResult
{
    public byte[] Mask { get; set; } = [];
    public List<UnsupervisedRegion> Regions { get; set; } = [];
    public double ImageScore { get; set; }
    public bool IsNg { get; set; }
}

/// <summary>非監督分割結果統計不含類別，對齊工廠模式。</summary>
public sealed class UnsupervisedSegStats
{
    public int ImageCount { get; set; }
    public int NgImageCount { get; set; }
    public int RegionCount { get; set; }
    public double TotalArea { get; set; }
    public double MeanScore { get; set; }
    public double MeanElapsedMs { get; set; }
}

public sealed class UnsupervisedTrainSample
{
    public string ImageId { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public int Channels { get; set; } = 3;
    public byte[] Image { get; set; } = [];
    /// <summary>每列位元組數（含 BMP 補齊），0 表示緊密排列。目前僅 PatchCore 訓練使用。</summary>
    public int Stride { get; set; }
    public UnsupervisedImageStatus Status { get; set; } = UnsupervisedImageStatus.Ok;
}

public sealed class GuardResult
{
    public bool Allowed { get; set; }
    public string Message { get; set; } = "";
}

/// <summary>非監督訓練只收 OK 圖。訓練集若含標記缺陷圖則擋下。</summary>
public static class UnsupervisedOkGuard
{
    public static GuardResult Evaluate(IEnumerable<UnsupervisedTrainSample> samples, IReadOnlyCollection<string>? trainIds = null)
    {
        var list = samples?.ToList() ?? [];
        if (trainIds is not null)
            list = list.Where(s => trainIds.Contains(s.ImageId)).ToList();
        if (list.Count == 0)
            return new GuardResult { Allowed = false, Message = "沒有可用的 OK 訓練圖。" };
        var bad = list.Where(s => s.Status == UnsupervisedImageStatus.Ng).Select(s => s.ImageId).ToList();
        if (bad.Count > 0)
        {
            return new GuardResult
            {
                Allowed = false,
                Message = "非監督訓練只能使用 OK 圖。訓練集含有標記缺陷圖：" + string.Join("、", bad) + "。請移到測試集或改為 OK。"
            };
        }

        return new GuardResult { Allowed = true, Message = "訓練集皆為 OK 圖。" };
    }
}

