namespace VzAiStudio.Core.Imaging.Sources;

/// <summary>從本機路徑、UNC 或掛載磁碟直接讀檔的簡單實作。之後整合時可改接記憶體快取。</summary>
public sealed class FileImageSource : IImageSource
{
    public FileImageSource(string address)
    {
        var parsed = ImageAddressParser.Parse(address);
        if (parsed.Kind == ImageAddressKind.Https)
            throw new ArgumentException("FileImageSource 不處理 https 位址。", nameof(address));
        Address = parsed.Value;
        Kind = parsed.Kind;
    }

    public string Address { get; }
    public ImageAddressKind Kind { get; }

    public IImagePixelLease OpenPixels(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(Address))
            throw new ImageSourceException("⚠ 找不到影像來源：" + Address);
        try
        {
            return NativeChannelDecoder.DecodeFile(Address);
        }
        catch (ImageSourceException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ImageSourceException("⚠ 無法讀取影像來源：" + Address + "。" + ex.Message, ex);
        }
    }
}
