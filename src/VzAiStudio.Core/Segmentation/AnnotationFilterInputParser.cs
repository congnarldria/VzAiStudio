using System.Globalization;

namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 標注管理「標注篩選」的畫面輸入（全部以文字保存，空白代表不限制）。
/// 對應說明書的篩選項：類別、屬性、集合、位置（X／Y）、寬度、高度、角度、面積。
/// </summary>
public sealed class AnnotationFilterInput
{
    /// <summary>類別 ID（空白＝全部類別）。</summary>
    public string? ClassIdText { get; set; }

    /// <summary>類別屬性（全部屬性／NG 缺陷／OK／背景／重點學習區／不學習區／自訂屬性）。空白＝全部屬性。</summary>
    public string? ClassAttribute { get; set; }

    /// <summary>集合條件（全部／OK／NG／未標注／重點學習／不學習）。</summary>
    public AnnotationCollectionKind Collection { get; set; } = AnnotationCollectionKind.Any;

    public string? MinX { get; set; }
    public string? MaxX { get; set; }
    public string? MinY { get; set; }
    public string? MaxY { get; set; }
    public string? MinWidth { get; set; }
    public string? MaxWidth { get; set; }
    public string? MinHeight { get; set; }
    public string? MaxHeight { get; set; }
    public string? MinAngle { get; set; }
    public string? MaxAngle { get; set; }
    public string? MinArea { get; set; }
    public string? MaxArea { get; set; }

    /// <summary>是否有任何幾何範圍條件（位置、寬、高、角度、面積）。</summary>
    public bool HasRangeText =>
        !string.IsNullOrWhiteSpace(MinX) || !string.IsNullOrWhiteSpace(MaxX) ||
        !string.IsNullOrWhiteSpace(MinY) || !string.IsNullOrWhiteSpace(MaxY) ||
        !string.IsNullOrWhiteSpace(MinWidth) || !string.IsNullOrWhiteSpace(MaxWidth) ||
        !string.IsNullOrWhiteSpace(MinHeight) || !string.IsNullOrWhiteSpace(MaxHeight) ||
        !string.IsNullOrWhiteSpace(MinAngle) || !string.IsNullOrWhiteSpace(MaxAngle) ||
        !string.IsNullOrWhiteSpace(MinArea) || !string.IsNullOrWhiteSpace(MaxArea);
}

/// <summary>標注篩選輸入的解析結果。</summary>
public sealed class AnnotationFilterParseResult
{
    public bool Success { get; init; }

    /// <summary>繁體中文說明（成功時描述已套用的條件，失敗時說明哪一欄有誤）。</summary>
    public string Message { get; init; } = "";

    public AnnotationFilterCriteria Criteria { get; init; } = new();

    /// <summary>成功解析且實際生效的條件數量。</summary>
    public int ActiveConditionCount { get; init; }
}

