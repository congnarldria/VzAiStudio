using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Gallery;

/// <summary>
/// 圖庫篩選引擎。群組使用 All（且）／Any（或），單條與整組都可 Negate（非）。
/// </summary>
public static class GalleryFilterEngine
{
    public static bool Matches(GalleryImageSnapshot image, GalleryFilterExpression? expression)
    {
        if (expression is null || expression.IsEmpty)
            return true;
        return EvaluateGroup(image, expression);
    }

    public static IReadOnlyList<GalleryImageSnapshot> Filter(
        IEnumerable<GalleryImageSnapshot> images,
        GalleryFilterExpression? expression)
    {
        return images.Where(image => Matches(image, expression)).ToList();
    }

    public static bool EvaluateClause(GalleryImageSnapshot image, GalleryFilterClause clause)
    {
        bool matched = clause.Field switch
        {
            GalleryFilterField.Keyword => MatchKeyword(image, clause.Keyword),
            GalleryFilterField.ImageTag => MatchTags(image, clause),
            GalleryFilterField.Judgment => clause.Judgment is null || image.JudgmentStatus == clause.Judgment,
            GalleryFilterField.FileStatus => clause.FileStatus switch
            {
                FileStatusFilter.Missing => image.IsMissing,
                FileStatusFilter.Normal => !image.IsMissing,
                _ => true
            },
            GalleryFilterField.Width => InIntRange(image.Width, clause.MinInt, clause.MaxInt),
            GalleryFilterField.Height => InIntRange(image.Height, clause.MinInt, clause.MaxInt),
            GalleryFilterField.FileSize => InLongRange(image.FileSizeBytes, clause.MinLong, clause.MaxLong),
            GalleryFilterField.ImportedDate => InDateRange(image.ImportedUtc, clause.MinDate, clause.MaxDate),
            _ => true
        };

        return clause.Negate ? !matched : matched;
    }

    private static bool EvaluateGroup(GalleryImageSnapshot image, GalleryFilterExpression expression)
    {
        var results = new List<bool>();
        foreach (var clause in expression.Clauses)
            results.Add(EvaluateClause(image, clause));
        foreach (var group in expression.Groups)
        {
            if (!group.IsEmpty || group.Negate)
                results.Add(EvaluateGroup(image, group));
        }

        bool combined;
        if (results.Count == 0)
            combined = true;
        else if (expression.CombineMode == FilterCombineMode.Any)
            combined = results.Any(v => v);
        else
            combined = results.All(v => v);

        return expression.Negate ? !combined : combined;
    }

    private static bool MatchKeyword(GalleryImageSnapshot image, string? keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword))
            return true;

        var needle = keyword.Trim();
        return ContainsIgnoreCase(image.FileName, needle) ||
               ContainsIgnoreCase(image.RelativePath, needle) ||
               ContainsIgnoreCase(image.Notes, needle);
    }

    private static bool MatchTags(GalleryImageSnapshot image, GalleryFilterClause clause)
    {
        var imageTags = new HashSet<string>(image.TagIds, StringComparer.OrdinalIgnoreCase);
        var wanted = clause.TagIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return clause.TagMatchMode switch
        {
            ImageTagMatchMode.HasNone => imageTags.Count == 0,
            ImageTagMatchMode.ContainsAll => wanted.Count > 0 && wanted.All(imageTags.Contains),
            ImageTagMatchMode.NotContains => wanted.Count == 0 || wanted.All(id => !imageTags.Contains(id)),
            _ => wanted.Count == 0 || wanted.Any(imageTags.Contains)
        };
    }

    private static bool InIntRange(int value, int? min, int? max)
    {
        if (min is int lo && value < lo)
            return false;
        if (max is int hi && value > hi)
            return false;
        return true;
    }

    private static bool InLongRange(long value, long? min, long? max)
    {
        if (min is long lo && value < lo)
            return false;
        if (max is long hi && value > hi)
            return false;
        return true;
    }

    private static bool InDateRange(DateTimeOffset value, DateTimeOffset? min, DateTimeOffset? max)
    {
        if (min is DateTimeOffset lo && value < lo)
            return false;
        if (max is DateTimeOffset hi && value > hi)
            return false;
        return true;
    }

    private static bool ContainsIgnoreCase(string? haystack, string needle) =>
        !string.IsNullOrEmpty(haystack) &&
        haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
}
