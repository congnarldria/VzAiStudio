using VzAiStudio.Core.Ocr;

namespace VzAiStudio.Core.Training;

/// <summary>單張 OCR 評估輸入。</summary>
public sealed class OcrEvalImage
{
    /// <summary>影像識別碼。</summary>
    public string ImageId { get; set; } = "";

    /// <summary>檔名。</summary>
    public string FileName { get; set; } = "";

    /// <summary>是否屬於訓練集。</summary>
    public bool InTrainSet { get; set; }

    /// <summary>是否屬於驗證集。</summary>
    public bool InTestSet { get; set; }

    /// <summary>真值字元框。</summary>
    public List<OcrCharBox> GroundTruth { get; set; } = [];

    /// <summary>預測字元框。</summary>
    public List<OcrCharBox> Prediction { get; set; } = [];
}

/// <summary>
/// OCR 樣本級評估。
/// 以標註字串為真值：辨識字串完全相符視為 OK，不相符視為 NG。
/// </summary>
public static class OcrEvaluationEngine
{
    /// <summary>把真值與預測轉成樣本級判定列。</summary>
    public static List<SampleJudgmentRow> ToJudgmentRows(IReadOnlyList<OcrEvalImage> images)
    {
        ArgumentNullException.ThrowIfNull(images);
        var rows = new List<SampleJudgmentRow>(images.Count);
        foreach (var image in images)
        {
            string gt = Normalize(image.GroundTruth);
            string pred = Normalize(image.Prediction);
            bool match = string.Equals(gt, pred, StringComparison.Ordinal);
            rows.Add(new SampleJudgmentRow
            {
                ImageId = image.ImageId,
                FileName = image.FileName,
                GroundTruthNg = false,
                PredictedNg = !match,
                InTrainSet = image.InTrainSet,
                InTestSet = image.InTestSet
            });
        }

        return rows;
    }

    /// <summary>計算 OCR 樣本級混淆矩陣。</summary>
    public static SampleJudgmentReport Evaluate(IReadOnlyList<OcrEvalImage> images, ConfusionScope scope = ConfusionScope.All) =>
        SampleJudgmentEvaluator.Evaluate(ToJudgmentRows(images), scope);

    private static string Normalize(IReadOnlyList<OcrCharBox> boxes) =>
        string.Concat((boxes ?? []).OrderBy(b => b.X).ThenBy(b => b.Y).Select(b => b.Text ?? ""));
}
