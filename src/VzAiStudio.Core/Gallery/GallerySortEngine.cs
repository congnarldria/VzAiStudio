using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Gallery;

/// <summary>
/// 圖庫排序引擎。主鍵相同時依 DisplayIndex、再依 Id 做穩定次排序，避免同值閃跳。
/// 檔名採自然排序：img2 會排在 img10 前面。
/// </summary>
public static class GallerySortEngine
{
    public static IReadOnlyList<GalleryImageSnapshot> Sort(
        IEnumerable<GalleryImageSnapshot> images,
        GallerySortField field,
        GallerySortDirection direction)
    {
        var list = images.ToList();
        list.Sort((left, right) => Compare(left, right, field, direction));
        return list;
    }

    public static int Compare(
        GalleryImageSnapshot left,
        GalleryImageSnapshot right,
        GallerySortField field,
        GallerySortDirection direction)
    {
        int primary = field switch
        {
            GallerySortField.FileName => NaturalStringComparer.OrdinalIgnoreCase.Compare(left.FileName, right.FileName),
            GallerySortField.ImportedUtc => left.ImportedUtc.CompareTo(right.ImportedUtc),
            GallerySortField.FileSize => left.FileSizeBytes.CompareTo(right.FileSizeBytes),
            GallerySortField.Resolution => left.PixelCount.CompareTo(right.PixelCount),
            GallerySortField.TagCount => left.TagIds.Count.CompareTo(right.TagIds.Count),
            GallerySortField.JudgmentStatus => left.JudgmentStatus.CompareTo(right.JudgmentStatus),
            _ => left.DisplayIndex.CompareTo(right.DisplayIndex)
        };

        if (direction == GallerySortDirection.Descending)
            primary = -primary;
        if (primary != 0)
            return primary;

        int byIndex = left.DisplayIndex.CompareTo(right.DisplayIndex);
        if (byIndex != 0)
            return byIndex;

        return string.Compare(left.Id, right.Id, StringComparison.OrdinalIgnoreCase);
    }

    public static string Describe(GallerySortField field, GallerySortDirection direction)
    {
        string name = field switch
        {
            GallerySortField.FileName => "檔名（自然排序）",
            GallerySortField.ImportedUtc => "匯入時間",
            GallerySortField.FileSize => "檔案大小",
            GallerySortField.Resolution => "解析度（寬×高）",
            GallerySortField.TagCount => "Tag 數量",
            GallerySortField.JudgmentStatus => "判定狀態",
            _ => "預設序號（ID）"
        };
        string dir = direction == GallerySortDirection.Descending ? "降冪" : "升冪";
        return $"{name}／{dir}";
    }
}
