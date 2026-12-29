using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Detection;

/// <summary>檢測類別（顏色唯一不可重複）。</summary>
public sealed class DetectionLabelClass
{
    public byte Id { get; set; }
    public string Name { get; set; } = "";
    public string Color { get; set; } = "#E74C3C";
    public bool Visible { get; set; } = true;
}

/// <summary>檢測標籤調色盤與繪製屬性。</summary>
public sealed class DetectionPalette
{
    public List<DetectionLabelClass> Classes { get; set; } = new();
    public string DrawingColor { get; set; } = "#FFFFFF";
    public double StrokeWidth { get; set; } = 2;
    public bool UseDefaultLabel { get; set; } = true;
    public byte DefaultLabelId { get; set; } = 1;
    public byte SelectedLabelId { get; set; } = 1;
    public double StandardBoxWidth { get; set; } = 32;
    public double StandardBoxHeight { get; set; } = 32;
}

/// <summary>單一檢測框（影像座標，左上＋寬高）。</summary>
public sealed class DetectionBox
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public byte ClassId { get; set; } = 1;
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double Score { get; set; } = 1;
    public bool Visible { get; set; } = true;

    public double CenterX => X + Width * 0.5;
    public double CenterY => Y + Height * 0.5;
    public double Area => Math.Max(0, Width) * Math.Max(0, Height);
    public double LongSide => Math.Max(Width, Height);
    public double ShortSide => Math.Min(Width, Height);
    public double Right => X + Width;
    public double Bottom => Y + Height;

    public DetectionBox Clone() => (DetectionBox)MemberwiseClone();

    public void Normalize()
    {
        if (Width < 0)
        {
            X += Width;
            Width = -Width;
        }

        if (Height < 0)
        {
            Y += Height;
            Height = -Height;
        }
    }

    public void ClampTo(int imageWidth, int imageHeight)
    {
        Normalize();
        X = Math.Clamp(X, 0, Math.Max(0, imageWidth - 1));
        Y = Math.Clamp(Y, 0, Math.Max(0, imageHeight - 1));
        Width = Math.Clamp(Width, 1, Math.Max(1, imageWidth - X));
        Height = Math.Clamp(Height, 1, Math.Max(1, imageHeight - Y));
    }
}

/// <summary>單一視圖的檢測框清單。</summary>
public sealed class DetectionViewRecord
{
    public string ViewId { get; set; } = "full";
    public int Width { get; set; }
    public int Height { get; set; }
    public List<DetectionBox> Boxes { get; set; } = new();
    public bool HasIgnore { get; set; }
}

