namespace VzAiStudio.Core.Detection;

/// <summary>檢測標注工具。</summary>
public enum DetectionTool
{
    /// <summary>自由框：滑鼠斜拉矩形。</summary>
    FreeBox = 0,

    /// <summary>標準框：點選放置固定寬高矩形。</summary>
    StandardBox = 1,

    /// <summary>不學習區畫筆（共用分割遮罩結構）。</summary>
    IgnoreBrush = 2,

    /// <summary>智能標注前景點。</summary>
    SmartForeground = 3,

    /// <summary>智能標注背景點。</summary>
    SmartBackground = 4,

    /// <summary>選取／移動既有框。</summary>
    Select = 5,

    /// <summary>平移畫布。</summary>
    Pan = 6
}

/// <summary>檢測網路。對齊 3.3 簡單／中等／複雜三重網路。</summary>
public enum DetectionArchitecture
{
    /// <summary>簡單：輕量單尺度。</summary>
    Simple = 0,

    /// <summary>中等：雙尺度。</summary>
    Medium = 1,

    /// <summary>複雜：多尺度 FPN，強化小目標檢出。</summary>
    Complex = 2
}

/// <summary>影像標注狀態。</summary>
public enum DetectionImageStatus
{
    Unlabeled = 0,
    Ok = 1,
    Ng = 2
}
