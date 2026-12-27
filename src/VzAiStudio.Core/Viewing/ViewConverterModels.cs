namespace VzAiStudio.Core.Viewing;

/// <summary>
/// 同一變換群組共用的參數。編輯其中一個視圖會連動更新同群組視圖。
/// </summary>
public sealed class ViewTransformParams
{
    public double Width { get; set; } = 1;
    public double Height { get; set; } = 1;
    public double OffsetX { get; set; }
    public double OffsetY { get; set; }
    public double AngleDeg { get; set; }
    public double ErodeDilate { get; set; }
    public ViewCoordUnit Unit { get; set; } = ViewCoordUnit.Pixel;

    public ViewTransformParams Clone() => new()
    {
        Width = Width,
        Height = Height,
        OffsetX = OffsetX,
        OffsetY = OffsetY,
        AngleDeg = AngleDeg,
        ErodeDilate = ErodeDilate,
        Unit = Unit
    };
}

/// <summary>單一視圖。座標一律以影像像素保存，畫面再依單位換算顯示。</summary>
public sealed class ViewItem
{
    public string ViewId { get; set; } = "";
    public string TransformGroupId { get; set; } = "";
    public double Cx { get; set; }
    public double Cy { get; set; }
    public double Width { get; set; } = 1;
    public double Height { get; set; } = 1;
    public double AngleDeg { get; set; }
    public double ErodeDilate { get; set; }
    public ViewSourceKind Source { get; set; } = ViewSourceKind.Default;
    public List<string> ViewTagIds { get; set; } = new();
    public int? TileRow { get; set; }
    public int? TileCol { get; set; }

    public ViewItem Clone() => new()
    {
        ViewId = ViewId,
        TransformGroupId = TransformGroupId,
        Cx = Cx,
        Cy = Cy,
        Width = Width,
        Height = Height,
        AngleDeg = AngleDeg,
        ErodeDilate = ErodeDilate,
        Source = Source,
        ViewTagIds = ViewTagIds?.ToList() ?? [],
        TileRow = TileRow,
        TileCol = TileCol
    };
}

/// <summary>手動或自動產生的遮罩區域。</summary>
public sealed class ViewMaskRegion
{
    public string Id { get; set; } = "";
    public ViewMaskShape Shape { get; set; } = ViewMaskShape.Rectangle;
    public ViewMaskMode Mode { get; set; } = ViewMaskMode.Exclude;
    public ViewMaskSource Source { get; set; } = ViewMaskSource.Manual;
    public List<ViewPoint> Points { get; set; } = new();
    public string? Label { get; set; }

    public ViewMaskRegion Clone() => new()
    {
        Id = Id,
        Shape = Shape,
        Mode = Mode,
        Source = Source,
        Points = Points?.Select(p => p).ToList() ?? [],
        Label = Label
    };
}

/// <summary>單張影像在此視圖轉換器上的視圖與遮罩。</summary>
public sealed class ImageViewState
{
    public string ImageId { get; set; } = "";
    public List<ViewItem> Views { get; set; } = new();
    public List<ViewMaskRegion> Masks { get; set; } = new();
    public bool InvertMask { get; set; }
    public bool AutoMaskEnabled { get; set; }
    public bool UseFullImageAsTestMaskSource { get; set; }

    public ImageViewState Clone() => new()
    {
        ImageId = ImageId,
        Views = Views?.Select(v => v.Clone()).ToList() ?? [],
        Masks = Masks?.Select(m => m.Clone()).ToList() ?? [],
        InvertMask = InvertMask,
        AutoMaskEnabled = AutoMaskEnabled,
        UseFullImageAsTestMaskSource = UseFullImageAsTestMaskSource
    };
}

/// <summary>
/// 視圖過濾條件。勾選＝保留視圖，取消勾選＝不保留。
/// 預設保留所有 NG 類別，不保留 OK。
/// </summary>
public sealed class ViewFilterSettings
{
    public bool KeepOk { get; set; }
    public bool KeepAllNg { get; set; } = true;
    public List<string> KeepNgClassIds { get; set; } = new();

