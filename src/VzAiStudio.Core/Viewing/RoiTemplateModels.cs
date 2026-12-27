using VzAiStudio.Core.Viewing;

namespace VzAiStudio.Core.Viewing;

/// <summary>P2-4：ROI 模板中單一區域的來源種類。</summary>
public enum RoiTemplateRegionKind
{
    /// <summary>視圖（可旋轉矩形，對應 ViewItem）。</summary>
    View = 0,

    /// <summary>遮罩區域（矩形或多邊形，對應 ViewMaskRegion）。</summary>
    Mask = 1
}

/// <summary>P2-4：ROI 模板套用模式。</summary>
public enum RoiTemplateApplyMode
{
    /// <summary>依目標影像寬高比例縮放：適用不同解析度或等比縮放型號。</summary>
    ProportionalScale = 0,

    /// <summary>維持原像素尺寸並依相對中心（或對齊偏移）套用：適用固定實體視野、只換工件位置。</summary>
    PixelPreserve = 1,

    /// <summary>搭配定位對齊結果，將模板 ROI 隨目標工件的平移／旋轉／縮放自動貼合到新影像座標系。</summary>
    LocationAligned = 2
}

/// <summary>P2-4：以 X、Y 表示的二維點（可序列化）。</summary>
public sealed class RoiTemplatePoint
{
    public double X { get; set; }
    public double Y { get; set; }

    public RoiTemplatePoint()
    {
    }

    public RoiTemplatePoint(double x, double y)
    {
        X = x;
        Y = y;
    }

    public RoiTemplatePoint Clone() => new(X, Y);
}

/// <summary>
/// P2-4：工件姿態（中心、旋轉角、縮放）。來源姿態保存於模板，目標姿態由既有
/// LocationAlignmentEngine 解析出的 AlignedTargetPose 提供。
/// </summary>
public sealed class RoiTemplatePose
{
    public double Cx { get; set; }
    public double Cy { get; set; }

    /// <summary>旋轉角（度），定義與 GeometricMatchEngine／ViewGeometry 一致。</summary>
    public double AngleDeg { get; set; }

    public double Scale { get; set; } = 1.0;

    public string Label { get; set; } = "";

    public RoiTemplatePose Clone() => new()
    {
        Cx = Cx,
        Cy = Cy,
        AngleDeg = AngleDeg,
        Scale = Scale,
        Label = Label
    };

    public static RoiTemplatePose FromAlignedTarget(AlignedTargetPose pose)
    {
        ArgumentNullException.ThrowIfNull(pose);
        return new RoiTemplatePose
        {
            Cx = pose.Cx,
            Cy = pose.Cy,
            AngleDeg = pose.AngleDeg,
            Scale = pose.Scale > 1e-6 ? pose.Scale : 1.0,
            Label = pose.Label ?? ""
        };
    }
}

/// <summary>
/// P2-4：模板內單一具語義標籤的區域。位置與尺寸以「歸一化相對座標」（相對於來源影像寬高，0～1）保存，
/// 同時保留來源影像上的原始參考像素，供比對與定位對齊使用。
/// </summary>
public sealed class RoiTemplateRegion
{
    public string RegionId { get; set; } = "";

    /// <summary>語義標籤，例如「螺牙區」「螺頭端面」「外徑防鏽區」。</summary>
    public string Label { get; set; } = "";

    public RoiTemplateRegionKind Kind { get; set; } = RoiTemplateRegionKind.View;

    /// <summary>旋轉矩形（視圖）的歸一化中心 X（相對來源寬）。</summary>
    public double RelCx { get; set; }
    public double RelCy { get; set; }
    public double RelWidth { get; set; }
    public double RelHeight { get; set; }

    /// <summary>旋轉角（度）。</summary>
    public double AngleDeg { get; set; }

    public double ErodeDilate { get; set; }

    /// <summary>遮罩的歸一化頂點（相對座標）。</summary>
    public List<RoiTemplatePoint> RelPoints { get; set; } = new();

    /// <summary>原始參考像素：中心與寬高。</summary>
    public double RefCx { get; set; }
    public double RefCy { get; set; }
    public double RefWidth { get; set; }
    public double RefHeight { get; set; }

