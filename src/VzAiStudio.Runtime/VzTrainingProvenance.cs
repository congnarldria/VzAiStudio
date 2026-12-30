using System.Collections.Generic;
using System.Linq;

namespace VzAiStudio.Runtime
{
    /// <summary>一份訓練資料或預訓練權重的來源與授權紀錄。</summary>
    public sealed class VzTrainingDataSource
    {
        /// <summary>來源識別碼；自家資料固定為 own。</summary>
        public string SourceId { get; set; } = "";
        public string Name { get; set; } = "";
        /// <summary>Own（自家資料）、Public（公開資料）、Weights（外部權重）。</summary>
        public string Kind { get; set; } = "";
        public string Url { get; set; } = "";
        public string Version { get; set; } = "";
        /// <summary>授權名稱，例如 CC-BY-4.0。</summary>
        public string License { get; set; } = "";
        /// <summary>授權原文出處。</summary>
        public string LicenseUrl { get; set; } = "";
        /// <summary>授權等級：Commercial、NonCommercial、PaidRequired、Unclear。</summary>
        public string LicenseTier { get; set; } = "";
        public string Sha256 { get; set; } = "";
        public string Note { get; set; } = "";
        /// <summary>Train（直接參與訓練）或 Inherited（由預訓練／續訓權重繼承）。</summary>
        public string Usage { get; set; } = "Train";
        public int SampleCount { get; set; }
        /// <summary>整條流程匯出時所屬的階段。</summary>
        public string? StageId { get; set; }

        public VzTrainingDataSource Clone() => (VzTrainingDataSource)MemberwiseClone();
    }

    /// <summary>模型的訓練資料來源總表，同時寫進 model-meta.json 與 .vzmodel manifest.json。</summary>
    public sealed class VzTrainingProvenance
    {
        /// <summary>是否含有不可商用的資料，只能用於評估。</summary>
        public bool EvaluationOnly { get; set; }
        /// <summary>給人看的限制說明。</summary>
        public string? RestrictionNote { get; set; }
        /// <summary>匯出用途：Release（正式）、Evaluation（評估用）或 Pretraining（另存預訓練）。</summary>
        public string? ExportPurpose { get; set; }
        /// <summary>補充樣本混入設定摘要。</summary>
        public string? MixSummary { get; set; }
        /// <summary>微調時使用的母模型檔名或路徑。</summary>
        public string? PretrainedFrom { get; set; }
        /// <summary>是否含有沒有授權紀錄的外部權重。</summary>
        public bool HasUnrecordedWeights { get; set; }
        /// <summary>使用者是否曾明確允許未記錄授權權重用於正式匯出。</summary>
        public bool UnrecordedReleaseAllowed { get; set; }
        /// <summary>部分載入時未載入或已轉換的層，繁中說明。</summary>
        public string? PartialLoadNote { get; set; }
        public List<VzTrainingDataSource> Sources { get; set; } = new List<VzTrainingDataSource>();

        public VzTrainingProvenance Clone()
        {
            var c = (VzTrainingProvenance)MemberwiseClone();
            c.Sources = (Sources ?? new List<VzTrainingDataSource>()).Where(s => s != null).Select(s => s.Clone()).ToList();
            c.HasUnrecordedWeights = HasUnrecordedWeights;
            c.UnrecordedReleaseAllowed = UnrecordedReleaseAllowed;
            c.PartialLoadNote = PartialLoadNote;
            return c;
        }
    }
}
