using VzAiStudio.Core.Format;

namespace VzAiStudio.Core.Tooling;

/// <summary>影像座標點。</summary>
public readonly record struct VisionPoint(double X, double Y);

/// <summary>物理座標點（毫米）。</summary>
public readonly record struct WorldPoint(double X, double Y);

/// <summary>像素點與物理點對應。</summary>
public sealed class CalibrationCorrespondence
{
    public double PixelX { get; set; }
    public double PixelY { get; set; }
    public double WorldX { get; set; }
    public double WorldY { get; set; }
}

/// <summary>軸對齊矩形 ROI。</summary>
public sealed class VisionRect
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }

    public bool Contains(double x, double y) =>
        x >= X && y >= Y && x < X + Width && y < Y + Height;

    public VisionRect Clone() => new() { X = X, Y = Y, Width = Width, Height = Height };
}

/// <summary>傳統視覺輸出的單一區域。下游視圖轉換器與綜合判定共用此結構。</summary>
public sealed class VisionRegion
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ClassName { get; set; } = "區域";
    public string SourceNodeId { get; set; } = "";
    public List<VisionPoint> Contour { get; set; } = new();
    public double Area { get; set; }
    public double Perimeter { get; set; }
    public double CentroidX { get; set; }
    public double CentroidY { get; set; }
    public double MinX { get; set; }
    public double MinY { get; set; }
    public double MaxX { get; set; }
    public double MaxY { get; set; }
    public double LongSide { get; set; }
    public double ShortSide { get; set; }
    public double AngleDeg { get; set; }
    public double Roundness { get; set; }
    public double FillRatio { get; set; }
    public double MeanGray { get; set; }
    public double MinGray { get; set; }
    public double MaxGray { get; set; }
    public double Score { get; set; } = 1;

    public double Width => Math.Max(0, MaxX - MinX + 1);
    public double Height => Math.Max(0, MaxY - MinY + 1);

    public VisionRegion Clone() => new()
    {
        Id = Id,
        ClassName = ClassName,
        SourceNodeId = SourceNodeId,
        Contour = Contour.ToList(),
        Area = Area,
        Perimeter = Perimeter,
        CentroidX = CentroidX,
        CentroidY = CentroidY,
        MinX = MinX,
        MinY = MinY,
        MaxX = MaxX,
        MaxY = MaxY,
        LongSide = LongSide,
        ShortSide = ShortSide,
        AngleDeg = AngleDeg,
        Roundness = Roundness,
        FillRatio = FillRatio,
        MeanGray = MeanGray,
        MinGray = MinGray,
        MaxGray = MaxGray,
        Score = Score
    };
}

/// <summary>數值區間篩選。未啟用時略過。</summary>
public sealed class VisionNumericRange
{
    public bool Enabled { get; set; }
    public double Min { get; set; }
    public double Max { get; set; } = double.MaxValue;

    public bool Accept(double value) => !Enabled || (value >= Min && value <= Max);

    public VisionNumericRange Clone() => new() { Enabled = Enabled, Min = Min, Max = Max };
}

public enum RegionBooleanOp
{
    Union,
    Intersection,
    Difference,
    Xor
}

public enum PreprocessStepKind
{
    Grayscale,
    Invert,
    Brightness,
    Illumination,
    ContrastLinear,
    ContrastStretch,
    GaussianBlur,
    MedianBlur,
    Sharpen,
    Denoise,
    ThresholdManual,
    ThresholdOtsu
}

public enum BlobThresholdMode
{
    Manual,
    Range,
    Otsu,
    DarkTarget,
    BrightTarget
}

public enum MorphOp
{
    Erode,
    Dilate,
    Open,
    Close
}

public enum ConnectivityKind
{
    Four = 4,
    Eight = 8
}

public enum EdgePolarity
{
    DarkToLight,
    LightToDark,
    Both
}

public enum MeasurementKind
{
    FindLine,
    FindCircle,
    Caliper,
    Convexity
}

