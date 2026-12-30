namespace VzAiStudio.Core.Gallery;

/// <summary>
/// 影像常駐記憶體的上限。預設使用可用實體記憶體的 50%；設定值大於 0 時，取兩者較小值。
/// </summary>
public static class ResidentImageMemoryPolicy
{
    public const double AvailableRamFraction = 0.50;

    public static long HalfOfAvailable(long availablePhysicalBytes) =>
        Math.Max(0, availablePhysicalBytes) / 2;

    /// <summary>configuredLimitBytes ≤ 0 表示自動，也就是可用 RAM 的 50%。</summary>
    public static long ResolveBudgetBytes(long availablePhysicalBytes, long configuredLimitBytes)
    {
        long half = HalfOfAvailable(availablePhysicalBytes);
        if (configuredLimitBytes <= 0)
            return half;
        return Math.Min(half, configuredLimitBytes);
    }

    public static bool WouldExceed(long usedBytes, long incomingBytes, long budgetBytes) =>
        usedBytes + Math.Max(0, incomingBytes) > budgetBytes;
}
