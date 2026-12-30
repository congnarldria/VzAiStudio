using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.VlmDetection;

/// <summary>VLM 檢測類別。顏色唯一，並保存供雙軌後端共用的文字提示詞。</summary>
public sealed class VlmLabelClass
{
    public byte Id { get; set; }
    public string Name { get; set; } = "";
    public string Color { get; set; } = "#E74C3C";
    public bool Visible { get; set; } = true;
    public bool Enabled { get; set; } = true;
    /// <summary>類別文字提示詞（繁中／英文皆可），供 OpenAI-compatible 端點與本機提示模型共用。</summary>
    public string Prompt { get; set; } = "";
}

/// <summary>VLM 檢測調色盤。</summary>
public sealed class VlmPalette
{
    public List<VlmLabelClass> Classes { get; set; } = new();
    public string DrawingColor { get; set; } = "#FFFFFF";
    public double StrokeWidth { get; set; } = 2;
    public bool UseDefaultLabel { get; set; } = true;
    public byte DefaultLabelId { get; set; } = 1;
    public byte SelectedLabelId { get; set; } = 1;
}

/// <summary>VLM 檢測框。座標為影像像素，左上＋寬高。</summary>
public sealed class VlmBox
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public byte ClassId { get; set; } = 1;
    public string ClassName { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double Score { get; set; } = 1;
    public string Reason { get; set; } = "";
    public bool Visible { get; set; } = true;

    public double CenterX => X + Width * 0.5;
    public double CenterY => Y + Height * 0.5;
    public double Area => Math.Max(0, Width) * Math.Max(0, Height);
    public double LongSide => Math.Max(Width, Height);
    public double ShortSide => Math.Min(Width, Height);
    public double AspectRatio => ShortSide <= 1e-9 ? 0 : LongSide / ShortSide;
    public double Right => X + Width;
    public double Bottom => Y + Height;

    public VlmBox Clone() => (VlmBox)MemberwiseClone();

    public void Normalize()
    {
        if (Width < 0) { X += Width; Width = -Width; }
        if (Height < 0) { Y += Height; Height = -Height; }
    }

    /// <summary>座標夾限在 [0, width]／[0, height]。</summary>
    public void ClampTo(int imageWidth, int imageHeight)
    {
        Normalize();
        double maxW = Math.Max(0, imageWidth);
        double maxH = Math.Max(0, imageHeight);
        X = Math.Clamp(X, 0, maxW);
        Y = Math.Clamp(Y, 0, maxH);
        Width = Math.Clamp(Width, 0, Math.Max(0, maxW - X));
        Height = Math.Clamp(Height, 0, Math.Max(0, maxH - Y));
        if (Width < 1 && maxW > 0) Width = Math.Min(1, maxW - X);
        if (Height < 1 && maxH > 0) Height = Math.Min(1, maxH - Y);
    }

    public DetectionBox ToDetectionBox() => new()
    {
        Id = Id,
        ClassId = ClassId,
        X = X,
        Y = Y,
        Width = Width,
        Height = Height,
        Score = Score,
        Visible = Visible
    };

    public static VlmBox FromDetectionBox(DetectionBox box, string className = "") => new()
    {
        Id = box.Id,
        ClassId = box.ClassId,
        ClassName = className,
        X = box.X,
        Y = box.Y,
        Width = box.Width,
        Height = box.Height,
        Score = box.Score,
        Visible = box.Visible
    };
}

public sealed class VlmViewRecord
{
    public string ViewId { get; set; } = "full";
    public int Width { get; set; }
    public int Height { get; set; }
    public List<VlmBox> Boxes { get; set; } = new();
    public bool HasIgnore { get; set; }
}

