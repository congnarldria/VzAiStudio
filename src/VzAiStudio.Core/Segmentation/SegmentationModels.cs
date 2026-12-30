namespace VzAiStudio.Core.Segmentation;

/// <summary>缺陷標籤類別。顏色在同一分割模組內必須唯一。</summary>
public sealed class LabelClass
{
    public byte Id { get; set; }
    public string Name { get; set; } = "";
    public string Color { get; set; } = LabelPaletteService.DefaultDefectColor;
    public bool Visible { get; set; } = true;

    /// <summary>
    /// 類別屬性（例如「NG 缺陷」、「OK／背景」或自訂屬性），供標注管理的「屬性」篩選使用。
    /// 舊專案 JSON 沒有此欄位時，反序列化會得到預設值「NG 缺陷」。
    /// </summary>
    public string Attribute { get; set; } = LabelClassAttributes.NgDefect;

    public LabelClass Clone() => new()
    {
        Id = Id,
        Name = Name,
        Color = Color,
        Visible = Visible,
        Attribute = Attribute
    };
}

/// <summary>分割模組的標籤調色盤與繪製屬性。</summary>
public sealed class LabelPalette
{
    public List<LabelClass> Classes { get; set; } = new();
    public string DrawingColor { get; set; } = "#FFFFFF";
    public bool UseDefaultLabel { get; set; } = true;
    public byte DefaultLabelId { get; set; } = 1;
    public byte SelectedLabelId { get; set; } = 1;

    /// <summary>
    /// 鎖定的單一標籤 ID。有值時，缺陷圖層的畫筆、填充、智能標注與腐蝕膨脹一律使用此類別，
    /// 即使之後在清單點選其他類別也不會改變繪製類別；null 代表未鎖定。舊專案沒有此欄位時為未鎖定。
    /// </summary>
    public byte? LockedLabelId { get; set; }

    /// <summary>配色版本。0 代表舊工程（預設紅色），開啟時會遷移並記為目前版本。</summary>
    public int ColorSchemeVersion { get; set; }

    public LabelPalette Clone() => new()
    {
        ColorSchemeVersion = ColorSchemeVersion,
        Classes = Classes.Select(c => c.Clone()).ToList(),
        DrawingColor = DrawingColor,
        UseDefaultLabel = UseDefaultLabel,
        DefaultLabelId = DefaultLabelId,
        SelectedLabelId = SelectedLabelId,
        LockedLabelId = LockedLabelId
    };
}

