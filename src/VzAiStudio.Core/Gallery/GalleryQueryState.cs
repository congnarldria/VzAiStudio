using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Gallery;

/// <summary>
/// 不依賴 WPF 的圖庫查詢狀態：關鍵字、篩選、排序、重置與「顯示 X / 共 Y」。
/// </summary>
public sealed class GalleryQueryState
{
    public string Keyword { get; set; } = "";
    public GalleryFilterExpression Filter { get; set; } = new();
    public GallerySortField SortField { get; set; } = GallerySortField.DisplayIndex;
    public GallerySortDirection SortDirection { get; set; } = GallerySortDirection.Ascending;

    public GalleryQueryResult Query(
        IEnumerable<GalleryImageSnapshot> source,
        IReadOnlyDictionary<string, string>? tagNames = null)
    {
        var all = source.ToList();
        var effective = BuildEffectiveFilter();
        var filtered = GalleryFilterEngine.Filter(all, effective);
        var sorted = GallerySortEngine.Sort(filtered, SortField, SortDirection);
        return new GalleryQueryResult
        {
            Visible = sorted,
            VisibleCount = sorted.Count,
            TotalCount = all.Count,
            CountText = $"顯示 {sorted.Count} / 共 {all.Count}",
            FilterSummary = GalleryFilterSummary.Describe(Filter, Keyword, tagNames),
            SortSummary = GallerySortEngine.Describe(SortField, SortDirection)
        };
    }

    /// <summary>
    /// 一鍵重置：清空篩選與關鍵字，排序回到 ID 升冪。
    /// </summary>
    public GalleryQueryResult Reset(
        IEnumerable<GalleryImageSnapshot> source,
        IReadOnlyDictionary<string, string>? tagNames = null)
    {
        Keyword = "";
        Filter = new GalleryFilterExpression();
        SortField = GallerySortField.DisplayIndex;
        SortDirection = GallerySortDirection.Ascending;
        return Query(source, tagNames);
    }

    public GalleryFilterExpression BuildEffectiveFilter()
    {
        var root = Filter.Clone();
        if (!string.IsNullOrWhiteSpace(Keyword))
        {
            var keywordClause = new GalleryFilterClause
            {
                Field = GalleryFilterField.Keyword,
                Keyword = Keyword.Trim()
            };

            if (root.IsEmpty)
            {
                root.Clauses.Add(keywordClause);
            }
            else
            {
                // 關鍵字固定與既有條件以「且」連接，避免使用者以為關鍵字會變成「或」。
                root = new GalleryFilterExpression
                {
                    CombineMode = FilterCombineMode.All,
                    Clauses = { keywordClause },
                    Groups = { root }
                };
            }
        }

        return root;
    }
}

public sealed class GalleryQueryResult
{
    public required IReadOnlyList<GalleryImageSnapshot> Visible { get; init; }
    public int VisibleCount { get; init; }
    public int TotalCount { get; init; }
    public required string CountText { get; init; }
    public required string FilterSummary { get; init; }
    public required string SortSummary { get; init; }
}
