namespace VzAiStudio.Core.Training;

/// <summary>單一樣本的 OK／NG 真值與預測。</summary>
public sealed class SampleJudgmentRow
{
    /// <summary>影像識別碼。</summary>
    public string ImageId { get; set; } = "";

    /// <summary>檔名。</summary>
    public string FileName { get; set; } = "";

    /// <summary>真值是否為 NG。</summary>
    public bool GroundTruthNg { get; set; }

    /// <summary>預測是否為 NG。</summary>
    public bool PredictedNg { get; set; }

    /// <summary>是否屬於訓練集。</summary>
    public bool InTrainSet { get; set; }

    /// <summary>是否屬於驗證／測試集。</summary>
    public bool InTestSet { get; set; }
}

/// <summary>樣本級 OK／NG 混淆矩陣與誤判清單。</summary>
public sealed class SampleJudgmentReport
{
    /// <summary>真陽性（NG 且預測 NG）。</summary>
    public int TruePositive { get; set; }

    /// <summary>假陽性（OK 但預測 NG）。</summary>
    public int FalsePositive { get; set; }

    /// <summary>真陰性（OK 且預測 OK）。</summary>
    public int TrueNegative { get; set; }

    /// <summary>假陰性（NG 但預測 OK）。</summary>
    public int FalseNegative { get; set; }

    /// <summary>精確率。</summary>
    public double Precision { get; set; }

    /// <summary>召回率。</summary>
    public double Recall { get; set; }

    /// <summary>誤判為 NG 的影像識別碼（FP）。</summary>
    public List<string> FalsePositiveImageIds { get; set; } = [];

    /// <summary>漏判為 OK 的影像識別碼（FN）。</summary>
    public List<string> FalseNegativeImageIds { get; set; } = [];

    /// <summary>樣本總數。</summary>
    public int Total => TruePositive + FalsePositive + TrueNegative + FalseNegative;
}

/// <summary>
/// 樣本級 OK／NG 混淆矩陣與一鍵篩選誤判圖（FP／FN）。
/// 供定位、OCR、裝配檢查、非監督異常等模組共用。
/// </summary>
public static class SampleJudgmentEvaluator
{
    /// <summary>依樣本列計算混淆矩陣。</summary>
    public static SampleJudgmentReport Evaluate(IReadOnlyList<SampleJudgmentRow> rows, ConfusionScope scope = ConfusionScope.All)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var filtered = rows.Where(r => scope switch
        {
            ConfusionScope.TrainSet => r.InTrainSet,
            ConfusionScope.TestSet => r.InTestSet,
            _ => true
        }).ToList();

        var report = new SampleJudgmentReport();
        foreach (var row in filtered)
        {
            if (row.GroundTruthNg && row.PredictedNg)
                report.TruePositive++;
            else if (!row.GroundTruthNg && row.PredictedNg)
            {
                report.FalsePositive++;
                report.FalsePositiveImageIds.Add(row.ImageId);
            }
            else if (!row.GroundTruthNg && !row.PredictedNg)
                report.TrueNegative++;
            else
            {
                report.FalseNegative++;
                report.FalseNegativeImageIds.Add(row.ImageId);
            }
        }

        report.Precision = report.TruePositive + report.FalsePositive == 0
            ? 1
            : report.TruePositive / (double)(report.TruePositive + report.FalsePositive);
        report.Recall = report.TruePositive + report.FalseNegative == 0
            ? 1
            : report.TruePositive / (double)(report.TruePositive + report.FalseNegative);
        return report;
    }

    /// <summary>一鍵取出誤判圖（FP 與 FN）。</summary>
    public static IReadOnlyList<string> FilterMisclassified(SampleJudgmentReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return report.FalsePositiveImageIds.Concat(report.FalseNegativeImageIds).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