    /// <summary>遮罩的原始參考像素頂點。</summary>
    public List<RoiTemplatePoint> RefPoints { get; set; } = new();

    public List<string> ViewTagIds { get; set; } = new();
    public ViewSourceKind ViewSource { get; set; } = ViewSourceKind.Manual;
    public ViewMaskShape MaskShape { get; set; } = ViewMaskShape.Rectangle;
    public ViewMaskMode MaskMode { get; set; } = ViewMaskMode.Exclude;
    public ViewMaskSource MaskSource { get; set; } = ViewMaskSource.Manual;

    public RoiTemplateRegion Clone() => new()
    {
        RegionId = RegionId,
        Label = Label,
        Kind = Kind,
        RelCx = RelCx,
        RelCy = RelCy,
        RelWidth = RelWidth,
        RelHeight = RelHeight,
        AngleDeg = AngleDeg,
        ErodeDilate = ErodeDilate,
        RelPoints = RelPoints?.Select(p => p.Clone()).ToList() ?? [],
        RefCx = RefCx,
        RefCy = RefCy,
        RefWidth = RefWidth,
        RefHeight = RefHeight,
        RefPoints = RefPoints?.Select(p => p.Clone()).ToList() ?? [],
        ViewTagIds = ViewTagIds?.ToList() ?? [],
        ViewSource = ViewSource,
        MaskShape = MaskShape,
        MaskMode = MaskMode,
        MaskSource = MaskSource
    };
}

/// <summary>P2-4：多型號可複用的 ROI 模板（區域建模）。</summary>
public sealed class RoiTemplate
{
    public const string FileFormat = "vzroi";
    public const int CurrentSchemaVersion = 1;

    public string Format { get; set; } = FileFormat;
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string TemplateId { get; set; } = "";

    /// <summary>模板名稱（必填）。</summary>
    public string Name { get; set; } = "";

    /// <summary>適用型號／系列，例如「M5x14 螺絲」「防鏽墊片」。</summary>
    public string ModelSeries { get; set; } = "";

    /// <summary>區域建模說明。</summary>
    public string Description { get; set; } = "";

    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }

    public int SourceImageWidth { get; set; }
    public int SourceImageHeight { get; set; }

    /// <summary>來源影像識別碼（僅供追溯）。</summary>
    public string SourceImageId { get; set; } = "";

    public List<RoiTemplateRegion> Regions { get; set; } = new();

    /// <summary>來源視圖轉換器的定位對齊規則（若來源有設定）。</summary>
    public ViewLocationAlignSettings? AlignmentConfig { get; set; }

    /// <summary>來源工件姿態（建立模板時若已知上游定位／幾何匹配結果則保存）。</summary>
    public RoiTemplatePose? SourcePose { get; set; }

    public RoiTemplate Clone() => new()
    {
        Format = Format,
        SchemaVersion = SchemaVersion,
        TemplateId = TemplateId,
        Name = Name,
        ModelSeries = ModelSeries,
        Description = Description,
        CreatedAtUtc = CreatedAtUtc,
        UpdatedAtUtc = UpdatedAtUtc,
        SourceImageWidth = SourceImageWidth,
        SourceImageHeight = SourceImageHeight,
        SourceImageId = SourceImageId,
        Regions = Regions?.Select(r => r.Clone()).ToList() ?? [],
        AlignmentConfig = AlignmentConfig?.Clone(),
        SourcePose = SourcePose?.Clone()
    };
}

/// <summary>P2-4：模板庫清單項目。</summary>
public sealed class RoiTemplateSummary
{
    public string TemplateId { get; init; } = "";
    public string Name { get; init; } = "";
    public string ModelSeries { get; init; } = "";
    public int RegionCount { get; init; }
    public int SourceImageWidth { get; init; }
    public int SourceImageHeight { get; init; }
    public DateTime UpdatedAtUtc { get; init; }
    public string FilePath { get; init; } = "";

    public string DisplayText =>
        $"{Name}｜型號：{(string.IsNullOrWhiteSpace(ModelSeries) ? "未指定" : ModelSeries)}｜區域 {RegionCount}｜來源 {SourceImageWidth}×{SourceImageHeight}｜更新 {UpdatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
}

