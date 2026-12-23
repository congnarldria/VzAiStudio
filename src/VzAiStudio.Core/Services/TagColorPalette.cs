using System.Globalization;
using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 深色介面可讀、彼此可區分的 Tag 色盤。新增時優先取尚未使用的顏色。
/// </summary>
public static class TagColorPalette
{
    public static readonly IReadOnlyList<string> Colors =
    [
        "#3B9EFF", "#2ECC71", "#E74C3C", "#F1C40F", "#9B59B6",
        "#1ABC9C", "#E67E22", "#FF6B9D", "#5DADE2", "#58D68D",
        "#F5B041", "#AF7AC5", "#48C9B0", "#EC7063", "#F4D03F",
        "#85C1E9"
    ];

    public static string Normalize(string? color)
    {
        if (string.IsNullOrWhiteSpace(color))
            throw new StudioException("Tag 顏色不可為空白。");

        var value = color.Trim();
        if (value.StartsWith('#'))
            value = value[1..];
        if (value.Length != 6 || !int.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
            throw new StudioException($"Tag 顏色格式無效，請使用 #RRGGBB：{color}");

        return "#" + value.ToUpperInvariant();
    }

    public static string NormalizeOrDefault(string? color)
    {
        try
        {
            return Normalize(color);
        }
        catch (StudioException)
        {
            return Colors[0];
        }
    }

    public static string Allocate(IEnumerable<string> usedColors)
    {
        var used = new HashSet<string>(
            usedColors.Select(NormalizeOrDefault),
            StringComparer.OrdinalIgnoreCase);

        foreach (var color in Colors)
        {
            if (!used.Contains(color))
                return color;
        }

        throw new StudioException("色盤顏色已用完，請先刪除未使用的 Tag 或改用既有顏色以外的自訂色。");
    }

    public static void EnsureUnique(string color, IEnumerable<string> usedColors, string? exceptColor = null)
    {
        var normalized = Normalize(color);
        foreach (var used in usedColors)
        {
            var other = NormalizeOrDefault(used);
            if (exceptColor is not null && string.Equals(other, NormalizeOrDefault(exceptColor), StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.Equals(other, normalized, StringComparison.OrdinalIgnoreCase))
                throw new StudioException($"Tag 顏色重複：{normalized}。請改用其他可區分的顏色。");
        }
    }
}
