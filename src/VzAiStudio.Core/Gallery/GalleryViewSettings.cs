namespace VzAiStudio.Core.Gallery;

/// <summary>圖庫檢視模式與縮圖大小檔位。</summary>
public static class GalleryViewSettings
{
    public const string DetailMode = "詳細";
    public const string CompactMode = "小圖";

    public static readonly int[] ThumbnailDecodeWidths = [96, 128, 160, 192];

    /// <summary>分割標注工作區影像清單的縮圖模式名稱。</summary>
    public const string ThumbnailMode = "縮圖";

    public static string NormalizeMode(string? mode) =>
        string.Equals(mode, CompactMode, StringComparison.Ordinal) ||
        string.Equals(mode, ThumbnailMode, StringComparison.Ordinal)
            ? CompactMode
            : DetailMode;

    /// <summary>分割標注清單模式：只有明確選「詳細」才用文字清單，其餘一律縮圖。</summary>
    public static string NormalizeSegmentationListMode(string? mode) =>
        string.Equals(mode, DetailMode, StringComparison.Ordinal) ? DetailMode : ThumbnailMode;

    public static int NormalizeDecodeWidth(int width)
    {
        if (ThumbnailDecodeWidths.Contains(width))
            return width;
        return ThumbnailDecodeWidths.OrderBy(w => Math.Abs(w - width)).First();
    }

    public static string SizeLabel(int decodeWidth) => decodeWidth switch
    {
        96 => "小",
        128 => "中",
        160 => "大",
        192 => "特大",
        _ => decodeWidth + " px"
    };
}
