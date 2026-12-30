namespace VzAiStudio.Core.Viewing;

/// <summary>座標單位：像素或相對影像尺寸的比例。</summary>
public enum ViewCoordUnit
{
    /// <summary>按像素（px）。</summary>
    Pixel = 0,

    /// <summary>按比例（%），相對目前影像寬或高。</summary>
    Percent = 1
}

/// <summary>視圖來源，供清單與後續階段辨識。</summary>
public enum ViewSourceKind
{
    /// <summary>預設整張圖視圖。</summary>
    Default = 0,

    /// <summary>使用者手繪或手調。</summary>
    Manual = 1,

    /// <summary>網格劃分產生。</summary>
    Split = 2,

    /// <summary>分割自動切分產生。</summary>
    AutoTile = 3,

    /// <summary>合併產生。</summary>
    Merged = 4,

    /// <summary>由上游定位／幾何匹配自動轉正對齊產生。</summary>
    LocationAligned = 5,

    /// <summary>依上游分割結果動態裁切產生。</summary>
    DynamicCrop = 6
}

/// <summary>遮罩形狀。</summary>
public enum ViewMaskShape
{
    Rectangle = 0,
    Polygon = 1
}

/// <summary>遮罩語意：排除或保留。</summary>
public enum ViewMaskMode
{
    /// <summary>排除區：此範圍不作為有效視圖來源。</summary>
    Exclude = 0,

    /// <summary>保留區：僅此範圍作為有效視圖來源。</summary>
    Include = 1
}

/// <summary>遮罩來源。</summary>
public enum ViewMaskSource
{
    Manual = 0,
    Auto = 1
}

/// <summary>自動切分邊界處理模式。</summary>
public enum AutoSplitBoundaryMode
{
    /// <summary>靠邊內縮，切塊保持固定大小。</summary>
    ShiftIn = 0,

    /// <summary>保留邊緣餘塊，最後一塊可以較小。</summary>
    IncludePartial = 1,

    /// <summary>固定大小並標記需補邊的尺寸。</summary>
    PadHint = 2
}

/// <summary>重疊度量測單位。</summary>
public enum AutoSplitOverlapUnit
{
    Pixel = 0,
    Percent = 1
}

/// <summary>畫布控制點種類。</summary>
public enum ViewHandleKind
{
    None = 0,
    Move = 1,
    Rotate = 2,
    CornerNw = 3,
    CornerNe = 4,
    CornerSe = 5,
    CornerSw = 6,
    EdgeN = 7,
    EdgeE = 8,
    EdgeS = 9,
    EdgeW = 10
}

/// <summary>跟隨上游定位／幾何匹配對齊時的 ROI 尺寸模式。</summary>
public enum ViewAlignmentRoiMode
{
    /// <summary>自動使用匹配範本／目標框尺寸（可乘上尺寸倍率）。</summary>
    AutoFromMatch = 0,

    /// <summary>使用固定像素寬高。</summary>
    FixedSize = 1
}