/// <summary>預處理步驟鏈中的單一步驟。</summary>
public sealed class PreprocessStep
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public PreprocessStepKind Kind { get; set; } = PreprocessStepKind.Grayscale;
    public bool Enabled { get; set; } = true;
    public double Param1 { get; set; }
    public double Param2 { get; set; }
    public int KernelSize { get; set; } = 3;

    public PreprocessStep Clone() => new()
    {
        Id = Id,
        Kind = Kind,
        Enabled = Enabled,
        Param1 = Param1,
        Param2 = Param2,
        KernelSize = KernelSize
    };

    public static string DisplayName(PreprocessStepKind kind) => kind switch
    {
        PreprocessStepKind.Grayscale => "灰階轉換",
        PreprocessStepKind.Invert => "反相",
        PreprocessStepKind.Brightness => "亮度",
        PreprocessStepKind.Illumination => "光照補償",
        PreprocessStepKind.ContrastLinear => "線性對比",
        PreprocessStepKind.ContrastStretch => "直方圖拉伸",
        PreprocessStepKind.GaussianBlur => "高斯平滑",
        PreprocessStepKind.MedianBlur => "中值濾波",
        PreprocessStepKind.Sharpen => "銳化（Unsharp Mask）",
        PreprocessStepKind.Denoise => "雜訊抑制",
        PreprocessStepKind.ThresholdManual => "手動二值化",
        PreprocessStepKind.ThresholdOtsu => "Otsu 自動二值化",
        _ => kind.ToString()
    };
}

/// <summary>斑點形態學步驟。</summary>
public sealed class MorphStep
{
    public MorphOp Op { get; set; } = MorphOp.Open;
    public int KernelSize { get; set; } = 3;
    public int Iterations { get; set; } = 1;
    public bool Enabled { get; set; } = true;
}

/// <summary>斑點特徵篩選。</summary>
public sealed class BlobFeatureFilter
{
    public VisionNumericRange Area { get; set; } = new();
    public VisionNumericRange LongSide { get; set; } = new();
    public VisionNumericRange ShortSide { get; set; } = new();
    public VisionNumericRange Roundness { get; set; } = new();
    public VisionNumericRange FillRatio { get; set; } = new();
    public VisionNumericRange MeanGray { get; set; } = new();
    public VisionNumericRange Angle { get; set; } = new();
}

/// <summary>單一測量項。每項可有自己的遮罩與公差。</summary>
public sealed class MeasurementItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "測量1";
    public MeasurementKind Kind { get; set; } = MeasurementKind.FindLine;
    public bool Enabled { get; set; } = true;
    public VisionRect Roi { get; set; } = new() { X = 8, Y = 8, Width = 48, Height = 48 };
    public List<VisionPoint> MaskPolygon { get; set; } = new();
    public EdgePolarity Polarity { get; set; } = EdgePolarity.Both;
    public double EdgeThreshold { get; set; } = 18;
    public int ScanCount { get; set; } = 24;
    public double ToleranceMin { get; set; }
    public double ToleranceMax { get; set; } = 1_000_000;
    public int BinaryThreshold { get; set; } = 128;
}

/// <summary>單一測量項結果。</summary>
public sealed class MeasurementItemResult
{
    public string ItemId { get; set; } = "";
    public string Name { get; set; } = "";
    public MeasurementKind Kind { get; set; }
    public bool Success { get; set; }
    public bool WithinTolerance { get; set; }
    public double Value { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double X2 { get; set; }
    public double Y2 { get; set; }
    public double Radius { get; set; }
    public double AngleDeg { get; set; }
    public double FitError { get; set; }
    public string Message { get; set; } = "";
}

/// <summary>讀碼單筆結果。</summary>
public sealed class BarcodeHit
{
    public string Text { get; set; } = "";
    public string Format { get; set; } = "";
    public List<VisionPoint> Points { get; set; } = new();
    public double AngleDeg { get; set; }
    public double ElapsedMs { get; set; }
}

/// <summary>相機標定結果。Homography 以列優先 9 元素保存。</summary>
public sealed class CameraCalibrationResult
{
    public double[] Homography { get; set; } = [1, 0, 0, 0, 1, 0, 0, 0, 1];
    public double[] InverseHomography { get; set; } = [1, 0, 0, 0, 1, 0, 0, 0, 1];
    public double K1 { get; set; }
    public double K2 { get; set; }
    public double P1 { get; set; }
    public double P2 { get; set; }
    public double ScaleMmPerPx { get; set; } = 1;
    public double ReprojectionErrorPx { get; set; }
    public int ImageWidth { get; set; }
    public int ImageHeight { get; set; }
    public List<CalibrationCorrespondence> Correspondences { get; set; } = new();
    public string Message { get; set; } = "";
}

/// <summary>C/C++ 原生插件狀態。本階段只記錄規格與路徑，不自動載入未驗證 DLL。</summary>
public sealed class NativePluginStatus
{
    public string Path { get; set; } = "";
    public bool FileExists { get; set; }
    public bool AutoLoaded { get; set; }
    public string ExpectedAbi { get; set; } = VisionToolDocument.NativePluginAbiSpec;
    public string Message { get; set; } = "";
}

/// <summary>單一影像上的工具執行結果。</summary>
public sealed class VisionToolImageResult
{
    public string ImageId { get; set; } = "";
    public string NodeId { get; set; } = "";
    public string TypeId { get; set; } = "";
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public double ElapsedMs { get; set; }
    public List<VisionRegion> Regions { get; set; } = new();
    public List<MeasurementItemResult> Measurements { get; set; } = new();
    public List<BarcodeHit> Barcodes { get; set; } = new();
    public string Judgment { get; set; } = "";
    public string JudgmentDetail { get; set; } = "";
    public CameraCalibrationResult? Calibration { get; set; }
    public int OutputWidth { get; set; }
    public int OutputHeight { get; set; }
    public string? CacheRelativePath { get; set; }
    public double RegionCount { get; set; }
    public double TotalArea { get; set; }
}

/// <summary>多圖批次統計。</summary>
public sealed class VisionToolBatchResult
{
    public List<VisionToolImageResult> Images { get; set; } = new();
    public double TotalElapsedMs { get; set; }
    public int RegionCount { get; set; }
    public double TotalArea { get; set; }
    public string Message { get; set; } = "";
}

/// <summary>
/// 第 12 階段七個傳統視覺工具的共用設定檔。依 TypeId 使用對應欄位。
/// </summary>
public sealed class VisionToolDocument
{
    public const string NativePluginAbiSpec =
        "extern \"C\" int vz_custom_region_get_api_version(void); /* 預期回傳 1 */\n" +
        "extern \"C\" int vz_custom_region_train(const unsigned char* rgb, int width, int height, int channels, const char* configJson, char* errorMessage, int errorCapacity);\n" +
        "extern \"C\" int vz_custom_region_infer(const unsigned char* rgb, int width, int height, int channels, const char* viewJson, char* resultJson, int resultCapacity, char* errorMessage, int errorCapacity);";

