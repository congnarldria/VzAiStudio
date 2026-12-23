using VzAiStudio.Core.Viewing;

namespace VzAiStudio.Core.Training;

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
    public double HardExampleRate { get; set; }
    public PrecisionLevelMode PrecisionMode { get; set; } = PrecisionLevelMode.AutoRecommend;
    public int PrecisionLevel { get; set; } = 1;
    public int? CustomInputWidth { get; set; }
    public int? CustomInputHeight { get; set; }
    public SegmentationArchitecture Architecture { get; set; } = SegmentationArchitecture.SmallDefect;
    public bool StableTransform { get; set; }
    public GeometryAugmentConfig Geometry { get; set; } = new();
    public PreprocessAugmentConfig Preprocess { get; set; } = new();
    /// <summary>Auto／CUDA／CPU。無顯卡時 Auto 會退回 CPU。</summary>
    public ComputeDeviceMode DeviceMode { get; set; } = ComputeDeviceMode.Auto;
    /// <summary>CPU 執行緒數；0 表示使用處理器核心數。</summary>
    public int CpuThreads { get; set; }
    /// <summary>舊欄位：false 等同強制 CPU。新程式請用 DeviceMode。</summary>
    public bool PreferCuda { get; set; } = true;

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
    public AutoSplitSettings AutoSplit { get; set; } = new();

    public void Clamp()
    {
        BatchSize = Math.Clamp(BatchSize, 1, 512);
        PixelThreshold = Math.Clamp(PixelThreshold, 0, 1);
        RegionThreshold = Math.Clamp(RegionThreshold, 0, 1);
        FeatureThresholds ??= new List<ClassFeatureThreshold>();
        AutoSplit ??= new AutoSplitSettings();
        if (InferMode == InferMode.FastStart)
            BatchSize = Math.Max(1, BatchSize);
        CpuThreads = CpuThreads <= 0 ? 0 : Math.Clamp(CpuThreads, 1, 256);
        if (!PreferCuda && DeviceMode == ComputeDeviceMode.Auto)
            DeviceMode = ComputeDeviceMode.Cpu;
    }

    /// <summary>極速推理才要求 FP16；實際是否啟用由裝置決策決定，CPU 一律關閉。</summary>
    public bool UseFp16 => InferMode == InferMode.UltraFast;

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
}

/// <summary>綜合指標。</summary>
public sealed class AggregateMetrics
{
    public double TrainPrecision { get; set; }
    public double TrainRecall { get; set; }
    public double TestPrecision { get; set; }
    public double TestRecall { get; set; }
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
}

/// <summary>閾值引擎輸出。</summary>
public sealed class ThresholdApplyResult
{
    public ushort[] Mask { get; set; } = [];
    public List<PredictedRegion> Regions { get; set; } = new();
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
