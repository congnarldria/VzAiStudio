using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Classification;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Runtime;

namespace VzAiStudio.Core.Templates;

/// <summary>
/// 流程模板文件。只保存結構與參數，不含圖片、標註、遮罩或已訓練權重。
/// </summary>
public sealed class FlowTemplateDocument
{
    public string Format { get; set; } = "vzflowtpl";
    /// <summary>目前寫出的 schema 版本。讀取時 0 與缺欄位視為舊版並升級。</summary>
    public int SchemaVersion { get; set; } = FlowTemplateSchema.CurrentVersion;
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public bool BuiltIn { get; set; }
    public DateTimeOffset CreatedUtc { get; set; }
    public DateTimeOffset ModifiedUtc { get; set; }
    public FlowDocument Flow { get; set; } = new();
    public Dictionary<string, FlowTemplateNodeSettings> Nodes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public FlowTemplateWarmupSettings Warmup { get; set; } = new();
    public List<FlowTemplateExternalWeightHint> ExternalWeights { get; set; } = new();

    public FlowTemplateDocument Clone() => FlowTemplateSerializer.Clone(this);
}

/// <summary>模板 schema 常數與升級規則。</summary>
public static class FlowTemplateSchema
{
    public const int CurrentVersion = 1;
    public const int OldestReadableVersion = 0;
}

/// <summary>單一節點的訓練、推論、類別與結構參數。</summary>
public sealed class FlowTemplateNodeSettings
{
    public string TypeId { get; set; } = "";
    public SegmentationTrainConfig? SegmentTrain { get; set; }
    public SegmentationInferConfig? SegmentInfer { get; set; }
    public List<LabelClass>? SegmentLabels { get; set; }
    public ClassificationTrainConfig? ClassifyTrain { get; set; }
    public ClassificationInferConfig? ClassifyInfer { get; set; }
    public List<ClassificationLabelClass>? ClassifyLabels { get; set; }
    public DetectionTrainConfig? DetectTrain { get; set; }
    public DetectionInferConfig? DetectInfer { get; set; }
    public List<DetectionLabelClass>? DetectLabels { get; set; }
    public UnsupervisedSegTrainConfig? UnsuperSegTrain { get; set; }
    public UnsupervisedSegInferConfig? UnsuperSegInfer { get; set; }
    public FlowTemplateViewSettings? View { get; set; }
    public JudgmentDocument? Judgment { get; set; }
}

/// <summary>視圖轉換設定。不含逐張影像的視圖、遮罩或套用快照。</summary>
public sealed class FlowTemplateViewSettings
{
    public Dictionary<string, ViewTransformParams> TransformGroups { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public ViewFilterSettings Filter { get; set; } = new();
    public AutoSplitSettings AutoSplit { get; set; } = new();
    public ViewLocationAlignSettings LocationAlign { get; set; } = new();
    public ViewDynamicCropSettings DynamicCrop { get; set; } = new();

    public static FlowTemplateViewSettings FromDocument(ViewConverterDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return new FlowTemplateViewSettings
        {
            TransformGroups = (document.TransformGroups ?? new Dictionary<string, ViewTransformParams>())
                .ToDictionary(p => p.Key, p => p.Value.Clone(), StringComparer.OrdinalIgnoreCase),
            Filter = (document.Filter ?? new ViewFilterSettings()).Clone(),
            AutoSplit = (document.AutoSplit ?? new AutoSplitSettings()).Clone(),
            LocationAlign = (document.LocationAlign ?? new ViewLocationAlignSettings()).Clone(),
            DynamicCrop = (document.DynamicCrop ?? new ViewDynamicCropSettings()).Clone()
        };
    }

    public void ApplyTo(ViewConverterDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        document.TransformGroups = (TransformGroups ?? new Dictionary<string, ViewTransformParams>())
            .ToDictionary(p => p.Key, p => p.Value.Clone(), StringComparer.OrdinalIgnoreCase);
        document.Filter = (Filter ?? new ViewFilterSettings()).Clone();
        document.AutoSplit = (AutoSplit ?? new AutoSplitSettings()).Clone();
        document.LocationAlign = (LocationAlign ?? new ViewLocationAlignSettings()).Clone();
        document.DynamicCrop = (DynamicCrop ?? new ViewDynamicCropSettings()).Clone();
        document.Images = new Dictionary<string, ImageViewState>(StringComparer.OrdinalIgnoreCase);
        document.LastApplied = new List<AppliedViewSnapshot>();
        document.Applied = false;
    }
}

/// <summary>工程層級預熱設定，對應產線 VzWarmupOptions。</summary>
public sealed class FlowTemplateWarmupSettings
{
    public bool Enabled { get; set; } = true;
    public int MinRuns { get; set; } = 3;
    public int MaxRuns { get; set; } = 5;
    public double StableRatio { get; set; } = 0.15;

