using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.Location;

/// <summary>定位標籤 CRUD。顏色不可重複。</summary>
public static class LocationPaletteService
{
    public static LocationPalette CreateDefault()
    {
        var palette = new LocationPalette();
        palette.Classes.Add(new LocationLabelClass
        {
            Id = 1,
            Name = "關鍵點",
            Color = TagColorPalette.Colors[2],
            Visible = true
        });
        palette.DefaultLabelId = 1;
        palette.SelectedLabelId = 1;
        return palette;
    }

    public static void Normalize(LocationPalette palette)
    {
        palette.Classes ??= [];
        palette.StrokeWidth = Math.Clamp(palette.StrokeWidth <= 0 ? 2 : palette.StrokeWidth, 1, 16);
        palette.PointSize = Math.Clamp(palette.PointSize <= 0 ? 8 : palette.PointSize, 2, 128);
        var usedIds = new HashSet<byte>();
        var usedColors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleaned = new List<LocationLabelClass>();
        foreach (var item in palette.Classes)
        {
            if (item.Id < 1 || !usedIds.Add(item.Id))
                continue;
            item.Name = string.IsNullOrWhiteSpace(item.Name) ? $"類別{item.Id}" : item.Name.Trim();
            item.Color = string.IsNullOrWhiteSpace(item.Color) ? TagColorPalette.Colors[(item.Id - 1) % TagColorPalette.Colors.Count] : item.Color.Trim();
            if (!usedColors.Add(item.Color))
                throw new StudioException($"定位標籤顏色不可重複：{item.Color}");
            cleaned.Add(item);
        }

        palette.Classes = cleaned;
        if (palette.Classes.Count == 0)
            palette.Classes.Add(CreateDefault().Classes[0]);
        if (palette.Classes.All(c => c.Id != palette.SelectedLabelId))
            palette.SelectedLabelId = palette.Classes[0].Id;
        if (palette.Classes.All(c => c.Id != palette.DefaultLabelId))
            palette.DefaultLabelId = palette.Classes[0].Id;
    }

    public static LocationLabelClass Add(LocationPalette palette, string name, string color)
    {
        Normalize(palette);
        if (palette.Classes.Any(c => string.Equals(c.Color, color, StringComparison.OrdinalIgnoreCase)))
            throw new StudioException("定位標籤顏色不可重複。");
        byte id = 1;
        var used = palette.Classes.Select(c => c.Id).ToHashSet();
        while (used.Contains(id) && id < 254)
            id++;
        var item = new LocationLabelClass { Id = id, Name = name.Trim(), Color = color.Trim(), Visible = true };
        palette.Classes.Add(item);
        palette.SelectedLabelId = id;
        return item;
    }

    public static void SetColor(LocationPalette palette, byte id, string color)
    {
        if (palette.Classes.Any(c => c.Id != id && string.Equals(c.Color, color, StringComparison.OrdinalIgnoreCase)))
            throw new StudioException("定位標籤顏色不可重複。");
        var item = palette.Classes.FirstOrDefault(c => c.Id == id) ?? throw new StudioException("找不到指定標籤。");
        item.Color = color.Trim();
    }
}