/// <summary>P2-4：套用後的單一實際像素區域。</summary>
public sealed class RoiTemplateAppliedRegion
{
    public string RegionId { get; init; } = "";
    public string Label { get; init; } = "";
    public RoiTemplateRegionKind Kind { get; init; }

    /// <summary>第幾個目標工件（定位對齊多目標時使用，從 1 起算）。</summary>
    public int TargetIndex { get; init; } = 1;

    public double Cx { get; init; }
    public double Cy { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }
    public double AngleDeg { get; init; }

    /// <summary>旋轉矩形四角（或遮罩頂點）的實際像素座標。</summary>
    public List<ViewPoint> Points { get; init; } = new();

    public bool WasClamped { get; init; }

    public string Describe()
    {
        string kindText = Kind == RoiTemplateRegionKind.View ? "視圖" : "遮罩";
        string label = string.IsNullOrWhiteSpace(Label) ? "未命名區域" : Label;
        string clamp = WasClamped ? "｜已夾限" : "";
        if (Kind == RoiTemplateRegionKind.View)
        {
            return string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"[{kindText}] {label}：中心 ({Cx:0.##}, {Cy:0.##})，寬 {Width:0.##} × 高 {Height:0.##}，角度 {AngleDeg:0.##}°{clamp}");
        }

        double minX = Points.Count > 0 ? Points.Min(p => p.X) : 0;
        double minY = Points.Count > 0 ? Points.Min(p => p.Y) : 0;
        double maxX = Points.Count > 0 ? Points.Max(p => p.X) : 0;
        double maxY = Points.Count > 0 ? Points.Max(p => p.Y) : 0;
        return string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"[{kindText}] {label}：{Points.Count} 點，外接範圍 ({minX:0.##}, {minY:0.##})～({maxX:0.##}, {maxY:0.##}){clamp}");
    }
}

/// <summary>P2-4：套用選項。</summary>
public sealed class RoiTemplateApplyOptions
{
    /// <summary>定位對齊模式下，來源工件姿態（未指定時使用模板保存的 SourcePose）。</summary>
    public RoiTemplatePose? SourcePose { get; set; }

    /// <summary>定位對齊模式下，目標影像上的工件姿態清單（來自 LocationAlignmentEngine）。</summary>
    public IReadOnlyList<AlignedTargetPose>? TargetPoses { get; set; }

    /// <summary>維持原像素尺寸模式下，可選的對齊偏移（目標工件中心 − 來源工件中心，像素）。</summary>
    public (double Dx, double Dy)? AlignmentOffset { get; set; }

    /// <summary>是否沿用模板保存的定位對齊規則寫入目標視圖轉換器（僅在目標尚未啟用定位對齊時寫入，不覆蓋既有設定）。</summary>
    public bool ReuseAlignmentConfig { get; set; } = true;

    /// <summary>套用視圖區域時是否取代目標影像既有視圖。</summary>
    public bool ReplaceExistingViews { get; set; } = true;
}

/// <summary>P2-4：模板套用結果。</summary>
public sealed class RoiTemplateApplyResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public RoiTemplateApplyMode Mode { get; init; }
    public string TargetImageId { get; init; } = "";
    public int TargetImageWidth { get; init; }
    public int TargetImageHeight { get; init; }

    /// <summary>套用後的實際像素區域清單。</summary>
    public List<RoiTemplateAppliedRegion> Regions { get; init; } = new();

    /// <summary>是否有任何區域觸發邊界夾限。</summary>
    public bool WasClamped { get; init; }

    /// <summary>繁體中文警告訊息清單。</summary>
    public List<string> Warnings { get; init; } = new();

    public bool HasAlignmentTransform { get; init; }
    public double TranslationX { get; init; }
    public double TranslationY { get; init; }
    public double RotationDeg { get; init; }
    public double ScaleRatio { get; init; } = 1.0;

    /// <summary>是否已寫入目標視圖轉換器文件。</summary>
    public bool WrittenToTarget { get; init; }

    public int WrittenViewCount { get; init; }
    public int WrittenMaskCount { get; init; }

    /// <summary>目標視圖轉換器更新結果摘要（繁體中文）。</summary>
    public string Summary { get; init; } = "";
}
