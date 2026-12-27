namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 分割「類別屬性」的定義與解析。
/// 缺陷類別可設定「NG 缺陷」、「OK／背景」或自訂屬性；重點學習區與不學習區由所在圖層決定。
/// 舊專案 JSON 沒有屬性欄位時，預設視為「NG 缺陷」，不影響舊專案載入。
/// </summary>
public static class LabelClassAttributes
{
    /// <summary>篩選用：不限制屬性。</summary>
    public const string All = "全部屬性";

    /// <summary>缺陷類別的預設屬性。</summary>
    public const string NgDefect = "NG 缺陷";

    /// <summary>標成 OK／背景用途的類別屬性。</summary>
    public const string OkBackground = "OK／背景";

    /// <summary>重點學習區圖層的屬性（由圖層決定）。</summary>
    public const string FocusLearning = "重點學習區";

    /// <summary>不學習區圖層的屬性（由圖層決定）。</summary>
    public const string Ignore = "不學習區";

    /// <summary>類別屬性允許的最大字數。</summary>
    public const int MaxLength = 40;

    /// <summary>類別可直接選用的內建屬性。</summary>
    public static readonly IReadOnlyList<string> BuiltInChoices = [NgDefect, OkBackground];

    /// <summary>把類別上保存的屬性正規化；空白或 null（舊資料）回傳「NG 缺陷」。</summary>
    public static string NormalizeClassAttribute(string? value)
        => string.IsNullOrWhiteSpace(value) ? NgDefect : value.Trim();

    /// <summary>取得連通區域實際用於篩選與顯示的類別屬性。</summary>
    public static string Resolve(AnnotationComponentInfo item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Layer == AnnotationLayerType.FocusLearning)
            return FocusLearning;
        if (item.Layer == AnnotationLayerType.Ignore)
            return Ignore;
        return NormalizeClassAttribute(item.ClassAttribute);
    }

    /// <summary>篩選條件是否代表「全部屬性」。</summary>
    public static bool IsAll(string? filter)
        => string.IsNullOrWhiteSpace(filter) || string.Equals(filter.Trim(), All, StringComparison.Ordinal);

    /// <summary>連通區域是否符合屬性篩選條件。</summary>
    public static bool Matches(AnnotationComponentInfo item, string? filter)
        => IsAll(filter) || string.Equals(Resolve(item), filter!.Trim(), StringComparison.Ordinal);

    /// <summary>驗證使用者要寫入缺陷類別的屬性；空白視為預設「NG 缺陷」。</summary>
    public static string ValidateAssignable(string? value)
    {
        var normalized = NormalizeClassAttribute(value);
        if (normalized.Length > MaxLength)
            throw new Exceptions.StudioException($"類別屬性過長，請控制在 {MaxLength} 個字以內。");
        if (normalized is All or FocusLearning or Ignore)
            throw new Exceptions.StudioException($"「{normalized}」是系統保留的屬性名稱，不能指定給缺陷類別。");
        return normalized;
    }

    /// <summary>設定缺陷類別的屬性，回傳正規化後的屬性名稱。</summary>
    public static string SetClassAttribute(LabelPalette palette, byte id, string? attribute)
    {
        ArgumentNullException.ThrowIfNull(palette);
        var label = LabelPaletteService.Require(palette, id);
        label.Attribute = ValidateAssignable(attribute);
        return label.Attribute;
    }

    /// <summary>屬性篩選下拉可用的名稱：全部屬性、內建屬性、圖層屬性，以及調色盤中實際存在的自訂屬性。</summary>
    public static List<string> BuildFilterChoices(LabelPalette? palette)
    {
        var list = new List<string> { All, NgDefect, OkBackground, FocusLearning, Ignore };
        if (palette is null)
            return list;
        foreach (var cls in palette.Classes)
        {
            var attr = NormalizeClassAttribute(cls.Attribute);
            if (!list.Contains(attr, StringComparer.Ordinal))
                list.Add(attr);
        }

        return list;
    }

    /// <summary>類別屬性編輯下拉可用的名稱：內建屬性加上調色盤中已使用的自訂屬性。</summary>
    public static List<string> BuildAssignableChoices(LabelPalette? palette)
    {
        var list = new List<string>(BuiltInChoices);
        if (palette is null)
            return list;
        foreach (var cls in palette.Classes)
        {
            var attr = NormalizeClassAttribute(cls.Attribute);
            if (!list.Contains(attr, StringComparer.Ordinal) && attr is not (All or FocusLearning or Ignore))
                list.Add(attr);
        }

        return list;
    }
}
