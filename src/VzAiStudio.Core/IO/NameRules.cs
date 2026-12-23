using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Format;

namespace VzAiStudio.Core.IO;

/// <summary>
/// 工作區、專案、版本與檔名的命名規則。
/// </summary>
public static class NameRules
{
    // 同時套用 Windows 非法字元，確保 Linux 建立的名稱之後仍能在本機 Windows 開啟。
    private static readonly char[] PortableInvalidFileNameChars =
    {
        '<', '>', ':', '"', '/', '\\', '|', '?', '*',
        '\0', '\u0001', '\u0002', '\u0003', '\u0004', '\u0005', '\u0006', '\u0007',
        '\u0008', '\u0009', '\u000A', '\u000B', '\u000C', '\u000D', '\u000E', '\u000F',
        '\u0010', '\u0011', '\u0012', '\u0013', '\u0014', '\u0015', '\u0016', '\u0017',
        '\u0018', '\u0019', '\u001A', '\u001B', '\u001C', '\u001D', '\u001E', '\u001F'
    };

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>
    /// 驗證顯示名稱或資料夾名稱。通過後回傳去除前後空白的名稱。
    /// </summary>
    public static string ValidateDisplayName(string? name, string roleName)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new StudioException($"{roleName}名稱不可為空白。");

        var trimmed = name.Trim();
        if (trimmed.Length > StudioFormat.MaxNameLength)
            throw new StudioException($"{roleName}名稱不可超過 {StudioFormat.MaxNameLength} 個字元。");

        if (trimmed is "." or "..")
            throw new StudioException($"{roleName}名稱不可為「.」或「..」。");

        if (trimmed.EndsWith('.') || trimmed.EndsWith(' '))
            throw new StudioException($"{roleName}名稱不可用句點或空白結尾。");

        ValidatePathSegment(trimmed, roleName);
        return trimmed;
    }

    /// <summary>
    /// 驗證單一資料夾或檔名片段。
    /// </summary>
    public static void ValidatePathSegment(string segment, string roleName)
    {
        if (string.IsNullOrWhiteSpace(segment))
            throw new StudioException($"{roleName}含有空白片段。");

        if (segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            segment.IndexOfAny(PortableInvalidFileNameChars) >= 0)
            throw new StudioException($"{roleName}含有非法字元：{segment}");

        var stem = Path.GetFileNameWithoutExtension(segment);
        if (ReservedWindowsNames.Contains(stem) || ReservedWindowsNames.Contains(segment))
            throw new StudioException($"{roleName}使用了系統保留名稱：{segment}");
    }

    /// <summary>
    /// 由顯示名稱產生可用的資料夾名稱。
    /// </summary>
    public static string ToFolderName(string displayName)
    {
        var valid = ValidateDisplayName(displayName, "資料夾");
        var chars = valid.Select(ch => IsInvalidFileNameChar(ch) ? '_' : ch).ToArray();
        var folder = new string(chars).Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(folder))
            throw new StudioException("無法由名稱產生有效的資料夾名稱。");
        return folder;
    }

    /// <summary>
    /// 清理匯入檔名，移除路徑資訊並替換非法字元。
    /// </summary>
    public static string SanitizeFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            throw new StudioException("匯入檔名不可為空白。");

        var name = Path.GetFileName(fileName.Trim());
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..")
            throw new StudioException($"匯入檔名無效：{fileName}");

        var chars = name.Select(ch => IsInvalidFileNameChar(ch) ? '_' : ch).ToArray();
        var sanitized = new string(chars).Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(sanitized))
            throw new StudioException($"匯入檔名無效：{fileName}");

        ValidatePathSegment(sanitized, "匯入檔名");
        return sanitized;
    }

    /// <summary>
    /// 在名稱衝突時產生 name_2、name_3… 的新檔名。
    /// </summary>
    public static string AllocateUniqueFileName(string desiredFileName, ISet<string> existingNames)
    {
        var sanitized = SanitizeFileName(desiredFileName);
        if (!existingNames.Contains(sanitized))
            return sanitized;

        var stem = Path.GetFileNameWithoutExtension(sanitized);
        var ext = Path.GetExtension(sanitized);
        for (int i = 2; i < 10000; i++)
        {
            var candidate = $"{stem}_{i}{ext}";
            if (!existingNames.Contains(candidate))
                return candidate;
        }

        throw new StudioException($"無法為「{desiredFileName}」配置不重複的檔名。");
    }

    private static bool IsInvalidFileNameChar(char ch) =>
        Path.GetInvalidFileNameChars().Contains(ch) || PortableInvalidFileNameChars.Contains(ch);
}
