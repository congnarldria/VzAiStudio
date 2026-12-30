using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.ExternalLabeling;

/// <summary>外部標註交換用的路徑處理：中英文、Windows 分隔符號都轉成安全的本機路徑。</summary>
public static class ExternalLabelingPaths
{
    /// <summary>把使用者或 JSON 內的路徑正規化。空白會丟出繁中錯誤。</summary>
    public static string Normalize(string path, string roleName)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new StudioException($"{roleName}路徑不可為空白。");

        var trimmed = path.Trim().Trim('"');
        // JSON 或 Windows 工具常寫入反斜線；在 Linux 上也要能對到同一檔名。
        trimmed = trimmed.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new StudioException($"{roleName}路徑無效：{path}", ex);
        }
    }

    /// <summary>從 imagePath／ISAT name 取出檔名，忽略目錄與不同作業系統的分隔符號。</summary>
    public static string FileNameOf(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
            return "";
        var normalized = imagePath.Trim().Replace('\\', '/');
        int slash = normalized.LastIndexOf('/');
        return slash >= 0 ? normalized[(slash + 1)..] : normalized;
    }

    /// <summary>不含副檔名的主檔名，供 JSON 與影像配對。</summary>
    public static string StemOf(string? fileName)
    {
        var name = FileNameOf(fileName);
        return string.IsNullOrEmpty(name) ? "" : Path.GetFileNameWithoutExtension(name);
    }

    /// <summary>確認候選路徑落在根目錄內，避免 JSON 內的相對路徑跳出交換資料夾。</summary>
    public static string ResolveInside(string root, string relative, string roleName)
    {
        var rootFull = Normalize(root, "根目錄");
        var combined = Path.GetFullPath(Path.Combine(rootFull, relative.Replace('\\', Path.DirectorySeparatorChar)));
        var prefix = rootFull.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!combined.StartsWith(prefix, comparison) && !string.Equals(combined, rootFull, comparison))
            throw new StudioException($"{roleName}超出允許的資料夾：{relative}");
        return combined;
    }
}
