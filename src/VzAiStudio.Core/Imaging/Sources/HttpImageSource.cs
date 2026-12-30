namespace VzAiStudio.Core.Imaging.Sources;

/// <summary>https 影像來源。先查本機快取，沒有才下載。快取標示為非正本。</summary>
public sealed class HttpImageSource : IImageSource
{
    private readonly HttpImageDownloader _downloader;
    private readonly CloudImageDiskCache _cache;

    public HttpImageSource(string address, CloudImageDiskCache cache, HttpImageDownloader? downloader = null)
    {
        var parsed = ImageAddressParser.Parse(address);
        if (parsed.Kind != ImageAddressKind.Https)
            throw new ArgumentException("HttpImageSource 只處理 https／http 位址。", nameof(address));
        Address = parsed.Value;
        Kind = ImageAddressKind.Https;
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _downloader = downloader ?? new HttpImageDownloader();
    }

    public string Address { get; }
    public ImageAddressKind Kind { get; }

    public IImagePixelLease OpenPixels(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] bytes;
        if (_cache.TryGet(Address, out var cachePath))
        {
            bytes = File.ReadAllBytes(cachePath);
        }
        else
        {
            bytes = _downloader.Download(Address, cancellationToken);
            _cache.Store(Address, bytes);
        }

        try
        {
            return NativeChannelDecoder.DecodeBytes(bytes, ImageAddressParser.Parse(Address).FileName);
        }
        catch (Exception ex)
        {
            throw new ImageSourceException("⚠ 無法解碼雲端影像：" + Address + "。" + ex.Message, ex);
        }
    }
}
