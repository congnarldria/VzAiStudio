using System.Text.Json.Serialization;

namespace VzAiStudio.Core.Factory;

/// <summary>產線誤報／漏報回饋種類。</summary>
public enum ProductionFeedbackKind
{
    /// <summary>尚未回饋。</summary>
    None = 0,

    /// <summary>誤報：模型判 NG，但實際為 OK。</summary>
    FalsePositiveActualOk = 1,

    /// <summary>漏報：模型判 OK，但實際為 NG。</summary>
    FalseNegativeActualNg = 2
}

/// <summary>漂移警示等級。</summary>
public enum DriftAlertLevel
{
    /// <summary>樣本不足或尚未建立基線。</summary>
    InsufficientData = 0,

    /// <summary>正常。</summary>
    Normal = 1,

    /// <summary>注意。</summary>
    Warning = 2,

    /// <summary>告警。</summary>
    Alert = 3
}

/// <summary>P2-5：單筆產線推論紀錄（寫入 &lt;projectDir&gt;\monitoring\records.jsonl）。</summary>
public sealed class ProductionInferenceRecord
{
    public string RecordId { get; set; } = "";
    public DateTimeOffset TimestampUtc { get; set; }
    public string NodeId { get; set; } = "";
    public string ModuleType { get; set; } = "";
    public string SourceImagePath { get; set; } = "";

    /// <summary>工廠模式影像識別碼（選填，方便對照工廠結果）。</summary>
    public string? FactoryImageId { get; set; }

    public bool PredictedNg { get; set; }

    /// <summary>缺陷分數最大值（0..1）。</summary>
    public double MaxDefectScore { get; set; }

    /// <summary>缺陷分數平均值（0..1）。</summary>
    public double MeanDefectScore { get; set; }

    public int DefectCount { get; set; }

    /// <summary>缺陷面積佔影像比例（0..1）。</summary>
    public double DefectAreaRatio { get; set; }

    public string? ModelVersionId { get; set; }

    public ProductionFeedbackKind FeedbackKind { get; set; } = ProductionFeedbackKind.None;
    public string? FeedbackNote { get; set; }
    public DateTimeOffset? FeedbackAtUtc { get; set; }

    public bool AddedToTrainingSet { get; set; }

    /// <summary>回流後在專案影像清單中的影像識別碼。</summary>
    public string? ImportedProjectImageId { get; set; }

    /// <summary>回流後在專案內的相對路徑。</summary>
    public string? ImportedProjectRelativePath { get; set; }

    public ProductionInferenceRecord Clone() => (ProductionInferenceRecord)MemberwiseClone();
}

/// <summary>P2-5：產線分數基線（寫入 &lt;projectDir&gt;\monitoring\baseline.json）。</summary>
public sealed class ProductionDriftBaseline
{
    public string Format { get; set; } = "vzdrift-baseline";
    public int FormatVersion { get; set; } = 1;
    public string BaselineId { get; set; } = "";
    public DateTimeOffset CreatedAtUtc { get; set; }
    public int SampleCount { get; set; }
    public double MeanScore { get; set; }
    public double StdDevScore { get; set; }
    public double NgRate { get; set; }

    /// <summary>10 個等寬 bin（[0.0,0.1)…[0.9,1.0]）的比例分布，已加入微小平滑並正規化。</summary>
    public List<double> ScoreHistogram10Bins { get; set; } = new();

    /// <summary>建立基線時採用的紀錄識別碼（供追溯）。</summary>
    public List<string> RecordIds { get; set; } = new();

    public string? Note { get; set; }
}

/// <summary>P2-5：漂移評估報告。</summary>
public sealed class ProductionDriftReport
{
    public DriftAlertLevel AlertLevel { get; set; } = DriftAlertLevel.InsufficientData;

    [JsonIgnore]
    public string AlertLevelText => ProductionDriftMonitorService.AlertLevelText(AlertLevel);

    /// <summary>Population Stability Index：Σ (pᵢ − qᵢ)·ln(pᵢ / qᵢ)。</summary>
    public double Psi { get; set; }

    public double BaselineMeanScore { get; set; }
    public double RecentMeanScore { get; set; }
    public double MeanScoreShift { get; set; }
    public double MeanShiftZScore { get; set; }
    public double BaselineNgRate { get; set; }
    public double RecentNgRate { get; set; }
    public double NgRateDelta { get; set; }
    public int RecentWindowCount { get; set; }
    public int TotalRecordCount { get; set; }
    public int BaselineSampleCount { get; set; }
    public int FalsePositiveCount { get; set; }
    public int FalseNegativeCount { get; set; }
    public int FeedbackTotalCount { get; set; }
    public int AddedToTrainingCount { get; set; }

    /// <summary>近期視窗的分數分布（10 bin，已平滑）。</summary>
    public List<double> RecentHistogram10Bins { get; set; } = new();

    /// <summary>讀取紀錄檔時略過的壞行數。</summary>
    public int SkippedCorruptLines { get; set; }

    public List<string> Reasons { get; set; } = new();
    public string SummaryText { get; set; } = "";
}

/// <summary>P2-5：誤報／漏報樣本回流訓練集的結果。</summary>
public sealed class ProductionFeedbackImportResult
{
    public bool Success { get; set; }

    /// <summary>本次是否真的新增了專案影像（內容重複而沿用既有影像時為 false）。</summary>
    public bool NewlyImported { get; set; }

    /// <summary>先前已回流過，本次防呆未重複匯入。</summary>
    public bool AlreadyAdded { get; set; }

    public string ProjectImageId { get; set; } = "";
    public string ProjectRelativePath { get; set; } = "";

    /// <summary>是否已寫入該節點的訓練集劃分。</summary>
    public bool AddedToTrainSplit { get; set; }

    public string TagName { get; set; } = "";
    public string Message { get; set; } = "";
}
