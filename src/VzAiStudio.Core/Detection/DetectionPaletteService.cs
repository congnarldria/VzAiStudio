using System.Globalization;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.Detection;

/// <summary>檢測標籤 CRUD。顏色在同一調色盤內不可重複。</summary>
public static class DetectionPaletteService
{
    public static DetectionPalette CreateDefault()
    {
        var palette = new DetectionPalette();
        palette.Classes.Add(new DetectionLabelClass
        {
            Id = 1,
            Name = "目標",
            Color = TagColorPalette.Colors[2],
            Visible = true
        });
        palette.DefaultLabelId = 1;
        palette.SelectedLabelId = 1;
        palette.UseDefaultLabel = true;
        palette.DrawingColor = "#FFFFFF";
        palette.StrokeWidth = 2;
        palette.StandardBoxWidth = 32;
        palette.StandardBoxHeight = 32;
        return palette;
    }

    public static void Normalize(DetectionPalette palette)
    {
        ArgumentNullException.ThrowIfNull(palette);
        palette.Classes ??= [];
        palette.DrawingColor = NormalizeColor(palette.DrawingColor, "#FFFFFF");
        palette.StrokeWidth = Math.Clamp(palette.StrokeWidth <= 0 ? 2 : palette.StrokeWidth, 1, 16);
        palette.StandardBoxWidth = Math.Clamp(palette.StandardBoxWidth <= 0 ? 32 : palette.StandardBoxWidth, 2, 99999);
        palette.StandardBoxHeight = Math.Clamp(palette.StandardBoxHeight <= 0 ? 32 : palette.StandardBoxHeight, 2, 99999);
        var usedIds = new HashSet<byte>();
        var usedColors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleaned = new List<DetectionLabelClass>();
        foreach (var item in palette.Classes)
        {
            if (item.Id < 1)
                continue;
            if (!usedIds.Add(item.Id))
                continue;
            item.Name = string.IsNullOrWhiteSpace(item.Name) ? $"類別{item.Id}" : item.Name.Trim();
            item.Color = NormalizeColor(item.Color, TagColorPalette.Colors[(item.Id - 1) % TagColorPalette.Colors.Count]);
            if (!usedColors.Add(item.Color))
                throw new StudioException($"檢測標籤顏色不可重複：{item.Color}");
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

    public static DetectionLabelClass Add(DetectionPalette palette, string name, string? color = null)
    {
        ArgumentNullException.ThrowIfNull(palette);
        palette.Classes ??= [];
        byte id = 1;
        var used = palette.Classes.Select(c => c.Id).ToHashSet();
        while (used.Contains(id) && id < 254)
            id++;
        var chosen = color ?? AllocateColor(palette);
        chosen = NormalizeColor(chosen, TagColorPalette.Colors[0]);
        if (palette.Classes.Any(c => string.Equals(c.Color, chosen, StringComparison.OrdinalIgnoreCase)))
            throw new StudioException($"檢測標籤顏色不可重複：{chosen}");

        var item = new DetectionLabelClass
        {
            Id = id,
            Name = string.IsNullOrWhiteSpace(name) ? $"類別{id}" : name.Trim(),
            Color = chosen,
            Visible = true
        };
        palette.Classes.Add(item);
        palette.SelectedLabelId = id;
        return item;
    }

    public static void SetColor(DetectionPalette palette, byte id, string color)
    {
        var item = palette.Classes.FirstOrDefault(c => c.Id == id)
                   ?? throw new StudioException("找不到指定檢測標籤。");
        var normalized = NormalizeColor(color, item.Color);
        if (palette.Classes.Any(c => c.Id != id && string.Equals(c.Color, normalized, StringComparison.OrdinalIgnoreCase)))
            throw new StudioException($"檢測標籤顏色不可重複：{normalized}");
        item.Color = normalized;
    }

    public static string AllocateColor(DetectionPalette palette)
    {
        var used = palette.Classes.Select(c => c.Color).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var c in TagColorPalette.Colors)
        {
            if (!used.Contains(c))
                return c;
        }

        for (int i = 0; i < 360; i += 17)
        {
            var hex = HsvToHex(i, 0.65, 0.9);
            if (!used.Contains(hex))
                return hex;
        }

        throw new StudioException("無法配置新的唯一標籤顏色。");
    }

    public static string NormalizeColor(string? color, string fallback)
    {
        if (string.IsNullOrWhiteSpace(color))
            return fallback;
        var value = color.Trim();
        if (value.StartsWith('#'))
            value = value[1..];
        if (value.Length != 6 || !int.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
            return fallback;
        return "#" + value.ToUpperInvariant();
    }

    private static string HsvToHex(double h, double s, double v)
    {
        double c = v * s;
        double x = c * (1 - Math.Abs(h / 60 % 2 - 1));
        double m = v - c;
        double r = 0, g = 0, b = 0;
        if (h < 60) { r = c; g = x; }
        else if (h < 120) { r = x; g = c; }
        else if (h < 180) { g = c; b = x; }
        else if (h < 240) { g = x; b = c; }
        else if (h < 300) { r = x; b = c; }
        else { r = c; b = x; }
        int R = (int)Math.Round((r + m) * 255);
        int G = (int)Math.Round((g + m) * 255);
        int B = (int)Math.Round((b + m) * 255);
        return $"#{R:X2}{G:X2}{B:X2}";
    }
}
