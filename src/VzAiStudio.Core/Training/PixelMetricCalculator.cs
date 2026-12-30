namespace VzAiStudio.Core.Training;

/// <summary>
/// 像素級精確率／召回率。分母為 0 時標示無法計算，絕不回傳假的 0 或 1。
/// </summary>
public static class PixelMetricCalculator
{
    public const string EmptySetPrecisionReason = "此分割沒有影像，無法計算精確率";
    public const string EmptySetRecallReason = "此分割沒有影像，無法計算召回率";
    public const string NoPredictedForegroundReason = "模型沒有預測出任何前景像素，精確率無法計算";
    public const string NoGroundTruthForegroundReason = "標註中沒有前景像素，召回率無法計算";

    /// <summary>單次像素計數結果。</summary>
    public readonly record struct Counts(long Tp, long Fp, long Fn, long Labeled, long Recalled, long PredictedForeground);

    /// <summary>精確率／召回率與其是否可計算。</summary>
    public sealed class Result
    {
        public double Precision { get; init; }
        public double Recall { get; init; }
        public bool PrecisionAvailable { get; init; }
        public bool RecallAvailable { get; init; }
        public string PrecisionUnavailableReason { get; init; } = "";
        public string RecallUnavailableReason { get; init; } = "";
        public Counts PixelCounts { get; init; }
    }

    /// <summary>由 TP／FP／FN 計算指標；分母為 0 時改寫原因。</summary>
    public static Result FromCounts(Counts counts, bool emptySet = false)
    {
        bool precisionAvailable = !emptySet && counts.Tp + counts.Fp > 0;
        bool recallAvailable = !emptySet && counts.Tp + counts.Fn > 0;
        return new Result
        {
            PixelCounts = counts,
            PrecisionAvailable = precisionAvailable,
            RecallAvailable = recallAvailable,
            Precision = precisionAvailable ? counts.Tp / (double)(counts.Tp + counts.Fp) : 0,
            Recall = recallAvailable ? counts.Tp / (double)(counts.Tp + counts.Fn) : 0,
            PrecisionUnavailableReason = precisionAvailable
                ? ""
                : emptySet ? EmptySetPrecisionReason : NoPredictedForegroundReason,
            RecallUnavailableReason = recallAvailable
                ? ""
                : emptySet ? EmptySetRecallReason : NoGroundTruthForegroundReason
        };
    }

    /// <summary>對多張評估影像累計像素後計算指標。ignore 非 0 的像素略過。</summary>
    public static Result Compute(IReadOnlyList<EvaluationImageSample> images)
    {
        if (images.Count == 0)
            return FromCounts(default, emptySet: true);

        long tp = 0, fp = 0, fn = 0, labeled = 0, recalled = 0, predicted = 0;
        foreach (var img in images)
        {
            int n = Math.Min(img.GroundTruth.Length, img.Prediction.Length);
            for (int i = 0; i < n; i++)
            {
                if (img.Ignore is not null && i < img.Ignore.Length && img.Ignore[i] != 0)
                    continue;
                bool gt = img.GroundTruth[i] != 0;
                bool pr = img.Prediction[i] != 0;
                if (gt) labeled++;
                if (pr) predicted++;
                if (gt && pr)
                {
                    tp++;
                    recalled++;
                }
                else if (!gt && pr) fp++;
                else if (gt && !pr) fn++;
            }
        }

        return FromCounts(new Counts(tp, fp, fn, labeled, recalled, predicted));
    }

    /// <summary>單張遮罩的指標，供單元測試與訓練後診斷使用。</summary>
    public static Result ComputeMasks(ushort[] groundTruth, ushort[] prediction, byte[]? ignore = null)
    {
        return Compute(
        [
            new EvaluationImageSample
            {
                GroundTruth = groundTruth,
                Prediction = prediction,
                Ignore = ignore,
                Width = groundTruth.Length,
                Height = 1
            }
        ]);
    }

    /// <summary>把可計算的指標格式化成百分比；否則顯示無法計算原因。</summary>
    public static string FormatPercent(bool available, double value, string reason)
    {
        if (available)
            return value.ToString("P1");
        return "無法計算：" + (string.IsNullOrWhiteSpace(reason) ? "分母為 0" : reason);
    }
}
