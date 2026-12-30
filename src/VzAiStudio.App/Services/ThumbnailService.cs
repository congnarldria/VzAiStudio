using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VzAiStudio.Core.Gallery;
using VzAiStudio.Core.Imaging;

namespace VzAiStudio.App.Services;

/// <summary>
/// 圖庫縮圖服務。只解碼呼叫端要求的項目；先查記憶體與磁碟快取，未命中才讀原圖。
/// 縮圖以 DecodePixelWidth 小尺寸解碼並 Freeze，可取消。
/// </summary>
public sealed class ThumbnailService
{
    public const int DefaultDecodeWidth = 160;
    public const int MaxConcurrentDecodes = 3;

    private readonly GalleryThumbnailPipeline _pipeline;
    private readonly SemaphoreSlim _gate = new(MaxConcurrentDecodes, MaxConcurrentDecodes);

    public ThumbnailService(string? cacheDirectory = null)
    {
        var dir = string.IsNullOrWhiteSpace(cacheDirectory)
            ? DiskThumbnailCache.DefaultDirectory()
            : cacheDirectory;
        _pipeline = new GalleryThumbnailPipeline(new DiskThumbnailCache(dir));
    }

    public GalleryLoadStats Stats => _pipeline.Stats;
    public DiskThumbnailCache DiskCache => _pipeline.Disk;

    public async Task<ThumbnailResult> GenerateAsync(
        string filePath,
        int decodePixelWidth = DefaultDecodeWidth,
        CancellationToken cancellationToken = default)
    {
        decodePixelWidth = GalleryViewSettings.NormalizeDecodeWidth(decodePixelWidth);
        cancellationToken.ThrowIfCancellationRequested();

        ThumbnailCacheKey key;
        try
        {
            key = ThumbnailCacheKey.FromFile(filePath, decodePixelWidth);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw;
        }

        if (_pipeline.TryGetCached(key, out var cached))
            return ToResult(cached);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_pipeline.TryGetCached(key, out cached))
                return ToResult(cached);

            _pipeline.Stats.RecordMiss();
            var sw = Stopwatch.StartNew();
            var decoded = await Task.Run(() => Decode(filePath, decodePixelWidth, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            sw.Stop();
            _pipeline.Stats.RecordDecode(sw.Elapsed.TotalMilliseconds);
            cancellationToken.ThrowIfCancellationRequested();
            _pipeline.Store(key, decoded);
            return ToResult(decoded);
        }
        catch (OperationCanceledException)
        {
            _pipeline.Stats.RecordCancel();
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Invalidate(string filePath)
    {
        // 記憶體鍵含修改時間與大小，檔案變更後自然失效；這裡清掉同路徑的舊項目。
        foreach (var key in _pipeline.Memory.SnapshotKeys())
        {
            if (key.StartsWith(ThumbnailCacheKey.NormalizePath(filePath) + "|", StringComparison.Ordinal))
                _pipeline.Memory.Remove(key);
        }
    }

    public void ClearCache() => _pipeline.ClearMemory();

    public int ClearDiskCache() => _pipeline.ClearAll();

    public void UseProjectCache(string? projectRoot)
    {
        // 專案 cache/thumbs 與使用者目錄快取分開；切換專案時改寫入專案目錄，方便體積清理找到縮圖。
        // 實際切換由 MainViewModel 重建服務，這裡保留介面說明。
        _ = projectRoot;
    }

    private static ThumbnailResult ToResult(CachedThumbnail cached) =>
        new(
            ThumbnailBitmapConverter.ToBitmap(cached),
            cached.OriginalWidth,
            cached.OriginalHeight,
            cached.PixelFormatName,
            cached.BitsPerPixel,
            cached.DpiX,
            cached.DpiY);

    private static CachedThumbnail Decode(string filePath, int decodePixelWidth, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // 灰階 BMP 走 Core 解碼，正確處理 stride 與 1 通道，也讓第二次快取內容與測試一致。
        if (filePath.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return GrayBmpThumbnail.Create(filePath, decodePixelWidth, cancellationToken);
            }
            catch (InvalidDataException)
            {
                // 非 8 位元灰階 BMP 改走 WPF。
            }
        }

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var decoder = BitmapDecoder.Create(
            stream,
            BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
            BitmapCacheOption.None);

        int origW = 0, origH = 0, bpp = 0;
        string fmtName = "--";
        double dpiX = 96, dpiY = 96;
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

        cancellationToken.ThrowIfCancellationRequested();
        stream.Position = 0;
        var thumb = new BitmapImage();
        thumb.BeginInit();
        thumb.CacheOption = BitmapCacheOption.OnLoad;
        thumb.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        thumb.DecodePixelWidth = decodePixelWidth;
        thumb.StreamSource = stream;
        thumb.EndInit();
        thumb.Freeze();

        if (origW <= 0) origW = thumb.PixelWidth;
        if (origH <= 0) origH = thumb.PixelHeight;

        return ThumbnailBitmapConverter.FromBitmap(thumb, origW, origH, fmtName, bpp, dpiX, dpiY);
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
