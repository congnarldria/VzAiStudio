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
    Draem = 1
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
    public string ResolveNativeArchitecture() => ModelMode == UnsupervisedSegModelMode.Draem ? "draem" : Architecture.ToString();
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