/// <summary>單一影像在分割模組中的狀態摘要。</summary>
public sealed class SegmentationImageRecord
{
    public string ImageId { get; set; } = "";
    public SegmentationImageStatus Status { get; set; } = SegmentationImageStatus.Unlabeled;
    public bool HasFocusLearning { get; set; }
    public bool HasIgnore { get; set; }
    public Dictionary<string, SegmentationViewRecord> Views { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>單一視圖（或整圖 full）的遮罩中繼資料。</summary>
public sealed class SegmentationViewRecord
{
    public string ViewId { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public bool HasDefect { get; set; }
    public bool HasFocusLearning { get; set; }
    public bool HasIgnore { get; set; }

    // ── 視圖幾何紀錄（VZA-9 視圖轉換 → 分割資料連動）──
    // 保存這份遮罩最後一次寫入時，上游「已套用」視圖的幾何。
    // 全部為 null 代表舊檔或整張圖，載入時不做幾何比對。

    /// <summary>上游已套用視圖的中心 X（影像像素）。</summary>
    public double? ViewCx { get; set; }

    /// <summary>上游已套用視圖的中心 Y（影像像素）。</summary>
    public double? ViewCy { get; set; }

    /// <summary>上游已套用視圖寬度（影像像素）。</summary>
    public double? ViewWidth { get; set; }

    /// <summary>上游已套用視圖高度（影像像素）。</summary>
    public double? ViewHeight { get; set; }

    /// <summary>上游已套用視圖角度（度）。</summary>
    public double? ViewAngleDeg { get; set; }

    /// <summary>是否已記錄視圖幾何。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasViewGeometry => ViewCx is not null && ViewCy is not null && ViewWidth is not null && ViewHeight is not null;

    /// <summary>複製幾何紀錄到另一筆紀錄。</summary>
    public void CopyViewGeometryTo(SegmentationViewRecord target)
    {
        target.ViewCx = ViewCx;
        target.ViewCy = ViewCy;
        target.ViewWidth = ViewWidth;
        target.ViewHeight = ViewHeight;
        target.ViewAngleDeg = ViewAngleDeg;
    }

    /// <summary>從上游視圖寫入幾何紀錄。</summary>
    public void SetViewGeometry(VzAiStudio.Core.Viewing.ViewItem view)
    {
        ViewCx = view.Cx;
        ViewCy = view.Cy;
        ViewWidth = view.Width;
        ViewHeight = view.Height;
        ViewAngleDeg = view.AngleDeg;
    }

    /// <summary>清除幾何紀錄。</summary>
    public void ClearViewGeometry()
    {
        ViewCx = ViewCy = ViewWidth = ViewHeight = ViewAngleDeg = null;
    }
}

/// <summary>
/// 分割節點的標注文件。實際像素遮罩以 RLE 二進位另存，不寫進 JSON。
/// </summary>
public sealed class SegmentationAnnotationDocument
{
    public string Format { get; set; } = "vzseg";
    public int FormatVersion { get; set; } = 1;
    public string NodeId { get; set; } = "";
    public LabelPalette Palette { get; set; } = new();
    public Dictionary<string, SegmentationImageRecord> Images { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>連通區域（Component）的全貌資訊。</summary>
public sealed class AnnotationComponentInfo
{
    public string ComponentId { get; set; } = "";
    public string ImageId { get; set; } = "";
    public string ViewId { get; set; } = "";
    public AnnotationLayerType Layer { get; set; }
    public byte ClassId { get; set; }
    public string ClassName { get; set; } = "";
    public string ClassColor { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double AngleDeg { get; set; }
    public int Area { get; set; }
    public double CenterX { get; set; }
    public double CenterY { get; set; }

    /// <summary>
    /// 此連通區域的類別屬性。缺陷區域取自所屬類別的屬性；空白時依圖層推定（缺陷＝NG 缺陷）。
    /// 重點學習區與不學習區一律由圖層決定。
    /// </summary>
    public string ClassAttribute { get; set; } = "";
}

/// <summary>標注篩選條件。未指定的範圍表示不限制。</summary>
public sealed class AnnotationFilterCriteria
{
    public byte? ClassId { get; set; }

    /// <summary>類別屬性篩選（例如「NG 缺陷」、「OK／背景」、自訂屬性）。null、空白或「全部屬性」代表不限制。</summary>
    public string? ClassAttribute { get; set; }

    public AnnotationCollectionKind Collection { get; set; } = AnnotationCollectionKind.Any;
    public double? MinX { get; set; }
    public double? MaxX { get; set; }
    public double? MinY { get; set; }
    public double? MaxY { get; set; }
    public double? MinWidth { get; set; }
    public double? MaxWidth { get; set; }
    public double? MinHeight { get; set; }
    public double? MaxHeight { get; set; }
    public double? MinAngle { get; set; }
    public double? MaxAngle { get; set; }
    public int? MinArea { get; set; }
    public int? MaxArea { get; set; }
}

/// <summary>直方圖單一桶。</summary>
public sealed class HistogramBucket
{
    public string Label { get; set; } = "";
    public double RangeStart { get; set; }
    public double RangeEnd { get; set; }
    public int Count { get; set; }

    /// <summary>此桶佔全部連通區域的百分比（0～100）。位置九宮格與 X／Y 區間會填入。</summary>
    public double Percent { get; set; }
}

/// <summary>標注分佈統計報告。直方圖桶由 Core 計算。</summary>
public sealed class AnnotationDistributionReport
{
    public int TotalComponents { get; set; }
    public List<HistogramBucket> ClassDistribution { get; set; } = new();
    public List<HistogramBucket> PositionGrid { get; set; } = new();
    /// <summary>舊版四象限位置統計（保留供相容）。</summary>
    public List<HistogramBucket> Quadrants { get; set; } = new();

    /// <summary>3×3 九宮格位置分佈，依序為左上、中上、右上、左中、中央、右中、左下、中下、右下。</summary>
    public List<HistogramBucket> NineGrid { get; set; } = new();

    /// <summary>X 軸相對位置（0～100%）區間統計。</summary>
    public List<HistogramBucket> PositionXBins { get; set; } = new();

    /// <summary>Y 軸相對位置（0～100%）區間統計。</summary>
    public List<HistogramBucket> PositionYBins { get; set; } = new();

    /// <summary>位置統計採用的參考寬度（像素）。</summary>
    public double PositionReferenceWidth { get; set; }

    /// <summary>位置統計採用的參考高度（像素）。</summary>
    public double PositionReferenceHeight { get; set; }

    /// <summary>原圖寬度未知，X 方向改用實際標注座標範圍。</summary>
    public bool PositionUsedAnnotationExtentX { get; set; }

    /// <summary>原圖高度未知，Y 方向改用實際標注座標範圍。</summary>
    public bool PositionUsedAnnotationExtentY { get; set; }

    /// <summary>位置統計基準的繁體中文說明。</summary>
    public string PositionBasisText { get; set; } = "";
    public List<HistogramBucket> WidthHistogram { get; set; } = new();
    public List<HistogramBucket> HeightHistogram { get; set; } = new();
    public List<HistogramBucket> AngleHistogram { get; set; } = new();
    public List<HistogramBucket> AreaHistogram { get; set; } = new();
}

/// <summary>智能標注的一筆前景或背景筆劃。</summary>
public sealed class SmartAnnotationStroke
{
    public SmartStrokeKind Kind { get; set; }
    public int Radius { get; set; } = 2;
    public List<MaskPoint> Points { get; set; } = new();
}

/// <summary>整數像素點。</summary>
public readonly record struct MaskPoint(int X, int Y);

/// <summary>軸對齊整數矩形，供 ROI 與 dirty-rect 使用。</summary>
public readonly record struct MaskRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool Contains(int x, int y) => x >= X && y >= Y && x < Right && y < Bottom;

    public static MaskRect ClampTo(int x, int y, int w, int h, int imageWidth, int imageHeight)
    {
        int x0 = Math.Clamp(x, 0, imageWidth);
        int y0 = Math.Clamp(y, 0, imageHeight);
        int x1 = Math.Clamp(x + w, 0, imageWidth);
        int y1 = Math.Clamp(y + h, 0, imageHeight);
        return new MaskRect(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
    }

    public MaskRect Union(MaskRect other)
    {
        if (Width <= 0 || Height <= 0) return other;
        if (other.Width <= 0 || other.Height <= 0) return this;
        int x0 = Math.Min(X, other.X);
        int y0 = Math.Min(Y, other.Y);
        int x1 = Math.Max(Right, other.Right);
        int y1 = Math.Max(Bottom, other.Bottom);
        return new MaskRect(x0, y0, x1 - x0, y1 - y0);
    }
}

/// <summary>智能標注預覽結果。</summary>
public sealed class SmartSegmentationPreview
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public byte[] Mask { get; init; } = [];
    public int Width { get; init; }
    public int Height { get; init; }
    public int SelectedPixels { get; init; }
}

/// <summary>保存測試結果為標注的回傳。</summary>
public sealed class SaveTestResultAsLabelResult
{
    public SaveTestResultStatus Status { get; init; } = SaveTestResultStatus.NotAvailableUntilInference;
    public bool Applied { get; init; }
    public string Message { get; init; } = SaveTestResultAsLabel.UnavailableMessage;
}

/// <summary>分割操作結果。</summary>
public sealed class SegmentationOperationResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";

    public static SegmentationOperationResult Ok(string message) => new() { Success = true, Message = message };
    public static SegmentationOperationResult Fail(string message) => new() { Success = false, Message = message };
}

/// <summary>磁碟遮罩尺寸檢查結果。</summary>
public sealed class MaskSizeInspection
{
    /// <summary>至少有一個遮罩檔存在。</summary>
    public bool AnyFileExists { get; set; }

    /// <summary>至少有一個遮罩檔尺寸與目前影像不符。</summary>
    public bool SizeMismatch { get; set; }

    /// <summary>尺寸不符的遮罩檔是否全部完全空白。</summary>
    public bool MismatchedFilesBlank { get; set; }

    /// <summary>任何圖層含有非零像素。</summary>
    public bool AnyContent { get; set; }

    public int StoredWidth { get; set; }
    public int StoredHeight { get; set; }
}

/// <summary>多視圖遮罩合併結果（整圖座標）。</summary>
public sealed class MergedMaskResult
{
    public MaskCanvas Canvas { get; set; } = new(1, 1);

    /// <summary>實際併入且含有標註的非 full 視圖。</summary>
    public List<string> MergedViewIds { get; } = new();

    /// <summary>尺寸不符且含標註、因此未併入的檔案說明（原檔保留）。</summary>
    public List<string> Unreadable { get; } = new();

    /// <summary>不同視圖在同一像素標了不同類別的像素數（保留先併入者）。</summary>
    public int ConflictPixels { get; set; }
}

/// <summary>使用者面對「遮罩尺寸不符」或「上游視圖幾何改變」時的選擇。</summary>
public enum MaskConflictChoice
{
    /// <summary>保留舊遮罩，不覆蓋、不刪除（允許繼續編輯，保存時才寫回）。</summary>
    KeepOld,

    /// <summary>清空並依目前尺寸／新幾何重建。</summary>
    Rebuild,

    /// <summary>僅先檢視，本次不寫回磁碟。</summary>
    ViewOnly
}