    public ViewFilterSettings Clone() => new()
    {
        KeepOk = KeepOk,
        KeepAllNg = KeepAllNg,
        KeepNgClassIds = KeepNgClassIds?.ToList() ?? []
    };
}

/// <summary>分割自動切分預設組態，供第 7 階段訓練與推理直接呼叫。</summary>
public sealed class AutoSplitSettings
{
    public bool Enabled { get; set; }
    public double TileWidth { get; set; } = 512;
    public double TileHeight { get; set; } = 512;
    public double Overlap { get; set; }
    public AutoSplitOverlapUnit OverlapUnit { get; set; } = AutoSplitOverlapUnit.Pixel;
    public AutoSplitBoundaryMode BoundaryMode { get; set; } = AutoSplitBoundaryMode.ShiftIn;
    public bool SkipFullyMasked { get; set; }

    public AutoSplitSettings Clone() => new()
    {
        Enabled = Enabled,
        TileWidth = TileWidth,
        TileHeight = TileHeight,
        Overlap = Overlap,
        OverlapUnit = OverlapUnit,
        BoundaryMode = BoundaryMode,
        SkipFullyMasked = SkipFullyMasked
    };
}

/// <summary>上次套用時的視圖快照，供分類／非監督分類大幅改動偵測。</summary>
public sealed class AppliedViewSnapshot
{
    public string ImageId { get; set; } = "";
    public List<ViewItem> Views { get; set; } = new();
}

/// <summary>
/// 上游節點檢出結果區域。第 5 階段尚無真實推理，僅定義乾淨介面供模擬／測試使用。
/// </summary>
public sealed class UpstreamResultRegion
{
    public string ImageId { get; set; } = "";
    public string? ClassId { get; set; }
    public string? ClassName { get; set; }
    public List<ViewPoint> Points { get; set; } = new();
}

/// <summary>單張影像的過濾來源。尚未推理時維持 Unknown。</summary>
public sealed class ViewFilterSource
{
    public string ImageId { get; set; } = "";
    public Models.JudgmentStatus Judgment { get; set; } = Models.JudgmentStatus.Unknown;
    public List<string> NgClassIds { get; set; } = new();
}

/// <summary>
/// 跟隨上游幾何匹配（geometry-match）或定位（location）自動轉正對齊 ROI 設定。
/// 啟用後，推論與視圖套用時會依上游目標中心 (Cx, Cy) 與旋轉角 AngleDeg 補償旋轉並裁切標準視圖，
/// 同時保留完整 2D 仿射矩陣供下游分割結果精準反投影回原圖座標。
/// </summary>
public sealed class ViewLocationAlignSettings
{
    public bool Enabled { get; set; }
    public bool CompensateRotation { get; set; } = true;
    public bool CompensateScale { get; set; } = true;
    public double ReferenceAngleDeg { get; set; }
    public double ExtraAngleDeg { get; set; }
    public ViewAlignmentRoiMode RoiMode { get; set; } = ViewAlignmentRoiMode.AutoFromMatch;
    public double RoiWidth { get; set; } = 256;
    public double RoiHeight { get; set; } = 256;
    public double SizeScale { get; set; } = 1.0;
    public double OffsetX { get; set; }
    public double OffsetY { get; set; }
    public double MinScore { get; set; }
    public int MaxTargets { get; set; }
    public bool PreferPoseOverRawPoints { get; set; } = true;

    public void Clamp()
    {
        RoiWidth = Math.Clamp(RoiWidth, ViewGeometry.MinViewSize, ViewImageCropper.MaxOutputSide);
        RoiHeight = Math.Clamp(RoiHeight, ViewGeometry.MinViewSize, ViewImageCropper.MaxOutputSide);
        SizeScale = Math.Clamp(SizeScale, 0.1, 10.0);
        MinScore = Math.Clamp(MinScore, 0.0, 1.0);
        MaxTargets = Math.Clamp(MaxTargets, 0, 256);
    }