/// <summary>
/// 把標注管理畫面輸入的文字解析成 <see cref="AnnotationFilterCriteria"/>。
/// 輸入錯誤時誠實回報繁中錯誤，不會默默忽略條件。
/// </summary>
public static class AnnotationFilterInputParser
{
    public static AnnotationFilterParseResult Parse(AnnotationFilterInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var criteria = new AnnotationFilterCriteria { Collection = input.Collection };
        var errors = new List<string>();
        int active = input.Collection == AnnotationCollectionKind.Any ? 0 : 1;

        // 類別屬性：空白或「全部屬性」代表不限制。
        if (!LabelClassAttributes.IsAll(input.ClassAttribute))
        {
            criteria.ClassAttribute = input.ClassAttribute!.Trim();
            active++;
        }

        // 類別 ID：必須是 1～255 的整數。
        if (!string.IsNullOrWhiteSpace(input.ClassIdText))
        {
            if (byte.TryParse(input.ClassIdText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var classId) && classId >= 1)
            {
                criteria.ClassId = classId;
                active++;
            }
            else
            {
                errors.Add($"類別 ID「{input.ClassIdText.Trim()}」不是有效的類別編號（需為 1～255 的整數）。");
            }
        }

        criteria.MinX = ParseNumber(input.MinX, "位置 X 最小", errors);
        criteria.MaxX = ParseNumber(input.MaxX, "位置 X 最大", errors);
        criteria.MinY = ParseNumber(input.MinY, "位置 Y 最小", errors);
        criteria.MaxY = ParseNumber(input.MaxY, "位置 Y 最大", errors);
        criteria.MinWidth = ParseNumber(input.MinWidth, "寬度最小", errors);
        criteria.MaxWidth = ParseNumber(input.MaxWidth, "寬度最大", errors);
        criteria.MinHeight = ParseNumber(input.MinHeight, "高度最小", errors);
        criteria.MaxHeight = ParseNumber(input.MaxHeight, "高度最大", errors);
        criteria.MinAngle = ParseNumber(input.MinAngle, "角度最小", errors);
        criteria.MaxAngle = ParseNumber(input.MaxAngle, "角度最大", errors);

        var minArea = ParseNumber(input.MinArea, "面積最小", errors);
        var maxArea = ParseNumber(input.MaxArea, "面積最大", errors);
        criteria.MinArea = ToArea(minArea, "面積最小", errors);
        criteria.MaxArea = ToArea(maxArea, "面積最大", errors);

        CheckOrder(criteria.MinX, criteria.MaxX, "位置 X", errors);
        CheckOrder(criteria.MinY, criteria.MaxY, "位置 Y", errors);
        CheckOrder(criteria.MinWidth, criteria.MaxWidth, "寬度", errors);
        CheckOrder(criteria.MinHeight, criteria.MaxHeight, "高度", errors);
        CheckOrder(criteria.MinAngle, criteria.MaxAngle, "角度", errors);
        CheckOrder(criteria.MinArea, criteria.MaxArea, "面積", errors);

        if (errors.Count > 0)
        {
            return new AnnotationFilterParseResult
            {
                Success = false,
                Message = "標注篩選條件有誤，未套用：" + string.Join("；", errors),
                Criteria = new AnnotationFilterCriteria()
            };
        }

        active += Count(criteria.MinX, criteria.MaxX) + Count(criteria.MinY, criteria.MaxY) +
                  Count(criteria.MinWidth, criteria.MaxWidth) + Count(criteria.MinHeight, criteria.MaxHeight) +
                  Count(criteria.MinAngle, criteria.MaxAngle) + Count(criteria.MinArea, criteria.MaxArea);

        return new AnnotationFilterParseResult
        {
            Success = true,
            ActiveConditionCount = active,
            Criteria = criteria,
            Message = active == 0 ? "未設定篩選條件，顯示全部標注。" : $"已套用 {active} 項標注篩選條件。"
        };
    }

    private static double? ParseNumber(string? text, string fieldName, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var trimmed = text.Trim();
        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
            !double.IsNaN(value) && !double.IsInfinity(value))
            return value;

        // 允許全形輸入法常見的全形數字與小數點。
        var normalized = NormalizeFullWidth(trimmed);
        if (double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
            !double.IsNaN(value) && !double.IsInfinity(value))
            return value;

        errors.Add($"{fieldName}「{trimmed}」不是有效數字。");
        return null;
    }

    private static string NormalizeFullWidth(string text)
    {
        var chars = text.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (chars[i] >= '０' && chars[i] <= '９')
                chars[i] = (char)(chars[i] - '０' + '0');
            else if (chars[i] == '．')
                chars[i] = '.';
            else if (chars[i] == '－' || chars[i] == '−')
                chars[i] = '-';
        }

        return new string(chars);
    }

    private static int? ToArea(double? value, string fieldName, List<string> errors)
    {
        if (value is null)
            return null;
        if (value.Value < 0 || value.Value > int.MaxValue || Math.Abs(value.Value - Math.Round(value.Value)) > 1e-9)
        {
            errors.Add($"{fieldName}「{value.Value.ToString(CultureInfo.InvariantCulture)}」需為 0 以上的整數像素數。");
            return null;
        }

        return (int)Math.Round(value.Value);
    }

    private static void CheckOrder(double? min, double? max, string fieldName, List<string> errors)
    {
        if (min is not null && max is not null && min.Value > max.Value)
            errors.Add($"{fieldName}最小值 {min.Value.ToString(CultureInfo.InvariantCulture)} 大於最大值 {max.Value.ToString(CultureInfo.InvariantCulture)}。");
    }

    private static int Count(double? min, double? max) => (min is null ? 0 : 1) + (max is null ? 0 : 1);
}
