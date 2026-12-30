using VzAiStudio.Core.Format;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.Imaging.Sources;

/// <summary>
/// 把清單紀錄解析成可讀的本機路徑。https 會落到雲端快取（非正本）。
/// 舊專案若仍有 images/ 複本且沒有 SourceAddress，則沿用相對路徑。
/// </summary>
public static class ImagePathResolver
{
    private static readonly object Gate = new();
    private static ImageSourceFactory? _factory;

    public static void Configure(ImageSourceFactory factory)
    {
        lock (Gate)
            _factory = factory;
    }

    public static ImageSourceFactory Factory
    {
        get
        {
            lock (Gate)
            {
                if (_factory is not null)
                    return _factory;
                var root = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "VzAiStudio",
                    "cloud-image-cache");
                _factory = new ImageSourceFactory(new CloudImageDiskCache(root));
                return _factory;
            }
        }
    }

    public static string ResolveReadablePath(string projectRoot, ProjectImageRecord image)
    {
        // 新專案以 SourceAddress 為準。舊清單沒有此欄時，優先讀仍存在的 images/ 複本，
        // 避免版本回退後誤讀後來被改過的原始來源。
        if (!string.IsNullOrWhiteSpace(image.SourceAddress) &&
            ImageAddressParser.TryParse(image.SourceAddress, out var parsed, out _))
        {
            if (parsed.Kind == ImageAddressKind.Https)
            {
                var cache = Factory.Cache;
                if (cache.TryGet(parsed.Value, out var cached) && File.Exists(cached))
                    return cached;
                try
                {
                    using var lease = Factory.Create(parsed.Value).OpenPixels();
                    if (cache.TryGet(parsed.Value, out cached))
                        return cached;
                }
                catch (ImageSourceException)
                {
                    // 下載失敗時若舊複本仍在，退回舊路徑。
                }
            }
            else if (File.Exists(parsed.Value))
            {
                return parsed.Value;
            }
        }

        var relative = string.IsNullOrWhiteSpace(image.RelativePath)
            ? Path.Combine(StudioFormat.ImagesFolderName, image.FileName)
            : image.RelativePath;
        string relativeFull = Path.IsPathRooted(relative)
            ? relative
            : PathGuard.ResolveInside(projectRoot, relative, "影像相對路徑");
        if (string.IsNullOrWhiteSpace(image.SourceAddress) && File.Exists(relativeFull))
            return relativeFull;

        if (!string.IsNullOrWhiteSpace(image.OriginalSourcePath) && File.Exists(image.OriginalSourcePath))
            return image.OriginalSourcePath;

        return relativeFull;
    }

    public static bool Exists(string projectRoot, ProjectImageRecord image)
    {
        try
        {
            var path = ResolveReadablePath(projectRoot, image);
            if (File.Exists(path))
                return true;
            var address = FirstAddress(image);
            return !string.IsNullOrWhiteSpace(address) &&
                   ImageAddressParser.TryParse(address, out var parsed, out _) &&
                   parsed.Kind == ImageAddressKind.Https;
        }
        catch
        {
            return false;
        }
    }

    public static string? FirstAddress(ProjectImageRecord image)
    {
        if (!string.IsNullOrWhiteSpace(image.SourceAddress))
            return image.SourceAddress;
        return image.OriginalSourcePath;
    }
}
