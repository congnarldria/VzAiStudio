namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 分割標注筆刷的四檔預設大小。圓形筆、方形筆、線形筆、方形線筆與橡皮擦共用同一個 BrushSize，
/// 因此選擇預設大小會同時套用到這些工具。
/// </summary>
public static class BrushSizePresets
{
    /// <summary>四檔預設：小 5 px、中 15 px、大 30 px、特大 60 px。</summary>
    public static IReadOnlyList<BrushSizePreset> All { get; } =
    [
        new("小", 5),
        new("中", 15),
        new("大", 30),
        new("特大", 60)
    ];

    /// <summary>是否為四檔預設之一。</summary>
    public static bool IsPreset(int size) => All.Any(p => p.Size == size);

    /// <summary>下拉選單顯示文字。不在四檔時顯示「自訂 N px」。</summary>
    public static string DisplayText(int size)
    {
        var preset = All.FirstOrDefault(p => p.Size == size);
        return preset is null ? $"自訂 {size} px" : $"{preset.Name} {preset.Size} px";
    }

    /// <summary>下拉選單項目的繁中提示。</summary>
    public static string ToolTip(BrushSizePreset preset) =>
        $"{preset.Name}筆刷 — 將筆刷、線形筆與橡皮擦大小設為 {preset.Size} px";
}

/// <summary>單一筆刷預設大小。</summary>
public sealed record BrushSizePreset(string Name, int Size)
{
    public string DisplayText => $"{Name} {Size} px";
}
