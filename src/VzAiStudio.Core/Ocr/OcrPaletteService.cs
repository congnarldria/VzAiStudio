using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.Ocr;

public static class OcrPaletteService
{
    public static OcrPalette CreateDefault()
    {
        var palette = new OcrPalette();
        int id = 1;
        void AddRange(string chars, bool enabled)
        {
            foreach (var ch in chars)
            {
                palette.Classes.Add(new OcrLabelClass
                {
                    Id = (byte)id,
                    Name = ch.ToString(),
                    Character = ch.ToString(),
                    Color = UniqueColor(id),
                    Visible = true,
                    Enabled = enabled
                });
                id++;
            }
        }

        AddRange("0123456789", true);
        AddRange("ABCDEFGHIJKLMNOPQRSTUVWXYZ", true);
        AddRange("abcdefghijklmnopqrstuvwxyz", true);
        palette.DefaultLabelId = 1;
        palette.SelectedLabelId = 1;
        return palette;
    }

    public static void Normalize(OcrPalette palette)
    {
        palette.Classes ??= [];
        if (palette.Classes.Count == 0)
            palette.Classes = CreateDefault().Classes;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in palette.Classes)
        {
            if (string.IsNullOrWhiteSpace(c.Color) || !used.Add(c.Color))
                c.Color = UniqueColor(c.Id);
            used.Add(c.Color);
        }
    }

    public static string UniqueColor(int id)
    {
        int hue = (id * 37) % 360;
        return HsvToHex(hue, 0.65, 0.92);
    }

    private static string HsvToHex(int h, double s, double v)
    {
        double c = v * s;
        double x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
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

    public static void SetGroupEnabled(OcrPalette palette, bool upper, bool lower, bool digits)
    {
        palette.EnableUpper = upper;
        palette.EnableLower = lower;
        palette.EnableDigits = digits;
        foreach (var c in palette.Classes)
        {
            var ch = c.Character.FirstOrDefault();
            if (char.IsDigit(ch)) c.Enabled = digits;
            else if (char.IsUpper(ch)) c.Enabled = upper;
            else if (char.IsLower(ch)) c.Enabled = lower;
        }
    }

    public static List<OcrCharBox> FilterDisabled(OcrPalette palette, IEnumerable<OcrCharBox> boxes)
    {
        var enabled = palette.Classes.Where(c => c.Enabled).Select(c => c.Id).ToHashSet();
        return boxes.Where(b => enabled.Contains(b.ClassId)).Select(b => b.Clone()).ToList();
    }

    public static OcrLabelClass? FindByChar(OcrPalette palette, string text) =>
        palette.Classes.FirstOrDefault(c => string.Equals(c.Character, text, StringComparison.Ordinal) ||
                                            string.Equals(c.Name, text, StringComparison.Ordinal));
}
