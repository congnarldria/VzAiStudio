using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Gallery;

/// <summary>
/// 把目前篩選條件轉成繁體中文摘要，方便 UI 直接顯示。
/// </summary>
public static class GalleryFilterSummary
{
    public static string Describe(
        GalleryFilterExpression? expression,
        string? keyword,
        IReadOnlyDictionary<string, string>? tagNames = null)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(keyword))
            parts.Add($"關鍵字「{keyword.Trim()}」");

        if (expression is not null && !expression.IsEmpty)
            parts.Add(DescribeGroup(expression, tagNames, isRoot: true));

        return parts.Count == 0 ? "未套用篩選" : string.Join("；", parts);
    }

    private static string DescribeGroup(
        GalleryFilterExpression expression,
        IReadOnlyDictionary<string, string>? tagNames,
        bool isRoot)
    {
        var items = new List<string>();
        foreach (var clause in expression.Clauses)
            items.Add(DescribeClause(clause, tagNames));
        foreach (var group in expression.Groups)
        {
            if (!group.IsEmpty || group.Negate)
                items.Add(DescribeGroup(group, tagNames, isRoot: false));
        }

        if (items.Count == 0)
            return expression.Negate ? "非（空條件）" : "空條件";

        string joiner = expression.CombineMode == FilterCombineMode.Any ? " 或 " : " 且 ";
        string body = items.Count == 1 ? items[0] : string.Join(joiner, items);
        if (!isRoot || items.Count > 1)
            body = $"（{body}）";
        return expression.Negate ? $"非{body}" : body;
    }

    private static string DescribeClause(GalleryFilterClause clause, IReadOnlyDictionary<string, string>? tagNames)
    {
        string body = clause.Field switch
        {
            GalleryFilterField.Keyword => $"關鍵字「{clause.Keyword?.Trim()}」",
            GalleryFilterField.ImageTag => DescribeTags(clause, tagNames),
            GalleryFilterField.Judgment => $"判定為{FormatJudgment(clause.Judgment)}",
            GalleryFilterField.FileStatus => clause.FileStatus == FileStatusFilter.Missing ? "檔案缺檔" : "檔案正常",
            GalleryFilterField.Width => $"寬度{FormatIntRange(clause.MinInt, clause.MaxInt)}",
            GalleryFilterField.Height => $"高度{FormatIntRange(clause.MinInt, clause.MaxInt)}",
            GalleryFilterField.FileSize => $"檔案大小{FormatLongRange(clause.MinLong, clause.MaxLong)}",
            GalleryFilterField.ImportedDate => $"匯入日期{FormatDateRange(clause.MinDate, clause.MaxDate)}",
            _ => "未知條件"
        };
        return clause.Negate ? $"非（{body}）" : body;
    }

    private static string DescribeTags(GalleryFilterClause clause, IReadOnlyDictionary<string, string>? tagNames)
    {
        if (clause.TagMatchMode == ImageTagMatchMode.HasNone)
            return "無任何圖像 Tag";

        var names = clause.TagIds.Select(id =>
            tagNames is not null && tagNames.TryGetValue(id, out var name) ? name : id);
        string joined = string.Join("、", names);
        return clause.TagMatchMode switch
        {
            ImageTagMatchMode.ContainsAll => $"圖像 Tag 包含全部：{joined}",
            ImageTagMatchMode.NotContains => $"圖像 Tag 不包含：{joined}",
            _ => $"圖像 Tag 包含任一：{joined}"
        };
    }

    public static string FormatJudgment(JudgmentStatus? status) => status switch
    {
        JudgmentStatus.Ok => "OK",
        JudgmentStatus.Ng => "NG",
        _ => "未判定"
    };

    private static string FormatIntRange(int? min, int? max)
    {
        if (min is null && max is null) return "不限";
        if (min is not null && max is not null) return $" {min}～{max}";
        if (min is not null) return $" ≥ {min}";
        return $" ≤ {max}";
    }

    private static string FormatLongRange(long? min, long? max)
    {
        if (min is null && max is null) return "不限";
        if (min is not null && max is not null)
            return $" {FileSizeFormatter.Format(min.Value)}～{FileSizeFormatter.Format(max.Value)}";
        if (min is not null) return $" ≥ {FileSizeFormatter.Format(min.Value)}";
        return $" ≤ {FileSizeFormatter.Format(max!.Value)}";
    }

    private static string FormatDateRange(DateTimeOffset? min, DateTimeOffset? max)
    {
        if (min is null && max is null) return "不限";
        string Format(DateTimeOffset value) => value.ToLocalTime().ToString("yyyy-MM-dd");
        if (min is not null && max is not null) return $" {Format(min.Value)}～{Format(max.Value)}";
        if (min is not null) return $" 自 {Format(min.Value)}";
        return $" 至 {Format(max!.Value)}";
    }
}
