using VzAiStudio.Core.Gallery;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Tests;

public sealed class GalleryFilterSortTests
{
    [Fact]
    public void Filter_AndOrNot_AndKeywordAreDeterministic()
    {
        var images = SampleImages();
        var andExpr = new GalleryFilterExpression
        {
            CombineMode = FilterCombineMode.All,
            Clauses =
            {
                new GalleryFilterClause { Field = GalleryFilterField.FileStatus, FileStatus = FileStatusFilter.Normal },
                new GalleryFilterClause { Field = GalleryFilterField.Judgment, Judgment = JudgmentStatus.Unknown }
            }
        };
        Assert.Equal(3, GalleryFilterEngine.Filter(images, andExpr).Count);

        var orExpr = new GalleryFilterExpression
        {
            CombineMode = FilterCombineMode.Any,
            Clauses =
            {
                new GalleryFilterClause { Field = GalleryFilterField.Keyword, Keyword = "alpha" },
                new GalleryFilterClause { Field = GalleryFilterField.FileStatus, FileStatus = FileStatusFilter.Missing }
            }
        };
        Assert.Equal(2, GalleryFilterEngine.Filter(images, orExpr).Count);

        var notExpr = new GalleryFilterExpression
        {
            CombineMode = FilterCombineMode.All,
            Negate = true,
            Clauses =
            {
                new GalleryFilterClause { Field = GalleryFilterField.FileStatus, FileStatus = FileStatusFilter.Missing }
            }
        };
        Assert.Equal(3, GalleryFilterEngine.Filter(images, notExpr).Count);

        var clauseNot = new GalleryFilterExpression
        {
            Clauses =
            {
                new GalleryFilterClause
                {
                    Field = GalleryFilterField.Keyword,
                    Keyword = "note",
                    Negate = true
                }
            }
        };
        Assert.Equal(3, GalleryFilterEngine.Filter(images, clauseNot).Count);
    }

