using VzAiStudio.Core.IO;

namespace VzAiStudio.Core.Imaging.Sources;

/// <summary>雲端快取與 GPU uint8 顯存選項。GPU 選項預設關閉。</summary>
public sealed class ImageSourceSettingsDocument
{
    public string Format { get; set; } = "vzimgsrc";
    public int FormatVersion { get; set; } = 1;
    public long CloudCacheCapacityBytes { get; set; } = CloudImageDiskCache.DefaultCapacityBytes;
    public bool KeepUint8DatasetOnGpu { get; set; }
    public int HttpTimeoutSeconds { get; set; } = 30;
    public int HttpRetryCount { get; set; } = 3;
}

public sealed class ImageSourceSettingsService
{
    private readonly string _file;

    public ImageSourceSettingsService(string userSettingsDirectory)
    {
        Directory.CreateDirectory(userSettingsDirectory);
        _file = Path.Combine(userSettingsDirectory, "image-source-settings.json");
    }

    public string CacheDirectory => Path.Combine(Path.GetDirectoryName(_file)!, "cloud-image-cache");

    public ImageSourceSettingsDocument Load()
    {
        if (!File.Exists(_file))
            return new ImageSourceSettingsDocument();
        try
        {
            return JsonFileStore.Read<ImageSourceSettingsDocument>(_file, "影像來源設定");
        }
        catch
        {
            return new ImageSourceSettingsDocument();
        }
    }

    public void Save(ImageSourceSettingsDocument document)
    {
        document.CloudCacheCapacityBytes = document.CloudCacheCapacityBytes > 0
            ? document.CloudCacheCapacityBytes
            : CloudImageDiskCache.DefaultCapacityBytes;
        document.HttpTimeoutSeconds = Math.Clamp(document.HttpTimeoutSeconds, 3, 300);
        document.HttpRetryCount = Math.Clamp(document.HttpRetryCount, 1, 8);
        JsonFileStore.Write(_file, document);
    }
}
