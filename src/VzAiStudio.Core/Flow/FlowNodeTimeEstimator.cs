namespace VzAiStudio.Core.Flow;

/// <summary>
/// 流程節點訓練／推論的預估與剩餘時間。只使用真實量到的耗時，沒有依據時回傳「尚無預估」。
/// </summary>
public static class FlowNodeTimeEstimator
{
    public const string NoEstimateText = "尚無預估";

    /// <summary>
    /// 訓練預估毫秒。優先用上次實際總耗時；若目前輪數與上次不同，改用單輪平均乘上目前輪數。
    /// 兩者都沒有時回傳 null，呼叫端必須顯示「尚無預估」，不可自行填數字。
    /// </summary>
    public static double? EstimateTrainMs(double lastTotalMs, int lastEpochs, double epochAvgMs, int currentEpochs)
    {
        int epochs = Math.Max(1, currentEpochs);
        if (epochAvgMs > 0 && double.IsFinite(epochAvgMs))
        {
            if (lastEpochs > 0 && lastEpochs == epochs && lastTotalMs > 0 && double.IsFinite(lastTotalMs))
                return lastTotalMs;
            return epochAvgMs * epochs;
        }

        if (lastTotalMs > 0 && double.IsFinite(lastTotalMs) && lastEpochs > 0)
        {
            if (lastEpochs == epochs)
                return lastTotalMs;
            return lastTotalMs / lastEpochs * epochs;
        }

        return null;
    }

    /// <summary>
    /// 推論預估毫秒＝單張耗時 × 張數。單張耗時必須來自上次實際推論或既有速度預估實測。
    /// </summary>
    public static double? EstimateInferMs(double perImageMs, int imageCount)
    {
        if (perImageMs <= 0 || !double.IsFinite(perImageMs) || imageCount <= 0)
            return null;
        return perImageMs * imageCount;
    }

    /// <summary>
    /// 依已完成步數與已耗時間推算剩餘毫秒。尚未完成任何一步時回傳 null。
    /// </summary>
    public static double? RemainingMs(double elapsedMs, int completedSteps, int totalSteps)
    {
        if (completedSteps <= 0 || totalSteps <= 0 || elapsedMs < 0 || !double.IsFinite(elapsedMs))
            return null;
        int remain = Math.Max(0, totalSteps - completedSteps);
        if (remain == 0)
            return 0;
        return elapsedMs / completedSteps * remain;
    }

    /// <summary>把毫秒格式化成「約 m:ss」或「約 h:mm:ss」；沒有依據時回傳「尚無預估」。</summary>
    public static string FormatEstimate(double? milliseconds)
    {
        if (milliseconds is null || milliseconds < 0 || !double.IsFinite(milliseconds.Value))
            return NoEstimateText;
        return "約 " + FormatClock(milliseconds.Value);
    }

    /// <summary>把剩餘毫秒格式化成「剩 m:ss」；尚未能推算時回傳「剩餘時間計算中」。</summary>
    public static string FormatRemaining(double? milliseconds)
    {
        if (milliseconds is null || milliseconds < 0 || !double.IsFinite(milliseconds.Value))
            return "剩餘時間計算中";
        return "剩 " + FormatClock(milliseconds.Value);
    }

    /// <summary>進度百分比，限制在 0～100。</summary>
    public static double ProgressPercent(int completedSteps, int totalSteps)
    {
        if (totalSteps <= 0)
            return 0;
        return Math.Clamp(100.0 * completedSteps / totalSteps, 0, 100);
    }

    private static string FormatClock(double milliseconds)
    {
        var span = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        if (span.TotalHours >= 1)
            return $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}";
        return $"{(int)span.TotalMinutes}:{span.Seconds:00}";
    }
}
