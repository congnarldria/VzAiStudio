namespace VzAiStudio.Core.Ocr;

public sealed class OcrLabelClass
{
    public byte Id { get; set; }
    public string Name { get; set; } = "";
    public string Color { get; set; } = "#E74C3C";
    public bool Visible { get; set; } = true;
    public bool Enabled { get; set; } = true;
    public string Character { get; set; } = "";
}

public sealed class OcrPalette
{
    public List<OcrLabelClass> Classes { get; set; } = new();
    public string DrawingColor { get; set; } = "#FFFFFF";
    public double StrokeWidth { get; set; } = 2;
    public bool UseDefaultLabel { get; set; } = true;
    public byte DefaultLabelId { get; set; } = 1;
    public byte SelectedLabelId { get; set; } = 1;
    public double StandardBoxWidth { get; set; } = 16;
    public double StandardBoxHeight { get; set; } = 24;
    public bool EnableUpper { get; set; } = true;
    public bool EnableLower { get; set; } = true;
    public bool EnableDigits { get; set; } = true;
}

public sealed class OcrCharBox
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public byte ClassId { get; set; } = 1;
    public string Text { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double AngleDeg { get; set; }
    public double Score { get; set; } = 1;

    public double CenterX => X + Width * 0.5;
    public double CenterY => Y + Height * 0.5;

    public OcrCharBox Clone() => (OcrCharBox)MemberwiseClone();

    public void ClampTo(int imageWidth, int imageHeight)
    {
        if (Width < 0) { X += Width; Width = -Width; }
        if (Height < 0) { Y += Height; Height = -Height; }
        X = Math.Clamp(X, 0, Math.Max(0, imageWidth));
        Y = Math.Clamp(Y, 0, Math.Max(0, imageHeight));
        Width = Math.Clamp(Width, 1, Math.Max(1, imageWidth - X));
        Height = Math.Clamp(Height, 1, Math.Max(1, imageHeight - Y));
    }
}

public sealed class CharCorrectionRule
{
    public string Kind { get; set; } = "Fixed";
    public string FixedChar { get; set; } = "";
}

public sealed class StringTemplate
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "字串模板";
    public List<CharCorrectionRule> Corrections { get; set; } = new();
    public string FilterRegex { get; set; } = "";
}

public sealed class CharNodeTemplateNode
{
    public int Index { get; set; }
    public string ExpectedChar { get; set; } = "";
    public double Dx { get; set; }
    public double Dy { get; set; }
}

public sealed class CharNodeTemplate
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "字元節點模板";
    public List<CharNodeTemplateNode> Nodes { get; set; } = new();
    public List<CharCorrectionRule> Corrections { get; set; } = new();
    public double MaxDeviation { get; set; } = 12;
}

public sealed class OcrViewRecord
{
    public string ViewId { get; set; } = "full";
    public int Width { get; set; }
    public int Height { get; set; }
    public List<OcrCharBox> Boxes { get; set; } = new();
    public bool HasIgnore { get; set; }
}

public sealed class OcrImageRecord
{
    public string ImageId { get; set; } = "";
    public OcrImageStatus Status { get; set; }
    public bool HasIgnore { get; set; }
    public Dictionary<string, OcrViewRecord> Views { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class OcrAnnotationDocument
{
    public string Format { get; set; } = "vzocr";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public OcrPalette Palette { get; set; } = new();
    public OcrPolarity Polarity { get; set; } = OcrPolarity.None;
    public List<StringTemplate> StringTemplates { get; set; } = new();
    public List<CharNodeTemplate> NodeTemplates { get; set; } = new();
    public Dictionary<string, OcrImageRecord> Images { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class OcrBoxFile
{
    public string ImageId { get; set; } = "";
    public string ViewId { get; set; } = "full";
    public int Width { get; set; }
    public int Height { get; set; }
    public List<OcrCharBox> Boxes { get; set; } = new();
}

public sealed class OcrTrainConfig
{
    public Training.ChannelMode ChannelMode { get; set; } = Training.ChannelMode.Color;
    public OcrPolarity Polarity { get; set; } = OcrPolarity.None;
    public int Epochs { get; set; } = 50;
    public int BatchSize { get; set; } = 4;
    public int MaxSide { get; set; } = 512;
    public Training.TrainMode TrainMode { get; set; } = Training.TrainMode.Regular;
    public int ExtraEpochs { get; set; }
    public int Seed { get; set; }
    public Training.ComputeDeviceMode DeviceMode { get; set; } = Training.ComputeDeviceMode.Auto;
    public int CpuThreads { get; set; }
    public Training.GeometryAugmentConfig Geometry { get; set; } = new();
    public Training.PreprocessAugmentConfig Preprocess { get; set; } = new();
    /// <summary>跨模組預訓練微調權重（.vzmodel 或 .pt）。空白表示從頭訓練。</summary>
    public string? PretrainedModelPath { get; set; }
    /// <summary>微調學習率倍率（僅在指定 PretrainedModelPath 時套用）。</summary>
    public double FineTuneLrScale { get; set; } = Training.PretrainedWeightsLoader.DefaultFineTuneLrScale;

    public void Clamp()
    {
        Epochs = Math.Clamp(Epochs, 1, 20000);
        BatchSize = Math.Clamp(BatchSize, 1, 512);
        MaxSide = Math.Clamp(MaxSide, 64, 30000);
        PretrainedModelPath = string.IsNullOrWhiteSpace(PretrainedModelPath) ? null : PretrainedModelPath.Trim();
        FineTuneLrScale = Training.PretrainedWeightsLoader.ClampFineTuneLrScale(FineTuneLrScale);
    }
}

public sealed class OcrInferConfig
{
    public double ConfidenceThreshold { get; set; } = 0.3;
    public double SearchDensity { get; set; } = 1;
    public OcrPolarity Polarity { get; set; } = OcrPolarity.None;
    public Training.ComputeDeviceMode DeviceMode { get; set; } = Training.ComputeDeviceMode.Auto;
}

public sealed class OcrTrainSample
{
    public string ImageId { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public int Channels { get; set; } = 3;
    public byte[] Image { get; set; } = [];
    public byte[] Ignore { get; set; } = [];
    public List<OcrCharBox> Boxes { get; set; } = new();
}

public sealed class ElOcrDocument
{
    public string Format { get; set; } = "vzelocr";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public OcrPalette Palette { get; set; } = new();
    public OcrPolarity Polarity { get; set; } = OcrPolarity.None;
    public bool RotationAugment { get; set; }
    public double ScoreThreshold { get; set; }
    public double RecommendedThreshold { get; set; }
    public List<StringTemplate> StringTemplates { get; set; } = new();
    public Dictionary<string, OcrImageRecord> Images { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ElOcrPrototype
{
    public byte ClassId { get; set; }
    public string Character { get; set; } = "";
    public float[] Hog { get; set; } = [];
    public float[] Gray { get; set; } = [];
}

public sealed class ElOcrModel
{
    public List<ElOcrPrototype> Prototypes { get; set; } = new();
    public double RecommendedThreshold { get; set; }
    public OcrPolarity Polarity { get; set; }
}
