using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Gallery;

/// <summary>
/// 篩選條件欄位。
/// </summary>
public enum GalleryFilterField
{
    Keyword = 0,
    ImageTag = 1,
    Judgment = 2,
    FileStatus = 3,
    Width = 4,
    Height = 5,
    FileSize = 6,
    ImportedDate = 7
}

/// <summary>
/// 圖像 Tag 比對方式。
/// </summary>
public enum ImageTagMatchMode
{
    /// <summary>包含任一指定 Tag。</summary>
    ContainsAny = 0,

    /// <summary>包含全部指定 Tag。</summary>
    ContainsAll = 1,

    /// <summary>不包含任一指定 Tag。</summary>
    NotContains = 2,

    /// <summary>沒有任何圖像 Tag。</summary>
    HasNone = 3
}

/// <summary>
/// 檔案狀態篩選。
/// </summary>
public enum FileStatusFilter
{
    Normal = 0,
    Missing = 1
}

/// <summary>
/// 群組內條件的連接方式。All＝且（AND），Any＝或（OR）。
/// </summary>
public enum FilterCombineMode
{
    All = 0,
    Any = 1
}

/// <summary>
/// 單條篩選條件。Negate 表示對本條結果做「非（NOT）」。
/// </summary>
public sealed class GalleryFilterClause
{
    public GalleryFilterField Field { get; set; } = GalleryFilterField.Keyword;
    public bool Negate { get; set; }

    public string? Keyword { get; set; }
    public ImageTagMatchMode TagMatchMode { get; set; } = ImageTagMatchMode.ContainsAny;
    public List<string> TagIds { get; set; } = new();
    public JudgmentStatus? Judgment { get; set; }
    public FileStatusFilter? FileStatus { get; set; }
    public int? MinInt { get; set; }
    public int? MaxInt { get; set; }
    public long? MinLong { get; set; }
    public long? MaxLong { get; set; }
    public DateTimeOffset? MinDate { get; set; }
    public DateTimeOffset? MaxDate { get; set; }

    public GalleryFilterClause Clone() => new()
    {
        Field = Field,
        Negate = Negate,
        Keyword = Keyword,
        TagMatchMode = TagMatchMode,
        TagIds = TagIds.ToList(),
        Judgment = Judgment,
        FileStatus = FileStatus,
        MinInt = MinInt,
        MaxInt = MaxInt,
        MinLong = MinLong,
        MaxLong = MaxLong,
        MinDate = MinDate,
        MaxDate = MaxDate
    };
}

/// <summary>
/// 條件群組。先計算子條件與子群組，再依 CombineMode 合併，最後可對整組做 Negate。
/// 這樣就不必依賴隱含的運算優先序。
/// </summary>
public sealed class GalleryFilterExpression
{
    public FilterCombineMode CombineMode { get; set; } = FilterCombineMode.All;
    public bool Negate { get; set; }
    public List<GalleryFilterClause> Clauses { get; set; } = new();
    public List<GalleryFilterExpression> Groups { get; set; } = new();

    public bool IsEmpty =>
        Clauses.Count == 0 && Groups.All(g => g.IsEmpty);

    public GalleryFilterExpression Clone() => new()
    {
        CombineMode = CombineMode,
        Negate = Negate,
        Clauses = Clauses.Select(c => c.Clone()).ToList(),
        Groups = Groups.Select(g => g.Clone()).ToList()
    };
}

/// <summary>
/// 圖庫排序欄位。
/// </summary>
public enum GallerySortField
{
    /// <summary>預設序號（DisplayIndex／ID）。</summary>
    DisplayIndex = 0,

    /// <summary>檔名自然排序。</summary>
    FileName = 1,

    ImportedUtc = 2,
    FileSize = 3,

    /// <summary>解析度，以寬×高像素數比較。</summary>
    Resolution = 4,

    TagCount = 5,
    JudgmentStatus = 6
}

public enum GallerySortDirection
{
    Ascending = 0,
    Descending = 1
}

/// <summary>
/// 供篩選與排序使用的影像快照，不依賴 WPF。
/// </summary>
public sealed class GalleryImageSnapshot
{
    public required string Id { get; init; }
    public int DisplayIndex { get; init; }
    public required string FileName { get; init; }
    public string RelativePath { get; init; } = "";
    public string Notes { get; init; } = "";
    public IReadOnlyList<string> TagIds { get; init; } = Array.Empty<string>();
    public JudgmentStatus JudgmentStatus { get; init; } = JudgmentStatus.Unknown;
    public bool IsMissing { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public long FileSizeBytes { get; init; }
    public DateTimeOffset ImportedUtc { get; init; }

    public long PixelCount => (long)Math.Max(0, Width) * Math.Max(0, Height);

    public static GalleryImageSnapshot FromRecord(ProjectImageRecord record) => new()
    {
        Id = record.Id,
        DisplayIndex = record.DisplayIndex,
        FileName = record.FileName,
        RelativePath = record.RelativePath,
        Notes = record.Notes ?? "",
        TagIds = record.TagIds?.ToList() ?? [],
        JudgmentStatus = record.JudgmentStatus,
        IsMissing = record.IsMissing,
        Width = record.Width,
        Height = record.Height,
        FileSizeBytes = record.FileSizeBytes,
        ImportedUtc = record.ImportedUtc
    };
}