    public string Format { get; set; } = StudioFormat.VisionToolFormatId;
    public int FormatVersion { get; set; } = StudioFormat.CurrentFormatVersion;
    public string NodeId { get; set; } = "";
    public string TypeId { get; set; } = "";

    public RegionBooleanOp BooleanOp { get; set; } = RegionBooleanOp.Union;
    public List<string> SourceNodeIds { get; set; } = new();
    public List<VisionRegion> ManualRegions { get; set; } = new();
    public string FilterClassName { get; set; } = "";
    public VisionNumericRange FilterArea { get; set; } = new();
    public VisionNumericRange FilterLongSide { get; set; } = new();
    public VisionNumericRange FilterShortSide { get; set; } = new();
    public VisionNumericRange FilterRoundness { get; set; } = new();
    public VisionNumericRange FilterMinX { get; set; } = new();
    public VisionNumericRange FilterMinY { get; set; } = new();
    public VisionNumericRange FilterMaxX { get; set; } = new();
    public VisionNumericRange FilterMaxY { get; set; } = new();

    public List<PreprocessStep> PreprocessSteps { get; set; } = CreateDefaultPreprocessSteps();

    public BlobThresholdMode BlobThresholdMode { get; set; } = BlobThresholdMode.Otsu;
    public int BlobThreshold { get; set; } = 128;
    public int BlobThresholdLow { get; set; } = 80;
    public int BlobThresholdHigh { get; set; } = 200;
    public ConnectivityKind BlobConnectivity { get; set; } = ConnectivityKind.Eight;
    public List<MorphStep> MorphSteps { get; set; } = new();
    public BlobFeatureFilter BlobFilter { get; set; } = new();
    public bool BlobUseScript { get; set; }
    public string BlobScriptSource { get; set; } = DefaultBlobScript;

    public List<MeasurementItem> MeasurementItems { get; set; } = new();
    public bool SuppressMeasurementFailures { get; set; }
    public string MeasurementScriptSource { get; set; } = DefaultMeasurementScript;

    public bool EnableCode128 { get; set; } = true;
    public bool EnableCode39 { get; set; } = true;
    public bool EnableEan13 { get; set; } = true;
    public bool EnableQr { get; set; } = true;
    public bool EnableDataMatrix { get; set; } = true;
    public bool BarcodeDetectMultiple { get; set; } = true;
    public bool BarcodeUseRoi { get; set; }
    public VisionRect BarcodeRoi { get; set; } = new();
    public bool BarcodeRetryPreprocess { get; set; } = true;
    public bool BarcodeDeduplicate { get; set; } = true;

    public int ChessboardInnerCols { get; set; } = 7;
    public int ChessboardInnerRows { get; set; } = 5;
    public double ChessboardSquareMm { get; set; } = 10;
    public bool UseManualCorrespondences { get; set; }
    public List<CalibrationCorrespondence> ManualCorrespondences { get; set; } = new();
    public CameraCalibrationResult? Calibration { get; set; }

