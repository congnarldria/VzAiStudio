using System.Globalization;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.VlmDetection;

/// <summary>VLM 類別 CRUD。顏色不可重複；提示詞可為繁中或英文。</summary>
public static class VlmPaletteService
{
    public static VlmPalette CreateDefault()
    {
        var palette = new VlmPalette();
        palette.Classes.Add(new VlmLabelClass
        {
            Id = 1,
            Name = "目標",
            Color = TagColorPalette.Colors[2],
            Visible = true,
            Enabled = true,
            Prompt = "影像中需要檢測的目標物件"
        });
        palette.DefaultLabelId = 1;
        palette.SelectedLabelId = 1;
        return palette;
    }

    public static void Normalize(VlmPalette palette)
    {
        ArgumentNullException.ThrowIfNull(palette);
        palette.Classes ??= [];
        palette.DrawingColor = DetectionPaletteService.NormalizeColor(palette.DrawingColor, "#FFFFFF");
        palette.StrokeWidth = Math.Clamp(palette.StrokeWidth <= 0 ? 2 : palette.StrokeWidth, 1, 16);
        var usedIds = new HashSet<byte>();
        var usedColors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleaned = new List<VlmLabelClass>();
        foreach (var item in palette.Classes)
        {
            if (item.Id < 1 || !usedIds.Add(item.Id))
                continue;
            item.Name = string.IsNullOrWhiteSpace(item.Name) ? $"類別{item.Id}" : item.Name.Trim();
            item.Prompt = item.Prompt?.Trim() ?? "";
            item.Color = DetectionPaletteService.NormalizeColor(item.Color, TagColorPalette.Colors[(item.Id - 1) % TagColorPalette.Colors.Count]);
            if (!usedColors.Add(item.Color))
                throw new StudioException($"VLM 標籤顏色不可重複：{item.Color}");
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

    public static VlmLabelClass Add(VlmPalette palette, string name, string? color = null, string? prompt = null)
    {
        ArgumentNullException.ThrowIfNull(palette);
        palette.Classes ??= [];
        byte id = 1;
        var used = palette.Classes.Select(c => c.Id).ToHashSet();
        while (used.Contains(id) && id < 254)
            id++;
        var chosen = DetectionPaletteService.NormalizeColor(color ?? AllocateColor(palette), TagColorPalette.Colors[0]);
        if (palette.Classes.Any(c => string.Equals(c.Color, chosen, StringComparison.OrdinalIgnoreCase)))
            throw new StudioException($"VLM 標籤顏色不可重複：{chosen}");
        var item = new VlmLabelClass
        {
            Id = id,
            Name = string.IsNullOrWhiteSpace(name) ? $"類別{id}" : name.Trim(),
            Color = chosen,
            Visible = true,
            Enabled = true,
            Prompt = prompt?.Trim() ?? ""
        };
        palette.Classes.Add(item);
        palette.SelectedLabelId = id;
        return item;
    }

    public static void SetColor(VlmPalette palette, byte id, string color)
    {
        var item = palette.Classes.FirstOrDefault(c => c.Id == id)
                   ?? throw new StudioException("找不到指定 VLM 標籤。");
        var normalized = DetectionPaletteService.NormalizeColor(color, item.Color);
        if (palette.Classes.Any(c => c.Id != id && string.Equals(c.Color, normalized, StringComparison.OrdinalIgnoreCase)))
            throw new StudioException($"VLM 標籤顏色不可重複：{normalized}");
        item.Color = normalized;
    }

    public static void SetPrompt(VlmPalette palette, byte id, string prompt)
    {
        var item = palette.Classes.FirstOrDefault(c => c.Id == id)
                   ?? throw new StudioException("找不到指定 VLM 標籤。");
        item.Prompt = prompt?.Trim() ?? "";
    }

    public static string AllocateColor(VlmPalette palette)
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

    public static string NormalizeColor(string? color, string fallback) =>
        DetectionPaletteService.NormalizeColor(color, fallback);

    public static DetectionPalette ToDetectionPalette(VlmPalette palette)
    {
        var dest = new DetectionPalette
        {
            DrawingColor = palette.DrawingColor,
            StrokeWidth = palette.StrokeWidth,
            UseDefaultLabel = palette.UseDefaultLabel,
            DefaultLabelId = palette.DefaultLabelId,
            SelectedLabelId = palette.SelectedLabelId
        };
        foreach (var c in palette.Classes)
        {
            dest.Classes.Add(new DetectionLabelClass
            {
                Id = c.Id,
                Name = c.Name,
                Color = c.Color,
                Visible = c.Visible
            });
        }

        return dest;
    }
}
