namespace VzAiStudio.Core.Training;

/// <summary>訓練讀圖的來源，供記錄與測試核對。</summary>
public enum TrainingPixelOrigin
{
    /// <summary>從圖庫記憶體快取的唯讀區段讀取。</summary>
    MemoryCache,

    /// <summary>快取未命中或已關閉，依影像位址重新讀取。</summary>
    Address
}

/// <summary>
/// 訓練讀圖的租約／回退規則，與 WPF 無關，方便在 Linux 上測試。
/// 規則：
/// 1. 快取開啟且命中時，取得租約，從來源複製一份像素（只讀來源，不改快取內容），讀完一定釋放租約。
/// 2. 快取關閉、未命中，或讀取快取時發生例外，改依影像位址讀取。
/// 3. 彩灰轉換只作用在複製出來的樣本上，由後續送訓練時處理。
/// </summary>
public static class TrainingPixelCacheGate
{
    public static T Read<TLease, T>(
        bool cacheEnabled,
        Func<TLease?> tryAcquire,
        Func<TLease, T> copyFromLease,
        Func<T> readByAddress,
        out TrainingPixelOrigin origin,
        Action<Exception>? onCacheReadFailed = null)
        where TLease : class, IDisposable
    {
        ArgumentNullException.ThrowIfNull(tryAcquire);
        ArgumentNullException.ThrowIfNull(copyFromLease);
        ArgumentNullException.ThrowIfNull(readByAddress);

        if (cacheEnabled)
        {
            TLease? lease = null;
            try
            {
                lease = tryAcquire();
            }
            catch (Exception ex)
            {
                lease = null;
                onCacheReadFailed?.Invoke(ex);
            }

            if (lease is not null)
            {
                T? copied = default;
                bool ok = false;
                Exception? failure = null;
                try
                {
                    copied = copyFromLease(lease);
                    ok = true;
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    try
                    {
                        lease.Dispose();
                    }
                    catch (Exception ex)
                    {
                        failure ??= ex;
                        ok = false;
                    }
                }

                if (ok)
                {
                    origin = TrainingPixelOrigin.MemoryCache;
                    return copied!;
                }

                if (failure is not null)
                    onCacheReadFailed?.Invoke(failure);
            }
        }

        origin = TrainingPixelOrigin.Address;
        return readByAddress();
    }
}