    public ViewLocationAlignSettings Clone() => new()
    {
        Enabled = Enabled,
        CompensateRotation = CompensateRotation,
        CompensateScale = CompensateScale,
        ReferenceAngleDeg = ReferenceAngleDeg,
        ExtraAngleDeg = ExtraAngleDeg,
        RoiMode = RoiMode,
        RoiWidth = RoiWidth,
        RoiHeight = RoiHeight,
        SizeScale = SizeScale,
        OffsetX = OffsetX,
        OffsetY = OffsetY,
        MinScore = MinScore,
        MaxTargets = MaxTargets,
        PreferPoseOverRawPoints = PreferPoseOverRawPoints
    };
}

/// <summary>專案內 views/{nodeId}.vzview.json。</summary>
public sealed class ViewConverterDocument
{
    public string Format { get; set; } = "vzview";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public Dictionary<string, ViewTransformParams> TransformGroups { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ImageViewState> Images { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public ViewFilterSettings Filter { get; set; } = new();
    public AutoSplitSettings AutoSplit { get; set; } = new();
    public ViewLocationAlignSettings LocationAlign { get; set; } = new();
    public List<AppliedViewSnapshot> LastApplied { get; set; } = new();
    public bool Applied { get; set; }

    public ViewConverterDocument Clone()
    {
        return new ViewConverterDocument
        {
            Format = Format,
            FormatVersion = FormatVersion,
            NodeId = NodeId,
            TransformGroups = TransformGroups.ToDictionary(
                p => p.Key,
                p => p.Value.Clone(),
                StringComparer.OrdinalIgnoreCase),
            Images = Images.ToDictionary(
                p => p.Key,
                p => p.Value.Clone(),
                StringComparer.OrdinalIgnoreCase),
            Filter = Filter.Clone(),
            AutoSplit = AutoSplit.Clone(),
            LocationAlign = (LocationAlign ?? new ViewLocationAlignSettings()).Clone(),
            LastApplied = LastApplied.Select(s => new AppliedViewSnapshot
            {
                ImageId = s.ImageId,
                Views = s.Views.Select(v => v.Clone()).ToList()
            }).ToList(),
            Applied = Applied
        };
    }
}

/// <summary>視圖轉換器操作結果。</summary>
public sealed class ViewOperationResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";

    public static ViewOperationResult Ok(string message) => new() { Success = true, Message = message };
    public static ViewOperationResult Fail(string message) => new() { Success = false, Message = message };
}

/// <summary>自動切分預覽摘要。</summary>
public sealed class AutoSplitPreview
{
    public int TileCount { get; init; }
    public int Columns { get; init; }
    public int Rows { get; init; }
    public double OverlapXPx { get; init; }
    public double OverlapYPx { get; init; }
    public string BoundaryDescription { get; init; } = "";
    public string SummaryText { get; init; } = "";
    public IReadOnlyList<AutoSplitTile> Tiles { get; init; } = Array.Empty<AutoSplitTile>();
}

/// <summary>單一自動切分切塊。</summary>
public sealed class AutoSplitTile
{
    public int Row { get; init; }
    public int Col { get; init; }
    public double X { get; init; }
    public double Y { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }
    public double PadRight { get; init; }
    public double PadBottom { get; init; }
}

/// <summary>大幅改動偵測閾值與結果。</summary>
public sealed class ViewChangeThresholds
{
    public double MinIoU { get; set; } = 0.75;
    public double MaxAngleDeltaDeg { get; set; } = 10;
    public double MaxCenterShiftRatio { get; set; } = 0.25;
    public double MaxSizeChangeRatio { get; set; } = 0.25;
}

public sealed class ViewChangeDetectionResult
{
    public bool IsLargeChange { get; init; }
    public string Summary { get; init; } = "";
    public IReadOnlyList<string> Details { get; init; } = Array.Empty<string>();
}

/// <summary>分類類下游節點識別，供套用前警告。</summary>
public static class ClassifyDownstream
{
    public static readonly HashSet<string> TypeIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "classify",
        "unsuper-classify",
        "el-classify",
        "el-unsuper-classify",
        "el-anomaly-classify"
    };

    public static bool IsClassifyLike(string? typeId) =>
        !string.IsNullOrWhiteSpace(typeId) && TypeIds.Contains(typeId);
}