/// <summary>單張影像的檢測狀態。</summary>
public sealed class DetectionImageRecord
{
    public string ImageId { get; set; } = "";
    public DetectionImageStatus Status { get; set; } = DetectionImageStatus.Unlabeled;
    public bool HasIgnore { get; set; }
    public Dictionary<string, DetectionViewRecord> Views { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>檢測標注文件（palette.vzdet.json）。框清單另存 boxes/。</summary>
public sealed class DetectionAnnotationDocument
{
    public string Format { get; set; } = "vzdet";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public DetectionPalette Palette { get; set; } = new();
    public Dictionary<string, DetectionImageRecord> Images { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>視圖框檔。</summary>
public sealed class DetectionBoxFile
{
    public string Format { get; set; } = "vzdetbox";
    public int FormatVersion { get; set; } = 1;
    public string ImageId { get; set; } = "";
    public string ViewId { get; set; } = "full";
    public int Width { get; set; }
    public int Height { get; set; }
    public List<DetectionBox> Boxes { get; set; } = new();
}

/// <summary>按類別的得分與特徵閾值。</summary>
public sealed class DetectionClassThreshold
{
    public byte ClassId { get; set; }
    public double ScoreThreshold { get; set; } = 0.3;
    public bool FeatureEnabled { get; set; }
    public int MinArea { get; set; }
    public int MaxArea { get; set; } = int.MaxValue;
    public double MinLongSide { get; set; }
    public double MaxLongSide { get; set; } = double.MaxValue;
    public double MinShortSide { get; set; }
    public double MaxShortSide { get; set; } = double.MaxValue;
}

/// <summary>檢測訓練參數。</summary>
public sealed class DetectionTrainConfig
{
    public Training.ChannelMode ChannelMode { get; set; } = Training.ChannelMode.Color;
    public int Epochs { get; set; } = 20;
    public int BatchSize { get; set; } = 4;
    public Training.TrainMode TrainMode { get; set; } = Training.TrainMode.Regular;
    public DetectionArchitecture Architecture { get; set; } = DetectionArchitecture.Simple;
    /// <summary>P2-1：檢測 CNN 速度／精度三檔預設，預設 Balanced 以維持向後相容。</summary>
    public DetectionSpeedPreset SpeedPreset { get; set; } = DetectionSpeedPreset.Balanced;
    public bool HighPrecision { get; set; }
    public int MaxSide { get; set; } = 512;
    public int? CustomInputWidth { get; set; }
    public int? CustomInputHeight { get; set; }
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
    /// <summary>DETR 系微調範圍：true＝只微調偵測頭，false＝微調全網。</summary>
    public bool FineTuneHeadOnly { get; set; }

    /// <summary>套用指定速度／精度預設的建議參數（最大邊長、批次大小等），後續仍可手動調整。</summary>
    public void ApplySpeedPreset(DetectionSpeedPreset preset) =>
        DetectionSpeedPresetHelper.ApplyPreset(this, preset);

    public void Clamp()
    {
        Epochs = Math.Clamp(Epochs, 1, 20000);
        BatchSize = Math.Clamp(BatchSize, 1, 512);
        MaxSide = Math.Clamp(MaxSide, 64, 99999);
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
        if (CustomInputWidth is int cw)
            CustomInputWidth = Math.Clamp(cw, 32, 99999);
        if (CustomInputHeight is int ch)
            CustomInputHeight = Math.Clamp(ch, 32, 99999);
    }
}

/// <summary>檢測推理與後處理參數。改閾值只重算，不重跑 GPU。</summary>
public sealed class DetectionInferConfig
{
    public int BatchSize { get; set; } = 1;
    public Training.InferMode InferMode { get; set; } = Training.InferMode.FastStart;
    public double ConfidenceThreshold { get; set; } = 0.3;
    public double MinObjectSize { get; set; } = 2;
    public int MaxObjects { get; set; } = 100;
    public double NmsIou { get; set; } = 0.5;
    public List<DetectionClassThreshold> ClassThresholds { get; set; } = new();
    public Training.ComputeDeviceMode DeviceMode { get; set; } = Training.ComputeDeviceMode.Auto;
    public int CpuThreads { get; set; }

    public void Clamp()
    {
        BatchSize = Math.Clamp(BatchSize, 1, 512);
        ConfidenceThreshold = Math.Clamp(ConfidenceThreshold, 0, 1);
        MinObjectSize = Math.Max(0, MinObjectSize);
        MaxObjects = Math.Clamp(MaxObjects, 1, 10000);
        NmsIou = Math.Clamp(NmsIou, 0.05, 0.95);
        ClassThresholds ??= new List<DetectionClassThreshold>();
        CpuThreads = CpuThreads <= 0 ? 0 : Math.Clamp(CpuThreads, 1, 256);
        if (InferMode == Training.InferMode.FastStart)
            BatchSize = Math.Max(1, BatchSize);
    }

    public bool UseFp16 => InferMode == Training.InferMode.UltraFast;

    public string InferModeHonestyNote =>
        "未連結 TensorRT。快速啟動＝批次 1／FP32；極速推理（高精度）＝較大批次／FP32；極速推理＝較大批次，且僅 CUDA 才用 FP16。CPU 一律 float32。";
}

/// <summary>原生推理快取（低閾值候選框，供即時重算）。</summary>
public sealed class DetectionPredictionCache
{
    public string Format { get; set; } = "vzdetprd";
    public int FormatVersion { get; set; } = 1;
    public string ImageId { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public double ElapsedMs { get; set; }
    public List<DetectionBox> RawBoxes { get; set; } = new();
}

/// <summary>續訓檢查點中繼資料。</summary>
public sealed class ResumeMetaDocument
{
    public string Format { get; set; } = "vzresume";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public string Module { get; set; } = "";
    public int CompletedEpochs { get; set; }
    public int TargetEpochs { get; set; }
    public int Seed { get; set; }
    public string Device { get; set; } = "";
    public string DeviceMode { get; set; } = "";
    public string Architecture { get; set; } = "";
    /// <summary>P2-6：監督分割使用的骨幹架構（"unet" 或 "repvgg"，舊檢查點預設 "unet"）。</summary>
    public string Backbone { get; set; } = "unet";
    /// <summary>P2-1：檢測訓練使用的速度／精度預設（"fast" / "balanced" / "high_precision"）。</summary>
    public string SpeedPreset { get; set; } = "balanced";
    public string WeightsFile { get; set; } = "";
    public string OptimizerFile { get; set; } = "";
    public string? EmaWeightsFile { get; set; }
    public string? BestWeightsFile { get; set; }
    public int EmaSteps { get; set; }
    public int BestEpoch { get; set; }
    public double? BestValLoss { get; set; }
    public double? BestValDice { get; set; }
    public string? BestWeightSource { get; set; }
    /// <summary>P1-1：訓練使用的損失模式（"focal_dice" 或 "focal_tversky"），續訓時保持一致。</summary>
    public string LossMode { get; set; } = "focal_dice";
    /// <summary>P1-1：Tversky Alpha（誤報權重）。</summary>
    public double TverskyAlpha { get; set; } = 0.3;
    /// <summary>P1-1：Tversky Beta（漏檢權重）。</summary>
    public double TverskyBeta { get; set; } = 0.7;
    /// <summary>P1-1：是否啟用像素級困難樣本挖掘。</summary>
    public bool UsePixelOhem { get; set; }
    /// <summary>P1-1：困難背景保留比例。</summary>
    public double OhemTopKRatio { get; set; } = 0.25;
    /// <summary>訓練使用的類別權重模式。</summary>
    public string ClassWeightMode { get; set; } = "legacy";
    /// <summary>訓練實際使用的每類 loss 權重（含背景）。</summary>
    public List<double> ClassWeights { get; set; } = new();
    public double FocalGamma { get; set; } = 2.0;
    public double DiceMix { get; set; } = 0.5;
    /// <summary>訓練使用的基礎學習率。</summary>
    public double LearningRate { get; set; } = 0.001;
    /// <summary>學習率排程模式（"cosine_annealing" 或 "constant"），續訓時沿用。</summary>
    public string LrScheduleMode { get; set; } = "cosine_annealing";
    /// <summary>餘弦退火暖身輪數。</summary>
    public int WarmupEpochs { get; set; }
    /// <summary>餘弦退火最低學習率比例。</summary>
    public double MinLrRatio { get; set; } = 0.05;
    public List<Training.TrainingCurvePoint> Curves { get; set; } = new();
}

/// <summary>智能標注提案。</summary>
public sealed class DetectionSmartProposal
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public DetectionBox? Box { get; set; }
    public byte[] Mask { get; set; } = [];
    public int Width { get; set; }
    public int Height { get; set; }
}

/// <summary>操作結果。</summary>
public sealed class DetectionOperationResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";

    public static DetectionOperationResult Ok(string message) => new() { Success = true, Message = message };
    public static DetectionOperationResult Fail(string message) => new() { Success = false, Message = message };
}

/// <summary>把分割 LabelClass 對應到檢測類別顯示。</summary>
#if !VZ_SHARED_RUNTIME // 以下只在工作站使用，產線 SDK 不編入
public static class DetectionPaletteConvert
{
    public static LabelPalette ToSegmentationPalette(DetectionPalette palette)
    {
        var dest = new LabelPalette
        {
            DrawingColor = palette.DrawingColor,
            UseDefaultLabel = palette.UseDefaultLabel,
            DefaultLabelId = palette.DefaultLabelId,
            SelectedLabelId = palette.SelectedLabelId
        };
        foreach (var c in palette.Classes)
        {
            dest.Classes.Add(new LabelClass
            {
                Id = c.Id,
                Name = c.Name,
                Color = c.Color,
                Visible = c.Visible
            });
        }

        return dest;
    }
}
#endif
