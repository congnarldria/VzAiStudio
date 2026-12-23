using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.IO;

/// <summary>
/// 路徑正規化與穿越防護。所有相對路徑都必須落在指定根目錄內。
/// </summary>
public static class PathGuard
{
    public static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// 將路徑轉成完整絕對路徑。空白或非法字元會丟出繁中錯誤。
    /// </summary>
    public static string NormalizeRoot(string path, string roleName)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new StudioException($"{roleName}路徑不可為空白。");

        try
        {
            return Path.GetFullPath(path.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new StudioException($"{roleName}路徑無效：{path}", ex);
        }
    }

    /// <summary>
    /// 判斷 candidate 是否位於 root 之內（含 root 本身）。
    /// </summary>
    public static bool IsInside(string root, string candidate)
    {
        var normalizedRoot = EnsureTrailingSeparator(NormalizeRoot(root, "根目錄"));
        var normalizedCandidate = NormalizeRoot(candidate, "目標");
        if (normalizedCandidate.Equals(normalizedRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), PathComparison))
            return true;
        return (normalizedCandidate + Path.DirectorySeparatorChar).StartsWith(normalizedRoot, PathComparison);
    }

    /// <summary>
    /// 將相對路徑解析到 root 內。拒絕絕對路徑、磁碟代號與 <c>..</c> 穿越。
    /// </summary>
    public static string ResolveInside(string root, string relativePath, string roleName = "相對路徑")
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new StudioException($"{roleName}不可為空白。");

        var trimmed = relativePath.Trim().Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);

        if (Path.IsPathRooted(trimmed))
            throw new StudioException($"{roleName}不可使用絕對路徑：{relativePath}");

        if (trimmed.Contains(':'))
            throw new StudioException($"{roleName}含有非法字元：{relativePath}");

        var segments = trimmed.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            throw new StudioException($"{roleName}不可為空白。");

        foreach (var segment in segments)
        {
            if (segment is "." or "..")
                throw new StudioException($"{roleName}不可包含「.」或「..」，以避免路徑穿越：{relativePath}");
            NameRules.ValidatePathSegment(segment, roleName);
        }

        var combined = Path.GetFullPath(Path.Combine(NormalizeRoot(root, "根目錄"), Path.Combine(segments)));
        if (!IsInside(root, combined))
            throw new StudioException($"{roleName}超出允許的根目錄範圍：{relativePath}");

        return combined;
    }

    public static void EnsureInside(string root, string candidate, string roleName = "目標路徑")
    {
        if (!IsInside(root, candidate))
            throw new StudioException($"{roleName}超出允許的根目錄範圍：{candidate}");
    }

    public static bool PathEquals(string left, string right)
    {
        try
        {
            return NormalizeRoot(left, "路徑").Equals(NormalizeRoot(right, "路徑"), PathComparison);
        }
        catch (StudioException)
        {
            return false;
        }
    }

    private static string EnsureTrailingSeparator(string path)
    {
        if (path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar))
            return path;
        return path + Path.DirectorySeparatorChar;
    }
}