    public void Clamp()
    {
        var options = ToOptions();
        options.Clamp();
        Enabled = options.Enabled;
        MinRuns = options.MinRuns;
        MaxRuns = options.MaxRuns;
        StableRatio = options.StableRatio;
    }

    public VzWarmupOptions ToOptions() => new()
    {
        Enabled = Enabled,
        MinRuns = MinRuns,
        MaxRuns = MaxRuns,
        StableRatio = StableRatio
    };

    public static FlowTemplateWarmupSettings FromOptions(VzWarmupOptions options)
    {
        options ??= new VzWarmupOptions();
        options.Clamp();
        return new FlowTemplateWarmupSettings
        {
            Enabled = options.Enabled,
            MinRuns = options.MinRuns,
            MaxRuns = options.MaxRuns,
            StableRatio = options.StableRatio
        };
    }

    public FlowTemplateWarmupSettings Clone() => new()
    {
        Enabled = Enabled,
        MinRuns = MinRuns,
        MaxRuns = MaxRuns,
        StableRatio = StableRatio
    };
}

/// <summary>模板套用後可能需要的外部權重提示。</summary>
public sealed class FlowTemplateExternalWeightHint
{
    public string Kind { get; set; } = "";
    public string NodeDisplayName { get; set; } = "";
    public string Message { get; set; } = "";
}

/// <summary>模板清單項目。</summary>
public sealed class FlowTemplateListItem
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required bool BuiltIn { get; init; }
    public string? FilePath { get; init; }
    public string KindText => BuiltIn ? "內建" : "自訂";
}

/// <summary>套用模板前的覆蓋說明。</summary>
public sealed class FlowTemplateOverwritePreview
{
    public bool IsExistingProject { get; init; }
    public IReadOnlyList<string> Items { get; init; } = Array.Empty<string>();
    public string Summary { get; init; } = "";
}

/// <summary>套用模板的結果。</summary>
public sealed class FlowTemplateApplyResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public string? BackupPath { get; init; }
    public IReadOnlyList<string> ExternalWeightWarnings { get; init; } = Array.Empty<string>();
}

/// <summary>既有標註遇到模板類別變更時的處理方式。</summary>
public enum FlowTemplateClassPolicy
{
    /// <summary>保留既有類別與遮罩索引，只新增模板有、工程還沒有的類別。</summary>
    KeepExistingAndAddMissing,
    /// <summary>依使用者確認的對應表改寫遮罩索引，再套用模板類別。</summary>
    ApplyConfirmedMapping
}

/// <summary>單一舊類別要對到哪個新類別。NewId 為 0 表示這個舊類別的像素改成背景。</summary>
public sealed class FlowTemplateClassMapEntry
{
    public byte OldId { get; set; }
    public string OldName { get; set; } = "";
    public byte NewId { get; set; }
    public string NewName { get; set; } = "";
}

/// <summary>某個既有節點的類別衝突與建議對應表。</summary>
public sealed class FlowTemplateClassConflict
{
    public string NodeId { get; set; } = "";
    public string NodeDisplayName { get; set; } = "";
    public string TypeId { get; set; } = "";
    public List<string> ExistingClasses { get; set; } = new();
    public List<string> TemplateClasses { get; set; } = new();
    public List<FlowTemplateClassMapEntry> SuggestedMapping { get; set; } = new();
}

/// <summary>套用模板的額外選項。</summary>
public sealed class FlowTemplateApplyOptions
{
    public bool BackupExisting { get; set; } = true;
    public FlowTemplateClassPolicy ClassPolicy { get; set; } = FlowTemplateClassPolicy.KeepExistingAndAddMissing;
    /// <summary>節點識別碼到已確認對應表。只有 ApplyConfirmedMapping 時使用。</summary>
    public Dictionary<string, List<FlowTemplateClassMapEntry>> ConfirmedMappings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>還原套用前備份的結果。</summary>
public sealed class FlowTemplateRestoreResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public string? BackupPath { get; init; }
}
