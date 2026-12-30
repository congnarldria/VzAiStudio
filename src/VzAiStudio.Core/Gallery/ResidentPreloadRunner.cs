namespace VzAiStudio.Core.Gallery;

/// <summary>預載清單中的一張圖。</summary>
public sealed record ResidentPreloadItem(string Path, long EstimatedBytes);

/// <summary>預載進度。Loaded 是已成功放入記憶體的張數。</summary>
public sealed record ResidentPreloadProgress(int Loaded, int Total, long UsedBytes, TimeSpan Elapsed);

/// <summary>預載結果。CompletedAll 只有在全部載入且沒有被上限或停止打斷時才為 true。</summary>
public sealed record ResidentPreloadResult(
    int LoadedCount,
    int TotalCount,
    bool CompletedAll,
    bool StoppedByUser,
    bool StoppedByLimit,
    string Reason,
    long UsedBytes);

/// <summary>
/// 依序把影像解碼進記憶體。開始前與每張載入前都檢查可用記憶體與上限；
/// 超過就停止，已載入的張數如實回報。
/// </summary>
public static class ResidentPreloadRunner
{
    public static ResidentPreloadResult Run(
        IReadOnlyList<ResidentPreloadItem> items,
        int currentIndex,
        Func<ResidentPreloadItem, long> decodeAndStore,
        Func<long> usedBytes,
        Func<long> availableRamBytes,
        long configuredLimitBytes,
        CancellationToken cancellationToken,
        IProgress<ResidentPreloadProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(decodeAndStore);
        ArgumentNullException.ThrowIfNull(usedBytes);
        ArgumentNullException.ThrowIfNull(availableRamBytes);

        int total = items.Count;
        if (total == 0)
            return new ResidentPreloadResult(0, 0, true, false, false, "", usedBytes());

        var order = ResidentLoadOrder.Build(total, currentIndex);
        var started = DateTime.UtcNow;
        int loaded = 0;

        long startBudget = ResidentImageMemoryPolicy.ResolveBudgetBytes(availableRamBytes(), configuredLimitBytes);
        if (startBudget <= 0 || usedBytes() >= startBudget)
        {
            return new ResidentPreloadResult(
                0, total, false, false, true,
                "可用記憶體不足，未開始把影像載入記憶體",
                usedBytes());
        }

        foreach (int index in order)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new ResidentPreloadResult(
                    loaded, total, false, true, false,
                    "使用者停止載入影像到記憶體",
                    usedBytes());
            }

            var item = items[index];
            long available = availableRamBytes();
            long budget = ResidentImageMemoryPolicy.ResolveBudgetBytes(available, configuredLimitBytes);
            long incoming = Math.Max(0, item.EstimatedBytes);
            if (budget <= 0 || ResidentImageMemoryPolicy.WouldExceed(usedBytes(), incoming, budget))
            {
                return new ResidentPreloadResult(
                    loaded, total, false, false, true,
                    "總快取將超過可用記憶體上限",
                    usedBytes());
            }

            try
            {
                decodeAndStore(item);
            }
            catch (OperationCanceledException)
            {
                return new ResidentPreloadResult(
                    loaded, total, false, true, false,
                    "使用者停止載入影像到記憶體",
                    usedBytes());
            }
            catch
            {
                // 單張解碼失敗不中斷其餘影像，也不把失敗張數算進已載入。
                continue;
            }

            loaded++;
            progress?.Report(new ResidentPreloadProgress(loaded, total, usedBytes(), DateTime.UtcNow - started));
        }

        return new ResidentPreloadResult(loaded, total, loaded == total, false, false, "", usedBytes());
    }
}
