namespace VzAiStudio.Core.Location;

/// <summary>定位標注工具。</summary>
public enum LocationTool
{
    /// <summary>精確方形點。</summary>
    PrecisePoint = 0,

    /// <summary>快速定位：先畫平行線段再拉框產生旋轉矩形。</summary>
    QuickLocate = 1,

    /// <summary>不學習區。</summary>
    IgnoreBrush = 2,

    /// <summary>選取／移動。</summary>
    Select = 3,

    /// <summary>平移畫布。</summary>
    Pan = 4
}

/// <summary>定位網路類型。</summary>
public enum LocationNetworkKind
{
    Fast = 0,
    HighPrecision = 1
}

/// <summary>影像標注狀態。</summary>
public enum LocationImageStatus
{
    Unlabeled = 0,
    Ok = 1,
    Ng = 2
}
