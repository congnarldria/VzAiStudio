using System.Windows.Media.Imaging;

namespace VzAiStudio.App.Services;

/// <summary>
/// 快取中的一張大圖。優先使用唯讀共用區段；共用區段失敗時才保留一份凍結點陣圖。
/// 格式與通道數記在項目上，灰圖與彩圖可以同時存在，不會為了一致而互相轉換。
/// </summary>
public sealed class CachedFullImage
{
    private readonly SharedPixelSection? _section;
    private readonly BitmapSource _fallback;
    private int _ownerReleased;

    private CachedFullImage(SharedPixelSection? section, BitmapSource fallback, string path)
    {
        _section = section;
        _fallback = fallback;
        Path = path;
        Bitmap = section?.Bitmap ?? fallback;
        Width = Bitmap.PixelWidth;
        Height = Bitmap.PixelHeight;
        Channels = section?.Channels ?? Math.Max(1, (Bitmap.Format.BitsPerPixel + 7) / 8);
        Stride = section?.Stride ?? Width * Channels;
        PixelFormatName = section?.PixelFormatName ?? Bitmap.Format.ToString();
        ByteLength = section?.ByteLength ?? (long)Stride * Height;
        DpiX = section?.DpiX ?? (Bitmap.DpiX > 0 ? Bitmap.DpiX : 96);
        DpiY = section?.DpiY ?? (Bitmap.DpiY > 0 ? Bitmap.DpiY : 96);
        UsesSharedSection = section is not null;
    }

    public string Path { get; }
    public BitmapSource Bitmap { get; }
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public int Channels { get; }
    public string PixelFormatName { get; }
    public long ByteLength { get; }
    public double DpiX { get; }
    public double DpiY { get; }
    public bool UsesSharedSection { get; }

    internal SharedPixelSection? Section => _section;

    internal static CachedFullImage FromSection(string path, SharedPixelSection section) =>
        new(section, section.Bitmap, path);

    public static CachedFullImage FromFallback(string path, BitmapSource bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (!bitmap.IsFrozen)
            throw new InvalidOperationException("回退點陣圖必須先 Freeze。");
        return new CachedFullImage(null, bitmap, path);
    }

    /// <summary>畫面或訓練取得一份使用權。最後一個釋放前，區段不會解除對應。</summary>
    public PixelLease Acquire()
    {
        if (_section is not null)
        {
            if (_section.IsReleased)
                throw new ObjectDisposedException(nameof(CachedFullImage));
            _section.AddRef();
        }

        return new PixelLease(this);
    }

    /// <summary>載入成功但尚未交給快取時，由載入端釋放建立時的參考。</summary>
    public void ReleaseCreationRef() => ReleaseOwner();

    internal void ReleaseOwner()
    {
        if (Interlocked.Exchange(ref _ownerReleased, 1) == 1)
            return;
        _section?.Release();
    }

    internal bool OwnerReleased => Volatile.Read(ref _ownerReleased) == 1;

    internal void ReleaseLease()
    {
        _section?.Release();
    }

    internal bool TryMapWrite() => _section?.TryMapWrite() ?? false;

    internal bool SectionReleased => _section?.IsReleased ?? true;

    internal int SectionRefCount => _section?.RefCount ?? 0;
}

/// <summary>一張快取影像的使用權。Dispose 後不可再讀像素或把 Bitmap 交給畫面。</summary>
public sealed class PixelLease : IDisposable
{
    private readonly CachedFullImage _image;
    private int _disposed;

    internal PixelLease(CachedFullImage image) => _image = image;

    public BitmapSource Bitmap => _image.Bitmap;
    public int Width => _image.Width;
    public int Height => _image.Height;
    public int Stride => _image.Stride;
    public int Channels => _image.Channels;
    public string PixelFormatName => _image.PixelFormatName;
    public long ByteLength => _image.ByteLength;
    public bool UsesSharedSection => _image.UsesSharedSection;

    /// <summary>唯讀像素指標。沒有共用區段時為 Zero，呼叫端應改讀 Bitmap。</summary>
    public IntPtr Pixels
    {
        get
        {
            if (Volatile.Read(ref _disposed) == 1)
                throw new ObjectDisposedException(nameof(PixelLease));
            return _image.Section?.Pixels ?? IntPtr.Zero;
        }
    }

    public void CopyPixels(byte[] destination)
    {
        if (Volatile.Read(ref _disposed) == 1)
            throw new ObjectDisposedException(nameof(PixelLease));
        ArgumentNullException.ThrowIfNull(destination);
        if (_image.Section is not null)
        {
            _image.Section.CopyPixels(destination);
            return;
        }

        _image.Bitmap.CopyPixels(destination, _image.Stride, 0);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;
        _image.ReleaseLease();
    }
}
