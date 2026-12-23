using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media.Imaging;

namespace VzAiStudio.App.Services;

/// <summary>
/// 背景非同步產生圖庫低解析度縮圖。以快取與同時解碼上限避免圖庫破千張時卡住。
/// </summary>
public sealed class ThumbnailService
{
    public const int DefaultDecodeWidth = 160;
    public const int MaxConcurrentDecodes = 3;

    private readonly ConcurrentDictionary<string, ThumbnailResult> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate = new(MaxConcurrentDecodes, MaxConcurrentDecodes);

    public async Task<ThumbnailResult> GenerateAsync(string filePath, int decodePixelWidth = DefaultDecodeWidth, CancellationToken cancellationToken = default)
    {
        if (_cache.TryGetValue(filePath, out var cached))
            return cached;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cache.TryGetValue(filePath, out cached))
                return cached;

            var result = await Task.Run(() => Decode(filePath, decodePixelWidth, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            _cache[filePath] = result;
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Invalidate(string filePath) => _cache.TryRemove(filePath, out _);

    public void ClearCache() => _cache.Clear();

    private static ThumbnailResult Decode(string filePath, int decodePixelWidth, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        var decoder = BitmapDecoder.Create(
            stream,
            BitmapCreateOptions.DelayCreation,
            BitmapCacheOption.None);

        int origW = 0;
        int origH = 0;
        string fmtName = "--";
        int bpp = 0;
        double dpiX = 96;
        double dpiY = 96;

        if (decoder.Frames.Count > 0)
        {
            var f0 = decoder.Frames[0];
            origW = f0.PixelWidth;
            origH = f0.PixelHeight;
            fmtName = f0.Format.ToString();
            bpp = f0.Format.BitsPerPixel;
            dpiX = f0.DpiX;
            dpiY = f0.DpiY;
        }

        stream.Position = 0;
        var thumb = new BitmapImage();
        thumb.BeginInit();
        thumb.CacheOption = BitmapCacheOption.OnLoad;
        thumb.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        thumb.DecodePixelWidth = decodePixelWidth;
        thumb.StreamSource = stream;
        thumb.EndInit();
        thumb.Freeze();

        return new ThumbnailResult(thumb, origW, origH, fmtName, bpp, dpiX, dpiY);
    }
}

public sealed record ThumbnailResult(
    BitmapSource Thumbnail,
    int PixelWidth,
    int PixelHeight,
    string PixelFormatName,
    int BitsPerPixel,
    double DpiX,
    double DpiY);
