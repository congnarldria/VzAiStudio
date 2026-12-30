using System.Globalization;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 分割標籤 CRUD 與唯一顏色驗證。已被其他類別使用的顏色會被拒絕。
/// </summary>
public static class LabelPaletteService
{
    /// <summary>
    /// 新建缺陷類別的預設綠色。在深色底圖上對比約 8:1，比舊預設紅色亮；
    /// 比純綠柔和，長時間看不刺眼，而且和綠色的「智能增加筆」筆跡（#00E676）能區分。
    /// </summary>
    public const string DefaultDefectColor = "#2ECC71";

    /// <summary>舊版的預設缺陷紅色，開啟舊工程時只遷移這一個顏色。</summary>
    public const string LegacyDefaultDefectColor = "#E74C3C";

    /// <summary>目前的配色版本。低於此版本的調色盤會做一次舊預設色遷移。</summary>
    public const int CurrentColorSchemeVersion = 1;

    /// <summary>自動配色順序：先給預設綠色，其餘沿用原本順序（避開與預設綠太接近的 #58D68D）。</summary>
    public static readonly IReadOnlyList<string> DefaultColors =
    [
        DefaultDefectColor,
        .. TagColorPalette.Colors.Where(c => c != DefaultDefectColor && c != "#58D68D"),
        "#58D68D"
    ];

    /// <summary>內嵌調色盤提供的 12 種常用色。</summary>
    public static readonly IReadOnlyList<string> CommonColors =
    [
        DefaultDefectColor, "#00E676", "#A3E635", "#00D8FF", "#3B9EFF", "#9B59B6",
        "#FF40FF", "#FF6B9D", "#E74C3C", "#FF8C00", "#F1C40F", "#FFFFFF"
    ];

    /// <summary>
    /// 一次性遷移：仍使用舊預設紅色 #E74C3C 的類別改成綠色，使用者自訂的其他顏色不動。
    /// 若綠色已被別的類別占用，改用另一個綠色。遷移後記下版本，之後使用者刻意選回紅色不會再被改掉。
    /// </summary>
    /// <returns>是否有類別的顏色被改變。</returns>
    public static bool MigrateLegacyColors(LabelPalette palette)
    {
        ArgumentNullException.ThrowIfNull(palette);
        if (palette.ColorSchemeVersion >= CurrentColorSchemeVersion)
            return false;
        palette.ColorSchemeVersion = CurrentColorSchemeVersion;
        palette.Classes ??= [];

        bool changed = false;
        var used = new HashSet<string>(palette.Classes.Select(c => NormalizeColorOrDefault(c.Color, "")), StringComparer.OrdinalIgnoreCase);
        foreach (var item in palette.Classes)
        {
            if (!string.Equals(NormalizeColorOrDefault(item.Color, ""), LegacyDefaultDefectColor, StringComparison.OrdinalIgnoreCase))
                continue;
            string[] greens = [DefaultDefectColor, "#00C853", "#00E676", "#58D68D", "#A3E635"];
            item.Color = greens.FirstOrDefault(g => !used.Contains(g)) ?? AllocateColor(used);
            used.Add(item.Color);
            changed = true;
        }
        return changed;
    }

    /// <summary>下一個新增類別會自動分配到的顏色。</summary>
    public static string SuggestColor(LabelPalette palette) =>
        AllocateColor((palette.Classes ?? []).Select(c => c.Color));

    public static LabelPalette CreateDefault()
    {
        var palette = new LabelPalette { ColorSchemeVersion = CurrentColorSchemeVersion };
        palette.Classes.Add(new LabelClass
        {
            Id = 1,
            Name = "缺陷",
            Color = DefaultDefectColor,
            Visible = true
        });
        palette.DefaultLabelId = 1;
        palette.SelectedLabelId = 1;
        palette.UseDefaultLabel = true;
        palette.DrawingColor = "#FFFFFF";
        return palette;
    }

    public static void Normalize(LabelPalette palette)
    {
        ArgumentNullException.ThrowIfNull(palette);
        palette.Classes ??= [];
        palette.DrawingColor = NormalizeColorOrDefault(palette.DrawingColor, "#FFFFFF");
        var usedIds = new HashSet<byte>();
        var usedColors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleaned = new List<LabelClass>();
        foreach (var item in palette.Classes)
        {
            if (item.Id < MaskLimits.MinClassId || item.Id > MaskLimits.MaxClassId)
                continue;
            if (!usedIds.Add(item.Id))
                continue;
            item.Name = string.IsNullOrWhiteSpace(item.Name) ? $"類別{item.Id}" : item.Name.Trim();
            // 舊專案沒有類別屬性（或屬性為空白）時，補上預設「NG 缺陷」。
            item.Attribute = LabelClassAttributes.NormalizeClassAttribute(item.Attribute);
            item.Color = NormalizeColorOrDefault(item.Color, DefaultColors[(item.Id - 1) % DefaultColors.Count]);
            if (!usedColors.Add(item.Color))
            {
                item.Color = AllocateColor(usedColors);
                usedColors.Add(item.Color);
            }

            cleaned.Add(item);
        }

        palette.Classes = cleaned;
        // 鎖定的類別已被刪除時自動解除鎖定，避免畫筆寫入不存在的類別。
        if (palette.LockedLabelId is byte lockedId && cleaned.All(c => c.Id != lockedId))
            palette.LockedLabelId = null;
        if (palette.Classes.Count == 0)
        {
            var fallback = CreateDefault();
            palette.Classes = fallback.Classes;
        }

        if (palette.Classes.All(c => c.Id != palette.DefaultLabelId))
            palette.DefaultLabelId = palette.Classes[0].Id;
        if (palette.Classes.All(c => c.Id != palette.SelectedLabelId))
            palette.SelectedLabelId = palette.DefaultLabelId;
    }

