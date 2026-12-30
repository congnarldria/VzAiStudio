using System.Windows.Media.Imaging;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.App.Services;

/// <summary>
/// 把主視窗的 FullImageCache 提供給各訓練頁讀圖。
/// 訓練命中快取時，取得租約，從唯讀區段複製一份像素，再釋放租約；
/// 快取關閉或未命中時，依影像位址重新讀檔（與原本相同）。
/// 不寫任何暫存檔，也不修改快取內容。
/// </summary>
public static class TrainingImageCacheBridge
{
    private static readonly object Gate = new();
    private static FullImageCache? _cache;
    private static Func<bool>? _enabled;
    private static long _cacheHits;
    private static long _addressReads;

    /// <summary>由主視窗在建立時呼叫，掛上共用的大圖快取與「影像記憶體預載」開關。</summary>
    public static void Attach(FullImageCache cache, Func<bool> enabled)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(enabled);
        lock (Gate)
        {
            _cache = cache;
            _enabled = enabled;
        }
    }

    public static long CacheHits => Interlocked.Read(ref _cacheHits);
    public static long AddressReads => Interlocked.Read(ref _addressReads);

    /// <summary>訓練用讀圖。回傳的 RgbImageBuffer 是獨立複本。</summary>
    public static RgbImageBuffer LoadForTraining(string path, ImageLoaderService loader)
    {
        ArgumentNullException.ThrowIfNull(loader);
        FullImageCache? cache;
        Func<bool>? enabled;
        lock (Gate)
        {
            cache = _cache;
            enabled = _enabled;
        }

        bool cacheEnabled = cache is not null && SafeEnabled(enabled);
        var rgb = TrainingPixelCacheGate.Read<PixelLease, RgbImageBuffer>(
            cacheEnabled,
            () => cache!.TryAcquire(path, out var lease) ? lease : null,
            lease => CopyLease(lease),
            () => RgbImageBufferConverter.FromBitmap(loader.LoadFullImage(path)),
            out var origin,
            ex => TryLog("⚠ 訓練讀取記憶體快取失敗，改依影像位址讀取：" + path + "。" + ex.Message));

        if (origin == TrainingPixelOrigin.MemoryCache)
            Interlocked.Increment(ref _cacheHits);
        else
            Interlocked.Increment(ref _addressReads);
        return rgb;
    }

    /// <summary>與 LoadForTraining 相同，但讀檔失敗時回傳 null，供原本以 try/catch 略過壞圖的呼叫端使用。</summary>
    public static RgbImageBuffer? TryLoadForTraining(string path, ImageLoaderService loader)
    {
        try
        {
            return LoadForTraining(path, loader);
        }
        catch
        {
            return null;
        }
    }

    private static RgbImageBuffer CopyLease(PixelLease lease)
    {
        // lease.Bitmap 由唯讀共用區段或凍結點陣圖支撐；FromBitmap 只讀取並產生新的 RGB 複本。
        BitmapSource bitmap = lease.Bitmap;
        return RgbImageBufferConverter.FromBitmap(bitmap);
    }

    private static bool SafeEnabled(Func<bool>? enabled)
    {
        if (enabled is null)
            return false;
        try
        {
            return enabled();
        }
        catch
        {
            return false;
        }
    }

    private static void TryLog(string message)
    {
        try
        {
            StudioLogService.Default.Warn(message);
        }
        catch
        {
            // 記錄失敗不影響訓練讀圖。
        }
    }
}
