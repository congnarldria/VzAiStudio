namespace VzAiStudio.Core.Imaging.Sources;

/// <summary>依位址建立 IImageSource。訓練端只透過此工廠與介面取像素。</summary>
public sealed class ImageSourceFactory
{
    private readonly CloudImageDiskCache _cache;
    private readonly HttpImageDownloader _downloader;

    public ImageSourceFactory(CloudImageDiskCache cache, HttpImageDownloader? downloader = null)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _downloader = downloader ?? new HttpImageDownloader();
    }

    public CloudImageDiskCache Cache => _cache;

    public IImageSource Create(string address)
    {
        var parsed = ImageAddressParser.Parse(address);
        return parsed.Kind == ImageAddressKind.Https
            ? new HttpImageSource(parsed.Value, _cache, _downloader)
            : new FileImageSource(parsed.Value);
    }
}
