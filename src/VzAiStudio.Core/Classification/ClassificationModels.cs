namespace VzAiStudio.Core.Classification;

/// <summary>分類類別（顏色唯一）。</summary>
public sealed class ClassificationLabelClass
{
    public byte Id { get; set; }
    public string Name { get; set; } = "";
    public string Color { get; set; } = "#3B9EFF";
    public bool Visible { get; set; } = true;
}

/// <summary>分類調色盤。</summary>
public sealed class ClassificationPalette
{
    public List<ClassificationLabelClass> Classes { get; set; } = new();
    public string DrawingColor { get; set; } = "#FFFFFF";
    public bool UseDefaultLabel { get; set; } = true;
    public byte DefaultLabelId { get; set; } = 1;
    public byte SelectedLabelId { get; set; } = 1;
}

/// <summary>單一視圖的分類標注記錄。</summary>
public sealed class ClassificationViewRecord
{
    public string ViewId { get; set; } = "full";
    public byte ClassId { get; set; }
    public ClassificationImageStatus Status { get; set; } = ClassificationImageStatus.Unlabeled;
    public bool HasIgnore { get; set; }
}

/// <summary>單張／視圖分類標注。點標籤即可，不做像素標注。</summary>
public sealed class ClassificationImageRecord
{
    public string ImageId { get; set; } = "";
    public byte ClassId { get; set; }
    public ClassificationImageStatus Status { get; set; } = ClassificationImageStatus.Unlabeled;
    public bool HasIgnore { get; set; }
    public bool HasReferenceImage { get; set; }
    public string? ReferenceImageId { get; set; }
    public Dictionary<string, ClassificationViewRecord> Views { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>分類標注文件。</summary>
public sealed class ClassificationAnnotationDocument
{
    public string Format { get; set; } = "vzcls";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public ClassificationPalette Palette { get; set; } = new();
    public Dictionary<string, ClassificationImageRecord> Images { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>分類訓練參數。</summary>
public sealed class ClassificationTrainConfig
{
    public Training.ChannelMode ChannelMode { get; set; } = Training.ChannelMode.Color;
    public int Epochs { get; set; } = 20;
    public int BatchSize { get; set; } = 32;
    public Training.TrainMode TrainMode { get; set; } = Training.TrainMode.Regular;
    public ClassificationArchitecture Architecture { get; set; } = ClassificationArchitecture.Fast;
    public int InputWidth { get; set; } = 128;
    public int InputHeight { get; set; } = 128;
    public bool DetectSmallObjects { get; set; }
    public bool ContrastiveLearning { get; set; }
    public int ExtraEpochs { get; set; }
    public Training.GeometryAugmentConfig Geometry { get; set; } = new();
    public Training.PreprocessAugmentConfig Preprocess { get; set; } = new();
    public Training.ComputeDeviceMode DeviceMode { get; set; } = Training.ComputeDeviceMode.Auto;
    public int CpuThreads { get; set; }
    public int Seed { get; set; }
    /// <summary>跨模組預訓練微調權重（.vzmodel 或 .pt）。空白表示從頭訓練。</summary>
    public string? PretrainedModelPath { get; set; }
    /// <summary>微調學習率倍率（僅在指定 PretrainedModelPath 時套用）。</summary>
    public double FineTuneLrScale { get; set; } = Training.PretrainedWeightsLoader.DefaultFineTuneLrScale;

    public void Clamp()
    {
        Epochs = Math.Clamp(Epochs, 1, 20000);
        BatchSize = Math.Clamp(BatchSize, 1, 512);
        InputWidth = Math.Clamp(InputWidth, 32, 10240);
        InputHeight = Math.Clamp(InputHeight, 32, 10240);
        ExtraEpochs = Math.Clamp(ExtraEpochs, 0, 20000);
        Geometry ??= new Training.GeometryAugmentConfig();
        Preprocess ??= new Training.PreprocessAugmentConfig();
        Preprocess.Lighting = Math.Clamp(Preprocess.Lighting, 0, 2);
        Preprocess.Contrast = Math.Clamp(Preprocess.Contrast, 0, 2);
        Preprocess.Noise = Math.Clamp(Preprocess.Noise, 0, 2);
        Preprocess.Sharpen = Math.Clamp(Preprocess.Sharpen, -1, 1);
        Preprocess.ColorFilter = Math.Clamp(Preprocess.ColorFilter, 0, 2);
        Preprocess.LightingGradient = Math.Clamp(Preprocess.LightingGradient, 0, 2);
        if (ChannelMode == Training.ChannelMode.Grayscale)
            Preprocess.ColorFilter = 0;
        CpuThreads = CpuThreads <= 0 ? 0 : Math.Clamp(CpuThreads, 1, 256);
        PretrainedModelPath = string.IsNullOrWhiteSpace(PretrainedModelPath) ? null : PretrainedModelPath.Trim();
        FineTuneLrScale = Training.PretrainedWeightsLoader.ClampFineTuneLrScale(FineTuneLrScale);
    }
}

/// <summary>分類推理參數。</summary>
public sealed class ClassificationInferConfig
{
    public int BatchSize { get; set; } = 1;
    public Training.InferMode InferMode { get; set; } = Training.InferMode.FastStart;
    public bool ShowHeatmap { get; set; } = true;
    public double HeatmapOpacity { get; set; } = 0.45;
    public Training.ComputeDeviceMode DeviceMode { get; set; } = Training.ComputeDeviceMode.Auto;
    public int CpuThreads { get; set; }

    public void Clamp()
    {
        BatchSize = Math.Clamp(BatchSize, 1, 512);
        HeatmapOpacity = Math.Clamp(HeatmapOpacity, 0, 1);
        CpuThreads = CpuThreads <= 0 ? 0 : Math.Clamp(CpuThreads, 1, 256);
    }

    public bool UseFp16 => InferMode == Training.InferMode.UltraFast;

    public string InferModeHonestyNote =>
        "未連結 TensorRT。快速啟動＝批次 1／FP32；極速推理（高精度）＝較大批次／FP32；極速推理＝較大批次，且僅 CUDA 才用 FP16。CPU 一律 float32。熱力圖為真實 CAM。";
}

/// <summary>分類推理快取（含 CAM 熱力圖）。</summary>
public sealed class ClassificationPredictionCache
{
    public string Format { get; set; } = "vzclsprd";
    public int FormatVersion { get; set; } = 1;
    public string ImageId { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public byte PredictedClassId { get; set; }
    public double Confidence { get; set; }
    public double ElapsedMs { get; set; }
    public List<double> Scores { get; set; } = new();
    public float[] Heatmap { get; set; } = [];
}

/// <summary>樣本分佈一列。</summary>
public sealed class ClassificationDistributionRow
{
    public byte ClassId { get; set; }
    public string ClassName { get; set; } = "";
    public int TrainCount { get; set; }
    public int TestCount { get; set; }
    public int TotalCount => TrainCount + TestCount;
}

/// <summary>對比學習防呆結果。</summary>
public sealed class ContrastiveGuardResult
{
    public bool Allowed { get; init; }
    public string Message { get; init; } = "";
}
