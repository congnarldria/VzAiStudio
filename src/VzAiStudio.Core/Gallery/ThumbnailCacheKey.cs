using System.Security.Cryptography;
using System.Text;

namespace VzAiStudio.Core.Gallery;

/// <summary>
/// 磁碟縮圖快取鍵：完整路徑＋修改時間＋檔案大小＋解碼寬度。
/// 來源檔被覆蓋或重新匯出後，舊縮圖會自動失效。
/// </summary>
public readonly record struct ThumbnailCacheKey(
    string NormalizedPath,
    long LastWriteUtcTicks,
    long FileSizeBytes,
    int DecodePixelWidth)
{
    public static ThumbnailCacheKey FromFile(string filePath, int decodePixelWidth)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (decodePixelWidth <= 0)
            throw new ArgumentOutOfRangeException(nameof(decodePixelWidth), "解碼寬度必須大於 0。");

        var full = NormalizePath(filePath);
        var info = new FileInfo(full);
        if (!info.Exists)
            throw new FileNotFoundException("找不到要建立縮圖快取鍵的影像。", full);

        return new ThumbnailCacheKey(
            full,
            info.LastWriteTimeUtc.Ticks,
            info.Length,
            decodePixelWidth);
    }

    /// <summary>以路徑、時間、大小建立鍵，不讀取磁碟。測試與已知中繼資料時使用。</summary>
    public static ThumbnailCacheKey FromMetadata(
        string filePath,
        DateTime lastWriteUtc,
        long fileSizeBytes,
        int decodePixelWidth)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (decodePixelWidth <= 0)
            throw new ArgumentOutOfRangeException(nameof(decodePixelWidth), "解碼寬度必須大於 0。");
        if (fileSizeBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(fileSizeBytes), "檔案大小不可為負。");

        return new ThumbnailCacheKey(
            NormalizePath(filePath),
            lastWriteUtc.ToUniversalTime().Ticks,
            fileSizeBytes,
            decodePixelWidth);
    }

    /// <summary>
    /// 正規化路徑。Windows 不分大小寫，因此統一成大寫後再雜湊，避免同一檔因大小寫不同而重複快取。
    /// 含中文或空白的路徑也會先轉成完整路徑。
    /// </summary>
    public static string NormalizePath(string filePath)
    {
        var full = Path.GetFullPath(filePath.Trim());
        return OperatingSystem.IsWindows()
            ? full.ToUpperInvariant()
            : full;
    }

    /// <summary>穩定檔名，只含十六進位，可安全放在任何檔案系統。</summary>
    public string ToFileName()
    {
        var raw = $"{NormalizedPath}|{LastWriteUtcTicks}|{FileSizeBytes}|{DecodePixelWidth}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash) + ".vzth";
    }

    public bool MatchesSource(string filePath, DateTime lastWriteUtc, long fileSizeBytes, int decodePixelWidth)
    {
        var other = FromMetadata(filePath, lastWriteUtc, fileSizeBytes, decodePixelWidth);
        return Equals(other);
    }
}
