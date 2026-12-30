using System.Text.RegularExpressions;

namespace VzAiStudio.Core.Imaging.Sources;

/// <summary>解析本機路徑、內網 UNC、https（含預先簽名網址）與雲端掛載磁碟代號。</summary>
public static class ImageAddressParser
{
    private static readonly Regex UncRegex = new(
        @"^\\\\[^\\/:*?""<>|\r\n]+\\[^\\/:*?""<>|\r\n]+",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static bool TryParse(string? address, out ImageAddress parsed, out string error)
    {
        parsed = default;
        error = "";
        if (string.IsNullOrWhiteSpace(address))
        {
            error = "影像位址不可空白。";
            return false;
        }

        var text = address.Trim();
        if (text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                error = "無法解析雲端影像網址：" + text;
                return false;
            }

            parsed = new ImageAddress(text, ImageAddressKind.Https, FileNameFromUri(uri));
            return true;
        }

        if (text.StartsWith(@"\\", StringComparison.Ordinal) || text.StartsWith("//", StringComparison.Ordinal))
        {
            var unc = text.Replace('/', '\\');
            if (!UncRegex.IsMatch(unc))
            {
                error = "內網 UNC 格式不正確，應為 \\\\主機\\分享\\路徑。";
                return false;
            }

            parsed = new ImageAddress(unc, ImageAddressKind.Unc, Path.GetFileName(unc));
            return true;
        }

        try
        {
            var full = Path.GetFullPath(text);
            var kind = IsMountedDrive(full) ? ImageAddressKind.MountedDrive : ImageAddressKind.LocalPath;
            parsed = new ImageAddress(full, kind, Path.GetFileName(full));
            return true;
        }
        catch (Exception ex)
        {
            error = "無法解析本機影像路徑：" + ex.Message;
            return false;
        }
    }

    public static ImageAddress Parse(string address)
    {
        if (!TryParse(address, out var parsed, out var error))
            throw new InvalidOperationException(error);
        return parsed;
    }

    /// <summary>雲端同步碟掛成磁碟代號（例如 Z:\）時，視為本機路徑讀取，不走網路下載。</summary>
    public static bool IsMountedDrive(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || fullPath.Length < 2 || fullPath[1] != ':')
            return false;
        try
        {
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrWhiteSpace(root))
                return false;
            var drive = new DriveInfo(root);
            return drive.DriveType is DriveType.Network or DriveType.Removable;
        }
        catch
        {
            return false;
        }
    }

    public static string FileNameFromUri(Uri uri)
    {
        var name = Path.GetFileName(uri.AbsolutePath);
        if (string.IsNullOrWhiteSpace(name))
            name = "cloud-image.png";
        try
        {
            return Uri.UnescapeDataString(name);
        }
        catch
        {
            return name;
        }
    }
}

/// <summary>已解析的影像位址。</summary>
public readonly record struct ImageAddress(string Value, ImageAddressKind Kind, string FileName);
