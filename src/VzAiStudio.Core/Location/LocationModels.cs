namespace VzAiStudio.Core.Location;

/// <summary>定位類別（顏色唯一）。</summary>
public sealed class LocationLabelClass
{
    public byte Id { get; set; }
    public string Name { get; set; } = "";
    public string Color { get; set; } = "#E74C3C";
    public bool Visible { get; set; } = true;
}

/// <summary>定位調色盤。</summary>
public sealed class LocationPalette
{
    public List<LocationLabelClass> Classes { get; set; } = new();
    public string DrawingColor { get; set; } = "#FFFFFF";
    public double StrokeWidth { get; set; } = 2;
    public bool UseDefaultLabel { get; set; } = true;
    public byte DefaultLabelId { get; set; } = 1;
    public byte SelectedLabelId { get; set; } = 1;
    public double PointSize { get; set; } = 8;
}

/// <summary>精確方形關鍵點。</summary>
public sealed class LocationPoint
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public byte ClassId { get; set; } = 1;
    public double X { get; set; }
    public double Y { get; set; }
    public double AngleDeg { get; set; }
    public double Width { get; set; } = 8;
    public double Height { get; set; } = 8;
    public double Score { get; set; } = 1;
    public bool Visible { get; set; } = true;

    public LocationPoint Clone() => (LocationPoint)MemberwiseClone();

    public void ClampTo(int imageWidth, int imageHeight)
    {
        X = Math.Clamp(X, 0, Math.Max(0, imageWidth));
        Y = Math.Clamp(Y, 0, Math.Max(0, imageHeight));
        Width = Math.Max(1, Width);
        Height = Math.Max(1, Height);
    }
}

/// <summary>快速定位產生的旋轉矩形。</summary>
public sealed class LocationRotatedBox
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public byte ClassId { get; set; } = 1;
    public double Cx { get; set; }
    public double Cy { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double AngleDeg { get; set; }
}

/// <summary>節點模板中的一個節點。</summary>
public sealed class NodeTemplateNode
{
    public int NodeIndex { get; set; }
    public byte ClassId { get; set; } = 1;
    public double Cx { get; set; }
    public double Cy { get; set; }
}

/// <summary>節點模板：由關鍵點建立或手動新增。</summary>
public sealed class NodeTemplate
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "節點模板";
    public double AngleDeg { get; set; }
    public List<NodeTemplateNode> Nodes { get; set; } = new();
    public double ScaleMin { get; set; } = 0.8;
    public double ScaleMax { get; set; } = 1.2;
    public double RotateMinDeg { get; set; } = -30;
    public double RotateMaxDeg { get; set; } = 30;
    /// <summary>特徵漏檢個數，最大 3。漏檢少者優先，且不重複匹配。</summary>
    public int MaxMissing { get; set; } = 0;
    public int KeepCount { get; set; } = 1;
    public double MaxDeviation { get; set; } = 8;
}

/// <summary>2D 姿態輸出。</summary>
public sealed class Pose2D
{
    public string TemplateId { get; set; } = "";
    public string TemplateName { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double AngleDeg { get; set; }
    public double Scale { get; set; } = 1;
    public double Error { get; set; }
    public int MatchedNodes { get; set; }
    public int MissingNodes { get; set; }
    public List<int> MatchedPointIndices { get; set; } = new();
}

public sealed class LocationViewRecord
{
    public string ViewId { get; set; } = "full";
    public int Width { get; set; }
    public int Height { get; set; }
    public List<LocationPoint> Points { get; set; } = new();
    public List<LocationRotatedBox> Boxes { get; set; } = new();
    public bool HasIgnore { get; set; }
}

public sealed class LocationImageRecord
{
    public string ImageId { get; set; } = "";
    public LocationImageStatus Status { get; set; }
    public bool HasIgnore { get; set; }
    public Dictionary<string, LocationViewRecord> Views { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class LocationAnnotationDocument
{
    public string Format { get; set; } = "vzloc";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public LocationPalette Palette { get; set; } = new();
    public List<NodeTemplate> NodeTemplates { get; set; } = new();
    public Dictionary<string, LocationImageRecord> Images { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class LocationPointFile
{
    public string ImageId { get; set; } = "";
    public string ViewId { get; set; } = "full";
    public int Width { get; set; }
    public int Height { get; set; }
    public List<LocationPoint> Points { get; set; } = new();
    public List<LocationRotatedBox> Boxes { get; set; } = new();
}

public sealed class LocationTrainConfig
{
    public Training.ChannelMode ChannelMode { get; set; } = Training.ChannelMode.Color;
    public LocationNetworkKind NetworkKind { get; set; } = LocationNetworkKind.Fast;
    public bool PredictAngle { get; set; }
    public bool PredictSize { get; set; }
    public int Epochs { get; set; } = 50;
    public int BatchSize { get; set; } = 4;
    public bool AutoMaxSide { get; set; } = true;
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
        ExtraEpochs = Math.Clamp(ExtraEpochs, 0, 20000);
        CpuThreads = Math.Clamp(CpuThreads, 0, 256);
        PretrainedModelPath = string.IsNullOrWhiteSpace(PretrainedModelPath) ? null : PretrainedModelPath.Trim();
        FineTuneLrScale = Training.PretrainedWeightsLoader.ClampFineTuneLrScale(FineTuneLrScale);
    }
}

public sealed class LocationInferConfig
{
    public int BatchSize { get; set; } = 1;
    public string InferMode { get; set; } = "FastStart";
    public double ConfidenceThreshold { get; set; } = 0.3;
    public double SearchDensity { get; set; } = 1.0;
    public Training.ComputeDeviceMode DeviceMode { get; set; } = Training.ComputeDeviceMode.Auto;
    public int CpuThreads { get; set; }

    public void Clamp()
    {
        BatchSize = Math.Clamp(BatchSize, 1, 512);
        ConfidenceThreshold = Math.Clamp(ConfidenceThreshold, 0, 1);
        SearchDensity = Math.Clamp(SearchDensity, 0.1, 8);
    }
}

public sealed class LocationTrainSample
{
    public string ImageId { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public int Channels { get; set; } = 3;
    public byte[] Image { get; set; } = [];
    public byte[] Ignore { get; set; } = [];
    public List<LocationPoint> Points { get; set; } = new();
}

public sealed class LocationPredictionCache
{
    public string ImageId { get; set; } = "";
    public List<LocationPoint> RawPoints { get; set; } = new();
    public List<Pose2D> Poses { get; set; } = new();
    public double ElapsedMs { get; set; }
}