    public static LabelClass Add(LabelPalette palette, string name, string? color = null)
    {
        Normalize(palette);
        if (palette.Classes.Count >= MaskLimits.MaxClassId)
            throw new StudioException("缺陷類別數量已達上限 254。");

        byte id = 1;
        var used = palette.Classes.Select(c => c.Id).ToHashSet();
        while (used.Contains(id) && id < MaskLimits.MaxClassId)
            id++;
        if (used.Contains(id))
            throw new StudioException("無法配置新的類別識別碼。");

        var usedColors = palette.Classes.Select(c => c.Color);
        var assigned = string.IsNullOrWhiteSpace(color)
            ? AllocateColor(usedColors)
            : NormalizeColor(color);
        EnsureUniqueColor(palette, assigned, exceptId: null);

        var label = new LabelClass
        {
            Id = id,
            Name = ValidateName(name),
            Color = assigned,
            Visible = true
        };
        palette.Classes.Add(label);
        return label;
    }

    public static void Rename(LabelPalette palette, byte id, string name)
    {
        var label = Require(palette, id);
        label.Name = ValidateName(name);
    }

    public static void ChangeColor(LabelPalette palette, byte id, string color)
    {
        var label = Require(palette, id);
        var normalized = NormalizeColor(color);
        EnsureUniqueColor(palette, normalized, exceptId: id);
        label.Color = normalized;
    }

    public static void SetDrawingColor(LabelPalette palette, string color)
    {
        palette.DrawingColor = NormalizeColor(color);
    }

    public static LabelClass Require(LabelPalette palette, byte id)
    {
        var label = palette.Classes.FirstOrDefault(c => c.Id == id);
        if (label is null)
            throw new StudioException($"找不到缺陷類別 ID {id}。");
        return label;
    }

    public static byte ResolvePaintId(LabelPalette palette)
    {
        Normalize(palette);
        // 鎖定單一標籤優先於「使用預設標籤」與目前選取的類別。
        if (palette.LockedLabelId is byte locked && palette.Classes.Any(c => c.Id == locked))
            return locked;
        if (palette.UseDefaultLabel)
            return palette.DefaultLabelId;
        return palette.SelectedLabelId;
    }

    public static string NormalizeColor(string? color)
    {
        if (string.IsNullOrWhiteSpace(color))
            throw new StudioException("標籤顏色不可為空白。");
        var value = color.Trim();
        if (value.StartsWith('#'))
            value = value[1..];
        if (value.Length != 6 || !int.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
            throw new StudioException($"標籤顏色格式無效，請使用 #RRGGBB：{color}");
        return "#" + value.ToUpperInvariant();
    }

    public static void EnsureUniqueColor(LabelPalette palette, string color, byte? exceptId)
    {
        var normalized = NormalizeColor(color);
        foreach (var item in palette.Classes)
        {
            if (exceptId is not null && item.Id == exceptId.Value)
                continue;
            if (string.Equals(NormalizeColor(item.Color), normalized, StringComparison.OrdinalIgnoreCase))
                throw new StudioException($"顏色 {normalized} 已被類別「{item.Name}」使用，分割模組內顏色必須唯一。");
        }
    }

    public static bool IsColorAvailable(LabelPalette palette, string color, byte? exceptId = null)
    {
        try
        {
            EnsureUniqueColor(palette, color, exceptId);
            return true;
        }
        catch (StudioException)
        {
            return false;
        }
    }

    private static string AllocateColor(IEnumerable<string> usedColors)
    {
        var used = new HashSet<string>(usedColors.Select(c => NormalizeColorOrDefault(c, "#000000")), StringComparer.OrdinalIgnoreCase);
        foreach (var color in DefaultColors)
        {
            if (!used.Contains(color))
                return color;
        }

        for (int i = 1; i < 4096; i++)
        {
            int r = (i * 67) % 256;
            int g = (i * 131) % 256;
            int b = (i * 197) % 256;
            var hex = $"#{r:X2}{g:X2}{b:X2}";
            if (!used.Contains(hex))
                return hex;
        }

        throw new StudioException("可用顏色已耗盡，請先刪除未使用的類別。");
    }

    private static string ValidateName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new StudioException("標籤名稱不可為空白。");
        var trimmed = name.Trim();
        if (trimmed.Length > 80)
            throw new StudioException("標籤名稱過長。");
        return trimmed;
    }

    private static string NormalizeColorOrDefault(string? color, string fallback)
    {
        try { return NormalizeColor(color); }
        catch (StudioException) { return fallback; }
    }
}
