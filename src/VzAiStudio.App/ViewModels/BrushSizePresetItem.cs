using System.Windows.Media;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.App.ViewModels;

/// <summary>筆刷預設大小下拉選單的一個項目（含自訂大小）。</summary>
public sealed class BrushSizePresetItem
{
    public BrushSizePresetItem(string name, int size, bool isCustom = false)
    {
        Name = name;
        Size = size;
        IsCustom = isCustom;
        // 圓點示意：依大小等比縮放，限制在 3～14 px，避免超出圖示格。
        DotDiameter = BrushSizePresets.DotDiameter(size);
        var brush = new SolidColorBrush(Color.FromRgb(0x3B, 0xD1, 0x6F));
        brush.Freeze();
        DotBrush = brush;
    }

    public string Name { get; }
    public int Size { get; }
    public bool IsCustom { get; }
    public double DotDiameter { get; }
    public Brush DotBrush { get; }
    public string ShortText => IsCustom ? $"自訂 {Size} px" : $"{Name} {Size}";
    public string DisplayText => IsCustom ? $"自訂 {Size} px" : $"{Name} {Size} px";
    public string ToolTip => IsCustom
        ? $"自訂 {Size} px — 目前大小不在四檔預設中（由 px 欄位或 A／D 調整）"
        : $"{Name}筆刷 — 將筆刷、線形筆與橡皮擦大小設為 {Size} px";

    public override string ToString() => DisplayText;
}
