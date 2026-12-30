namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 分割標注工具的繁體中文顯示名稱，對應分割標注視窗上方工具列的按鈕文字。
/// 以工具列的 CommandParameter（工具列舉名稱）查詢，避免狀態列顯示英文列舉名稱。
/// </summary>
public static class SegmentationToolDisplayNames
{
    private static readonly Dictionary<string, string> Names = new(StringComparer.Ordinal)
    {
        ["CircleBrush"] = "圓形筆",
        ["SquareBrush"] = "方形筆",
        ["LineBrush"] = "線形筆",
        ["SquareLineBrush"] = "方形線筆",
        ["PenFill"] = "鋼筆填充",
        ["PencilFill"] = "鉛筆填充",
        ["TwoPointCircle"] = "兩點畫圓",
        ["MagicWand"] = "魔術棒",
        ["SmartForeground"] = "增加筆",
        ["SmartBackground"] = "刪除筆",
        ["Eraser"] = "橡皮擦",
        ["Pan"] = "平移",
        ["EdgeSnapBox"] = "貼邊框選",
        ["EdgeSnapPoint"] = "貼邊點選",
        ["Sam"] = "SAM 智能標注"
    };

    /// <summary>所有已知的工具列舉名稱。</summary>
    public static IReadOnlyCollection<string> KnownToolNames => Names.Keys;

    /// <summary>取得工具的繁體中文按鈕名稱；未知名稱回傳「未知工具」，不會回傳英文列舉名稱。</summary>
    public static string GetDisplayName(string? toolName)
    {
        if (toolName is not null && Names.TryGetValue(toolName, out var display))
            return display;
        return "未知工具";
    }
}
