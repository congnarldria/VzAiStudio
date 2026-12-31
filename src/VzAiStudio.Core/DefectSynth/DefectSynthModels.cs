namespace VzAiStudio.Core.DefectSynth;

/// <summary>缺陷種類：牙傷（灰階螺紋）或紅鏽（彩色鏽水）。</summary>
public enum DefectSynthKind
{
    Auto = 0,
    ThreadDamage = 1,
    Rust = 2
}

/// <summary>挑圖狀態。只有 Kept 會被匯入或匯出。</summary>
public enum DefectSynthReviewDecision
{
    Pending = 0,
    Kept = 1,
    Rejected = 2
}

/// <summary>單張 OK 圖的生成工作。</summary>
public sealed class DefectSynthJob
{
    public string OkImagePath { get; set; } = "";
    public DefectSynthKind RequestedKind { get; set; } = DefectSynthKind.Auto;
    public string? LocateMaskPath { get; set; }
    public int Seed { get; set; } = 1;
}

/// <summary>看圖模型對 OK 圖的判斷。</summary>
public sealed class DefectSynthAdvice
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public string ObjectName { get; set; } = "螺絲";
    public DefectSynthKind SuggestedKind { get; set; } = DefectSynthKind.ThreadDamage;
    public string RegionName { get; set; } = "牙紋區";
    /// <summary>建議框，像素座標 x,y,w,h。後續會轉成不規則實心遮罩，不會直接當矩形標註。</summary>
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string RawText { get; set; } = "";
}

/// <summary>一張生成結果（含遮罩與合成標記）。</summary>
public sealed class DefectSynthSample
{
    public string Id { get; set; } = "";
    public string SourceOkPath { get; set; } = "";
    public string GeneratedImagePath { get; set; } = "";
    public string MaskPngPath { get; set; } = "";
    public string MaskVzrlePath { get; set; } = "";
    public string OverlayPath { get; set; } = "";
    public string MetadataPath { get; set; } = "";
    public DefectSynthKind Kind { get; set; }
    public string ClassName { get; set; } = "";
    public DefectSynthReviewDecision Decision { get; set; } = DefectSynthReviewDecision.Pending;
    public bool IsSynthetic { get; set; } = true;
}

/// <summary>一次批次生成的工作階段清單。</summary>
public sealed class DefectSynthSessionDocument
{
    public string Format { get; set; } = "vzsynth";
    public int FormatVersion { get; set; } = 1;
    public string OutputDirectory { get; set; } = "";
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public List<DefectSynthSample> Samples { get; set; } = [];
}

/// <summary>寫入每張合成圖旁的 metadata，方便與真實 NG 區分。</summary>
public sealed class DefectSynthMetadata
{
    public string Format { get; set; } = "vzsynth-meta";
    public int FormatVersion { get; set; } = 1;
    public bool Synthetic { get; set; } = true;
    public string Prefix { get; set; } = DefectSynthPaths.SyntheticFilePrefix;
    public string Kind { get; set; } = "";
    public string ClassName { get; set; } = "";
    public string SourceOkFileName { get; set; } = "";
    public string Generator { get; set; } = "VzAiStudio.DefectSynth";
    public string InpaintModel { get; set; } = "stable-diffusion-v1-5/stable-diffusion-inpainting";
    public string? LoraPath { get; set; }
    public string AdviceRegion { get; set; } = "";
    public string Subtype { get; set; } = "";
    public string Prompt { get; set; } = "";
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>真實缺陷樣本（影像＋遮罩），供 LoRA 訓練。</summary>
public sealed class DefectSynthLabeledSample
{
    public string ImagePath { get; set; } = "";
    public string MaskPath { get; set; } = "";
    public DefectSynthKind Kind { get; set; }
}

public sealed class DefectSynthGenerateResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public DefectSynthSessionDocument? Session { get; set; }
}

public sealed class DefectSynthImportResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public int ImportedCount { get; set; }
}

public sealed class DefectSynthExportResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public string ExchangeDirectory { get; set; } = "";
    public int ExportedCount { get; set; }
}
