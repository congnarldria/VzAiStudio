using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.Classification;

/// <summary>分類標籤。點標籤即可，顏色唯一不可重複。</summary>
public static class ClassificationPaletteService
{
    public static ClassificationPalette CreateDefault()
    {
        var palette = new ClassificationPalette();
        palette.Classes.Add(new ClassificationLabelClass { Id = 1, Name = "OK", Color = TagColorPalette.Colors[1], Visible = true });
        palette.Classes.Add(new ClassificationLabelClass { Id = 2, Name = "NG", Color = TagColorPalette.Colors[2], Visible = true });
        palette.DefaultLabelId = 1;
        palette.SelectedLabelId = 1;
        return palette;
    }

    public static void Normalize(ClassificationPalette palette)
    {
        ArgumentNullException.ThrowIfNull(palette);
        palette.Classes ??= [];
        var usedIds = new HashSet<byte>();
        var usedColors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleaned = new List<ClassificationLabelClass>();
        foreach (var item in palette.Classes)
        {
            if (item.Id < 1 || !usedIds.Add(item.Id))
                continue;
            item.Name = string.IsNullOrWhiteSpace(item.Name) ? $"類別{item.Id}" : item.Name.Trim();
            item.Color = DetectionPaletteService.NormalizeColor(item.Color, TagColorPalette.Colors[(item.Id - 1) % TagColorPalette.Colors.Count]);
            if (!usedColors.Add(item.Color))
                throw new StudioException($"分類標籤顏色不可重複：{item.Color}");
            cleaned.Add(item);
        }

        palette.Classes = cleaned;
        if (palette.Classes.Count == 0)
            palette.Classes = CreateDefault().Classes;
        if (palette.Classes.All(c => c.Id != palette.DefaultLabelId))
            palette.DefaultLabelId = palette.Classes[0].Id;
        if (palette.Classes.All(c => c.Id != palette.SelectedLabelId))
            palette.SelectedLabelId = palette.DefaultLabelId;
    }

    public static ClassificationLabelClass Add(ClassificationPalette palette, string name, string? color = null)
    {
        palette.Classes ??= [];
        byte id = 1;
        var used = palette.Classes.Select(c => c.Id).ToHashSet();
        while (used.Contains(id) && id < 254)
            id++;
        var chosen = DetectionPaletteService.NormalizeColor(color ?? Allocate(palette), TagColorPalette.Colors[0]);
        if (palette.Classes.Any(c => string.Equals(c.Color, chosen, StringComparison.OrdinalIgnoreCase)))
            throw new StudioException($"分類標籤顏色不可重複：{chosen}");
        var item = new ClassificationLabelClass { Id = id, Name = string.IsNullOrWhiteSpace(name) ? $"類別{id}" : name.Trim(), Color = chosen, Visible = true };
        palette.Classes.Add(item);
        palette.SelectedLabelId = id;
        return item;
    }

    public static void SetColor(ClassificationPalette palette, byte id, string color)
    {
        var item = palette.Classes.FirstOrDefault(c => c.Id == id) ?? throw new StudioException("找不到指定分類標籤。");
        var normalized = DetectionPaletteService.NormalizeColor(color, item.Color);
        if (palette.Classes.Any(c => c.Id != id && string.Equals(c.Color, normalized, StringComparison.OrdinalIgnoreCase)))
            throw new StudioException($"分類標籤顏色不可重複：{normalized}");
        item.Color = normalized;
    }

    private static string Allocate(ClassificationPalette palette)
    {
        var used = palette.Classes.Select(c => c.Color).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var c in TagColorPalette.Colors)
        {
            if (!used.Contains(c))
                return c;
        }

        throw new StudioException("無法配置新的唯一分類顏色。");
    }
}