    public string CustomTrainScript { get; set; } = DefaultCustomTrainScript;
    public string CustomInferScript { get; set; } = DefaultCustomInferScript;
    public string NativePluginPath { get; set; } = "";
    public Dictionary<string, string> CustomTrainState { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, VisionToolImageResult> LastResults { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public const string DefaultBlobScript =
        """
        // 輸入影像與視圖，輸出區域清單。可完全取代內建二值化／形態學／連通步驟。
        public static List<VisionRegion> Infer(VisionScriptImage image, VisionScriptView view)
        {
            var regions = new List<VisionRegion>();
            return regions;
        }
        """;

    public const string DefaultMeasurementScript =
        """
        // 讀取所有測量項結果，回傳 OK / NG 或自訂判定字串。
        public static string Judge(MeasurementScriptContext context)
        {
            foreach (var item in context.Items)
            {
                if (!item.Success || !item.WithinTolerance)
                    return "NG";
            }
            return "OK";
        }
        """;

    public const string DefaultCustomTrainScript =
        """
        // 以目前影像做自訂建模。可把統計寫入 context.State。
        public static void Train(CustomRegionTrainContext context)
        {
            context.State["trained"] = "1";
            context.State["meanGray"] = context.Image.MeanGray().ToString("0.###");
        }
        """;

    public const string DefaultCustomInferScript =
        """
        // 依訓練狀態輸出區域清單。
        public static List<VisionRegion> Infer(CustomRegionInferContext context)
        {
            var regions = new List<VisionRegion>();
            return regions;
        }
        """;

    public static List<PreprocessStep> CreateDefaultPreprocessSteps() =>
    [
        new() { Kind = PreprocessStepKind.Grayscale, Enabled = true },
        new() { Kind = PreprocessStepKind.Brightness, Enabled = false, Param1 = 0 },
        new() { Kind = PreprocessStepKind.ContrastLinear, Enabled = false, Param1 = 1 },
        new() { Kind = PreprocessStepKind.GaussianBlur, Enabled = false, KernelSize = 3 },
        new() { Kind = PreprocessStepKind.ThresholdOtsu, Enabled = false }
    ];

    public static VisionToolDocument CreateDefault(string nodeId, string typeId)
    {
        var doc = new VisionToolDocument
        {
            NodeId = nodeId,
            TypeId = typeId
        };
        if (string.Equals(typeId, "measurement", StringComparison.OrdinalIgnoreCase) && doc.MeasurementItems.Count == 0)
        {
            doc.MeasurementItems.Add(new MeasurementItem { Name = "找線1", Kind = MeasurementKind.FindLine });
        }

        return doc;
    }
}

/// <summary>腳本可讀的影像。</summary>
public sealed class VisionScriptImage
{
    public int Width { get; init; }
    public int Height { get; init; }
    public byte[] Gray { get; init; } = [];
    public byte[] Rgb { get; init; } = [];

    public byte GetGray(int x, int y)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height)
            return 0;
        return Gray[y * Width + x];
    }

    public double MeanGray()
    {
        if (Gray.Length == 0)
            return 0;
        double sum = 0;
        foreach (var g in Gray)
            sum += g;
        return sum / Gray.Length;
    }
}

/// <summary>腳本可讀的視圖資訊。</summary>
public sealed class VisionScriptView
{
    public string ViewId { get; set; } = "full";
    public double Cx { get; set; }
    public double Cy { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double AngleDeg { get; set; }
}

/// <summary>測量條件腳本上下文。</summary>
public sealed class MeasurementScriptContext
{
    public List<MeasurementItemResult> Items { get; set; } = new();
}

/// <summary>自訂區域訓練上下文。</summary>
public sealed class CustomRegionTrainContext
{
    public VisionScriptImage Image { get; set; } = new();
    public Dictionary<string, string> State { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>自訂區域推理上下文。</summary>
public sealed class CustomRegionInferContext
{
    public VisionScriptImage Image { get; set; } = new();
    public VisionScriptView View { get; set; } = new();
    public Dictionary<string, string> State { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>腳本編譯／執行結果。</summary>
public sealed class VisionScriptResult
{
    public bool Success { get; set; }
    public bool SandboxBlocked { get; set; }
    public bool TimedOut { get; set; }
    public int ErrorLine { get; set; }
    public string Message { get; set; } = "";
    public string Text { get; set; } = "";
    public List<VisionRegion> Regions { get; set; } = new();
    public Dictionary<string, string> State { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