public sealed class VlmImageRecord
{
    public string ImageId { get; set; } = "";
    public VlmImageStatus Status { get; set; } = VlmImageStatus.Unlabeled;
    public bool HasIgnore { get; set; }
    public Dictionary<string, VlmViewRecord> Views { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>VLM 標注文件（palette.vzvlm.json）。</summary>
public sealed class VlmAnnotationDocument
{
    public string Format { get; set; } = "vzvlm";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public VlmPalette Palette { get; set; } = new();
    public Dictionary<string, VlmImageRecord> Images { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class VlmBoxFile
{
    public string Format { get; set; } = "vzvlmbox";
    public int FormatVersion { get; set; } = 1;
    public string ImageId { get; set; } = "";
    public string ViewId { get; set; } = "full";
    public int Width { get; set; }
    public int Height { get; set; }
    public List<VlmBox> Boxes { get; set; } = new();
}

public enum VlmImageStatus { Unlabeled = 0, Ok = 1, Ng = 2 }

/// <summary>VLM 標注工具。</summary>
public enum VlmTool
{
    FreeBox = 0,
    IgnoreBrush = 1,
    Select = 2,
    Pan = 3
}

public enum VlmBackendKind
{
    /// <summary>外部／本機 OpenAI-compatible VLM 端點。</summary>
    OpenAiCompatible = 0,
    /// <summary>本機輕量視覺提示微調模型（LibTorch，非大型 Qwen/VLM 權重）。</summary>
    LocalLibTorchAdapter = 1
}

public enum VlmAdapterArchitecture { Simple = 0, Complex = 1 }

/// <summary>每類別獨立過濾參數。</summary>
public sealed class VlmClassFilter
{
    public byte ClassId { get; set; }
    public double ScoreThreshold { get; set; } = 0.3;
}

/// <summary>推理與過濾參數。改過濾只重算，不重跑 GPU 或 VLM API。</summary>
public sealed class VlmInferConfig
{
    public VlmBackendKind Backend { get; set; } = VlmBackendKind.OpenAiCompatible;
    public int InferSize { get; set; } = 512;
    public ComputeDeviceMode DeviceMode { get; set; } = ComputeDeviceMode.Auto;
    public int CpuThreads { get; set; }
    public double NmsIou { get; set; } = 0.5;
    public double MinArea { get; set; }
    public double MaxArea { get; set; } = 1e12;
    public double MinAspectRatio { get; set; }
    public double MaxAspectRatio { get; set; } = 100;
    public int TopN { get; set; } = 100;
    public double EvalIouThreshold { get; set; } = 0.5;
    public List<VlmClassFilter> ClassFilters { get; set; } = new();

    public void Clamp()
    {
        InferSize = InferSize switch
        {
            <= 192 => 128,
            <= 384 => 256,
            <= 640 => 512,
            <= 896 => 768,
            _ => 1024
        };
        if (Backend == VlmBackendKind.LocalLibTorchAdapter)
            InferSize = Math.Clamp(InferSize, 128, 1024);
        else
            InferSize = Math.Clamp(InferSize, 256, 1024);
        NmsIou = Math.Clamp(NmsIou, 0.05, 0.95);
        MinArea = Math.Max(0, MinArea);
        MaxArea = Math.Max(MinArea, MaxArea);
        MinAspectRatio = Math.Max(0, MinAspectRatio);
        MaxAspectRatio = Math.Max(MinAspectRatio <= 0 ? 1 : MinAspectRatio, MaxAspectRatio);
        TopN = Math.Clamp(TopN, 1, 10000);
        EvalIouThreshold = Math.Clamp(EvalIouThreshold, 0.05, 0.95);
        ClassFilters ??= [];
        CpuThreads = CpuThreads <= 0 ? 0 : Math.Clamp(CpuThreads, 1, 256);
    }
}

public sealed class VlmTrainConfig
{
    public VlmAdapterArchitecture Architecture { get; set; } = VlmAdapterArchitecture.Simple;
    public int Epochs { get; set; } = 8;
    public int BatchSize { get; set; } = 2;
    public int InferSize { get; set; } = 256;
    public TrainMode TrainMode { get; set; } = TrainMode.Regular;
    public int ExtraEpochs { get; set; }
    public ComputeDeviceMode DeviceMode { get; set; } = ComputeDeviceMode.Auto;
    public int CpuThreads { get; set; }
    public int Seed { get; set; }
    public string InheritWeightsPath { get; set; } = "";

    public void Clamp()
    {
        Epochs = Math.Clamp(Epochs, 1, 20000);
        BatchSize = Math.Clamp(BatchSize, 1, 512);
        InferSize = Math.Clamp(InferSize, 128, 1024);
        ExtraEpochs = Math.Clamp(ExtraEpochs, 0, 20000);
        CpuThreads = CpuThreads <= 0 ? 0 : Math.Clamp(CpuThreads, 1, 256);
        InheritWeightsPath ??= "";
    }
}

/// <summary>推理快取（低分候選框）。改過濾只重算此快取。</summary>
public sealed class VlmPredictionCache
{
    public string Format { get; set; } = "vzvlmprd";
    public int FormatVersion { get; set; } = 1;
    public string ImageId { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public double ElapsedMs { get; set; }
    public string Backend { get; set; } = "";
    public string Honesty { get; set; } = "";
    public string? Error { get; set; }
    public List<VlmBox> RawBoxes { get; set; } = new();
}

/// <summary>本機／自訂 OpenAI-compatible VLM 端點設定。金鑰不進版控、不明文硬編碼。</summary>
/// <summary>VLM 回傳邊界框的座標系統。</summary>
public enum VlmCoordinateMode
{
    /// <summary>依模型名稱自動判定（Qwen3-VL／Qwen3.5／Gemini 使用 0～1000 相對座標，Qwen2.5-VL 使用絕對像素）。</summary>
    Auto = 0,
    /// <summary>強制使用絕對像素座標。</summary>
    AbsolutePixels = 1,
    /// <summary>強制使用 0～1000 相對座標。</summary>
    Relative1000 = 2
}

public sealed class VlmEndpointSettings
{
    public string BaseUrl { get; set; } = "";
    public string ModelName { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 60;
    public string ApiKeyEnvironmentVariable { get; set; } = "VZ_VLM_API_KEY";

    /// <summary>邊界框座標模式：預設 Auto，自動相容 Qwen3-VL（0～1000）與 Qwen2.5-VL（絕對像素）。</summary>
    public VlmCoordinateMode CoordinateMode { get; set; } = VlmCoordinateMode.Auto;

    /// <summary>呼叫 Qwen3-VL／Qwen3.5 等支援推理模式的模型時，自動送出 think: false 關閉慢速思考。</summary>
    public bool DisableThinking { get; set; } = true;
}

public sealed class VlmInferResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public string Honesty { get; set; } = "";
    public double ElapsedMs { get; set; }
    public List<VlmBox> Boxes { get; set; } = new();
}

public sealed class VlmTrainSample
{
    public string ImageId { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public int Channels { get; set; } = 3;
    public byte[] Image { get; set; } = [];
    public byte[] Ignore { get; set; } = [];
    public List<VlmBox> Boxes { get; set; } = new();
}
