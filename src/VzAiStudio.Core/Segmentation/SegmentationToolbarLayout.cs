namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 分割標注工作區上方工具區的高度規則。
/// 高度存在使用者偏好設定，不寫入專案或 recent-projects.json。
/// </summary>
public static class SegmentationToolbarLayout
{
    /// <summary>最小高度：至少完整保留標題列（42px），其餘內容改以垂直捲動使用。</summary>
    public const double MinHeight = 42;

    /// <summary>預設高度：標題列 42 + 屬性列 38。圖層顯示列留在畫布上方，不佔工具區。</summary>
    public const double DefaultHeight = 80;

    /// <summary>寫入設定檔時的絕對上限，避免異常大的數值把畫布擠掉。</summary>
    public const double AbsoluteMaxHeight = 480;

    /// <summary>工具區下方至少保留的工作區高度，確保影像畫布不會被擠到沒有。</summary>
    public const double MinCanvasAreaHeight = 200;

    /// <summary>水平分隔線本身的高度。</summary>
    public const double SplitterHeight = 6;

    /// <summary>
    /// 把設定檔中的高度正規化。0 或無效值代表「使用預設高度」。
    /// </summary>
    public static double ClampStored(double height)
    {
        if (double.IsNaN(height) || double.IsInfinity(height) || height <= 0)
            return 0;
        return Math.Clamp(height, MinHeight, AbsoluteMaxHeight);
    }

    /// <summary>
    /// 依目前工作區可用高度，算出工具區允許的最大高度。
    /// </summary>
    public static double ResolveMaxHeight(double availableHeight)
    {
        if (double.IsNaN(availableHeight) || double.IsInfinity(availableHeight) || availableHeight <= 0)
            return AbsoluteMaxHeight;

        double max = availableHeight - SplitterHeight - MinCanvasAreaHeight;
        if (max < MinHeight)
            return MinHeight;
        return Math.Min(max, AbsoluteMaxHeight);
    }

    /// <summary>
    /// 把已儲存高度（0 表示預設）套用到目前可用高度，並夾在最小／最大範圍內。
    /// </summary>
    public static double ResolveHeight(double storedHeight, double availableHeight)
    {
        double value = storedHeight > 0 ? storedHeight : DefaultHeight;
        double max = ResolveMaxHeight(availableHeight);
        return Math.Clamp(value, MinHeight, max);
    }
}