    [Fact]
    public void Filter_TagModesAndRanges()
    {
        var images = SampleImages();
        Assert.Single(GalleryFilterEngine.Filter(images, TagExpr(ImageTagMatchMode.ContainsAll, "t1", "t2")));
        Assert.Equal(2, GalleryFilterEngine.Filter(images, TagExpr(ImageTagMatchMode.ContainsAny, "t1")).Count);
        Assert.Equal(2, GalleryFilterEngine.Filter(images, TagExpr(ImageTagMatchMode.NotContains, "t1")).Count);
        Assert.Equal(2, GalleryFilterEngine.Filter(images, TagExpr(ImageTagMatchMode.HasNone)).Count);

        var size = new GalleryFilterExpression
        {
            Clauses =
            {
                new GalleryFilterClause { Field = GalleryFilterField.FileSize, MinLong = 20, MaxLong = 40 },
                new GalleryFilterClause { Field = GalleryFilterField.Width, MinInt = 100, MaxInt = 200 },
                new GalleryFilterClause
                {
                    Field = GalleryFilterField.ImportedDate,
                    MinDate = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero),
                    MaxDate = new DateTimeOffset(2026, 1, 3, 23, 59, 59, TimeSpan.Zero)
                }
            }
        };
        var matched = GalleryFilterEngine.Filter(images, size);
        Assert.Single(matched);
        Assert.Equal("beta.png", matched[0].FileName);
    }

    [Fact]
    public void Sort_NaturalFileNameAndStableSecondaryKey()
    {
        var images = new[]
        {
            Snap("b", 2, "img10.png", 10),
            Snap("a", 1, "img2.png", 10),
            Snap("c", 3, "img2.png", 10)
        };

        var byName = GallerySortEngine.Sort(images, GallerySortField.FileName, GallerySortDirection.Ascending);
        Assert.Equal(new[] { "img2.png", "img2.png", "img10.png" }, byName.Select(i => i.FileName));
        Assert.Equal(new[] { "a", "c", "b" }, byName.Select(i => i.Id));

        var bySizeDesc = GallerySortEngine.Sort(images, GallerySortField.FileSize, GallerySortDirection.Descending);
        Assert.Equal(new[] { "a", "b", "c" }, bySizeDesc.Select(i => i.Id));
    }

    [Fact]
    public void QueryState_ResetAndCountText()
    {
        var images = SampleImages();
        var state = new GalleryQueryState
        {
            Keyword = "alpha",
            SortField = GallerySortField.FileName,
            SortDirection = GallerySortDirection.Descending
        };
        var filtered = state.Query(images);
        Assert.Equal("顯示 1 / 共 4", filtered.CountText);
        Assert.Contains("關鍵字", filtered.FilterSummary);

        var reset = state.Reset(images);
        Assert.Equal("顯示 4 / 共 4", reset.CountText);
        Assert.Equal("未套用篩選", reset.FilterSummary);
        Assert.Equal(GallerySortField.DisplayIndex, state.SortField);
        Assert.Equal(GallerySortDirection.Ascending, state.SortDirection);
        Assert.Equal(new[] { 1, 2, 3, 4 }, reset.Visible.Select(i => i.DisplayIndex));
    }

    [Fact]
    public void NestedGroup_UsesExplicitCombineMode()
    {
        var images = SampleImages();
        var expr = new GalleryFilterExpression
        {
            CombineMode = FilterCombineMode.All,
            Clauses =
            {
                new GalleryFilterClause { Field = GalleryFilterField.FileStatus, FileStatus = FileStatusFilter.Normal }
            },
            Groups =
            {
                new GalleryFilterExpression
                {
                    CombineMode = FilterCombineMode.Any,
                    Clauses =
                    {
                        new GalleryFilterClause { Field = GalleryFilterField.Keyword, Keyword = "alpha" },
                        new GalleryFilterClause { Field = GalleryFilterField.Keyword, Keyword = "gamma" }
                    }
                }
            }
        };

        var matched = GalleryFilterEngine.Filter(images, expr);
        Assert.Equal(2, matched.Count);
        Assert.Contains(matched, i => i.FileName == "alpha.png");
        Assert.Contains(matched, i => i.FileName == "gamma.png");
    }

    private static GalleryFilterExpression TagExpr(ImageTagMatchMode mode, params string[] ids) => new()
    {
        Clauses =
        {
            new GalleryFilterClause
            {
                Field = GalleryFilterField.ImageTag,
                TagMatchMode = mode,
                TagIds = ids.ToList()
            }
        }
    };

    private static List<GalleryImageSnapshot> SampleImages() =>
    [
        Snap("1", 1, "alpha.png", 10, notes: "note-a", tags: ["t1"], width: 80, imported: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)),
        Snap("2", 2, "beta.png", 30, tags: ["t1", "t2"], width: 120, imported: new DateTimeOffset(2026, 1, 2, 8, 0, 0, TimeSpan.Zero)),
        Snap("3", 3, "gamma.png", 50, width: 300, imported: new DateTimeOffset(2026, 1, 4, 0, 0, 0, TimeSpan.Zero)),
        Snap("4", 4, "delta.png", 70, missing: true, width: 10, imported: new DateTimeOffset(2026, 1, 5, 0, 0, 0, TimeSpan.Zero))
    ];

    private static GalleryImageSnapshot Snap(
        string id,
        int index,
        string fileName,
        long size,
        string notes = "",
        string[]? tags = null,
        int width = 0,
        bool missing = false,
        DateTimeOffset? imported = null) => new()
    {
        Id = id,
        DisplayIndex = index,
        FileName = fileName,
        RelativePath = "images/" + fileName,
        Notes = notes,
        TagIds = tags ?? [],
        FileSizeBytes = size,
        Width = width,
        Height = width == 0 ? 0 : 10,
        IsMissing = missing,
        ImportedUtc = imported ?? DateTimeOffset.UnixEpoch
    };
}
