using VzAiStudio.Core.Decision;
using VzAiStudio.Core.Pipeline;

namespace VzAiStudio.Core.Deployment;

/// <summary>流程階段種類。</summary>
public enum VzPipelineStageKind
{
    /// <summary>分割推論。</summary>
    Segmentation = 0,

    /// <summary>依上游遮罩裁切檢視小圖。</summary>
    CropView = 1,

    /// <summary>目標檢測。</summary>
    Detection = 2,

    /// <summary>分類。</summary>
    Classification = 3,

    /// <summary>定位。</summary>
    Location = 4,

    /// <summary>字元辨識。</summary>
    Ocr = 5,

    /// <summary>裝配檢查。</summary>
    AssemblyCheck = 6,

    /// <summary>非監督異常檢測（非監督分類）。</summary>
    UnsupervisedAnomaly = 7,

    /// <summary>非監督分割。</summary>
    UnsupervisedSegmentation = 8
}

/// <summary>正規化常數。屬於 manifest 唯讀結構。</summary>
public sealed class VzNormalizationConstants
{
    /// <summary>各通道平均。</summary>
    public double[] Mean { get; set; } = [0.485, 0.456, 0.406];

    /// <summary>各通道標準差。</summary>
    public double[] Std { get; set; } = [0.229, 0.224, 0.225];

    /// <summary>是否先除以 255。</summary>
    public bool ScaleToUnit { get; set; } = true;

    /// <summary>深層複製。</summary>
    public VzNormalizationConstants Clone() => new()
    {
        Mean = (Mean ?? []).ToArray(),
        Std = (Std ?? []).ToArray(),
        ScaleToUnit = ScaleToUnit
    };

    /// <summary>比較兩組正規化常數是否相同。</summary>
    public bool EqualsConstants(VzNormalizationConstants? other)
    {
        if (other is null)
            return false;
        if (ScaleToUnit != other.ScaleToUnit)
            return false;
        return SequenceEqual(Mean, other.Mean) && SequenceEqual(Std, other.Std);
    }

    private static bool SequenceEqual(double[]? a, double[]? b)
    {
        a ??= [];
        b ??= [];
        if (a.Length != b.Length)
            return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (Math.Abs(a[i] - b[i]) > 1e-12)
                return false;
        }

        return true;
    }
}

/// <summary>類別清單項目。</summary>
public sealed class VzModelClassSpec
{
    /// <summary>類別編號。</summary>
    public int Id { get; set; }

    /// <summary>類別名稱。</summary>
    public string Name { get; set; } = "";
}

/// <summary>流程階段定義。屬於 manifest 唯讀結構。</summary>
public sealed class VzPipelineStageSpec
{
    /// <summary>階段識別碼。</summary>
    public string Id { get; set; } = "";

    /// <summary>階段種類。</summary>
    public VzPipelineStageKind Kind { get; set; } = VzPipelineStageKind.Segmentation;

    /// <summary>顯示名稱。</summary>
    public string Name { get; set; } = "";

    /// <summary>權重檔名（相對於 weights/）。裁切階段可空白。</summary>
    public string WeightsFile { get; set; } = "";

    /// <summary>此階段骨幹。空白時沿用 manifest 全域骨幹。</summary>
    public string Backbone { get; set; } = "";

    /// <summary>此階段輸入通道數。0 代表沿用全域。</summary>
    public int InputChannels { get; set; }

    /// <summary>此階段類別清單。空白時沿用全域。</summary>
    public List<VzModelClassSpec> Classes { get; set; } = new();

    /// <summary>裁切階段要鎖定的上游類別名稱。</summary>
    public string CropClassName { get; set; } = "";

    /// <summary>裁切階段要鎖定的上游類別編號。</summary>
    public int? CropClassId { get; set; }

    /// <summary>裁切來源階段識別碼。空白代表最近一次分割結果。</summary>
    public string SourceStageId { get; set; } = "";
}

/// <summary>
/// .vzmodel 內的 manifest.json。格式版本、建立時間與唯讀結構規格都放在這裡。
/// </summary>
public sealed class VzModelManifest
{
    /// <summary>格式識別，固定 vzmodel-pack。</summary>
    public string Format { get; set; } = VzModelPackager.FormatId;

    /// <summary>封裝格式版本。</summary>
    public int FormatVersion { get; set; } = VzModelPackager.FormatVersion;

    /// <summary>產品名稱。</summary>
    public string Product { get; set; } = "VzAiStudio";

    /// <summary>誠實聲明：VzAiStudio 專用格式，不能被其他軟體載入。</summary>
    public string CompatibilityNote { get; set; } = VzModelPackager.CompatibilityNote;

    /// <summary>建立時間（UTC）。</summary>
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>骨幹架構。</summary>
    public string Backbone { get; set; } = "StandardUNet";

    /// <summary>輸入通道數。</summary>
    public int InputChannels { get; set; } = 3;

    /// <summary>類別清單。</summary>
    public List<VzModelClassSpec> Classes { get; set; } = new();

    /// <summary>類別數量（含背景時由呼叫端自行決定是否計入）。</summary>
    public int ClassCount { get; set; }

    /// <summary>訓練正規化常數。</summary>
    public VzNormalizationConstants Normalization { get; set; } = new();

    /// <summary>訓練時輸入寬。</summary>
    public int TrainInputWidth { get; set; } = 256;

    /// <summary>訓練時輸入高。</summary>
    public int TrainInputHeight { get; set; } = 256;

    /// <summary>流程階段定義。</summary>
    public List<VzPipelineStageSpec> Stages { get; set; } = new();

    /// <summary>訓練資料來源與授權；舊封裝沒有此欄位。</summary>
    public VzAiStudio.Runtime.VzTrainingProvenance? TrainingData { get; set; }

    /// <summary>深層複製。</summary>
    public VzModelManifest Clone() => new()
    {
        Format = Format,
        FormatVersion = FormatVersion,
        Product = Product,
        CompatibilityNote = CompatibilityNote,
        CreatedUtc = CreatedUtc,
        Backbone = Backbone,
        InputChannels = InputChannels,
        Classes = Classes.Select(c => new VzModelClassSpec { Id = c.Id, Name = c.Name }).ToList(),
        ClassCount = ClassCount,
        Normalization = Normalization.Clone(),
        TrainInputWidth = TrainInputWidth,
        TrainInputHeight = TrainInputHeight,
        Stages = Stages.Select(CloneStage).ToList(),
        TrainingData = TrainingData?.Clone()
    };

    private static VzPipelineStageSpec CloneStage(VzPipelineStageSpec s) => new()
    {
        Id = s.Id,
        Kind = s.Kind,
        Name = s.Name,
        WeightsFile = s.WeightsFile,
        Backbone = s.Backbone,
        InputChannels = s.InputChannels,
        Classes = s.Classes.Select(c => new VzModelClassSpec { Id = c.Id, Name = c.Name }).ToList(),
        CropClassName = s.CropClassName,
        CropClassId = s.CropClassId,
        SourceStageId = s.SourceStageId
    };
}

/// <summary>ROI 範圍。寬或高為 0 代表使用整張圖。</summary>
public sealed class VzRoiRect
{
    /// <summary>左上 X。</summary>
    public int X { get; set; }

    /// <summary>左上 Y。</summary>
    public int Y { get; set; }

    /// <summary>寬。</summary>
    public int Width { get; set; }

    /// <summary>高。</summary>
    public int Height { get; set; }

    /// <summary>是否啟用。</summary>
    public bool Enabled => Width > 0 && Height > 0;

    /// <summary>複製。</summary>
    public VzRoiRect Clone() => new() { X = X, Y = Y, Width = Width, Height = Height };
}

/// <summary>
/// .vzmodel 內的 runtime_config.json。這些是產線可調參數，可在載入後動態修改並回存。
/// </summary>
public sealed class VzModelRuntimeConfig
{
    /// <summary>裝置模式。</summary>
    public VzDeviceMode DeviceMode { get; set; } = VzDeviceMode.Auto;

    /// <summary>GPU 編號。</summary>
    public int GpuIndex { get; set; }

    /// <summary>FP16 極速開關。CPU 路徑會強制關閉。</summary>
    public bool EnableFp16 { get; set; }

    /// <summary>CPU 執行緒模式：auto（實體核心÷CPU 模型數）或 fixed（固定 N）。預設 auto。</summary>
    public string CpuThreadMode { get; set; } = "auto";

    /// <summary>固定模式下的 CPU 執行緒數。自動模式忽略此值。</summary>
    public int CpuThreads { get; set; }

    /// <summary>極速判定模式：略過較重的後處理以換取速度。</summary>
    public bool FastDecisionMode { get; set; }

    /// <summary>推論 Batch Size。</summary>
    public int BatchSize { get; set; } = 1;

    /// <summary>推論輸入寬。</summary>
    public int InputWidth { get; set; } = 256;

    /// <summary>推論輸入高。</summary>
    public int InputHeight { get; set; } = 256;

    /// <summary>水平分段數。</summary>
    public int SplitW { get; set; } = 1;

    /// <summary>垂直分段數。</summary>
    public int SplitH { get; set; } = 1;

    /// <summary>切片重疊像素。</summary>
    public int TileOverlap { get; set; }

    /// <summary>ROI。</summary>
    public VzRoiRect Roi { get; set; } = new();

    /// <summary>後處理腐蝕（正）／膨脹（負）半徑；0 代表不套用。</summary>
    public int MorphologyRadius { get; set; }

    /// <summary>true 代表先腐蝕再膨脹（開運算傾向）；false 且半徑非 0 時做膨脹。</summary>
    public bool MorphologyErodeFirst { get; set; } = true;

    /// <summary>是否填孔。</summary>
    public bool FillHoles { get; set; }

    /// <summary>上游裁切是否啟用旋轉轉正。預設 false。</summary>
    public bool EnableRotationDeskew { get; set; }

    /// <summary>裁切 padding。</summary>
    public int CropPadding { get; set; }

    /// <summary>是否只取最大連通區。</summary>
    public bool CropLargestComponentOnly { get; set; }

    /// <summary>區域層級 AND／OR 過濾樹。</summary>
    public FilterRuleNode? RegionFilter { get; set; }

    /// <summary>整圖綜合判定樹。</summary>
    public FilterRuleNode? ComprehensiveDecision { get; set; }

    /// <summary>格式版本 1 分割判定方式。預設類別機率門檻，維持舊行為。</summary>
    public VzAiStudio.Runtime.VzLabelDecisionMode LabelDecisionMode { get; set; } = VzAiStudio.Runtime.VzLabelDecisionMode.ClassProbabilityThreshold;

    /// <summary>是否保留原生 JSON。預設 true。</summary>
    public bool KeepRawNativeJson { get; set; } = true;

    /// <summary>
    /// 以下欄位若出現在 JSON 且與 manifest 不一致，載入或更新時會視為企圖修改唯讀結構。
    /// 正常產線參數檔不應填寫這些欄位。
    /// </summary>
    public string? Backbone { get; set; }

    /// <summary>若填寫且與 manifest 不同，視為修改唯讀通道數。</summary>
    public int? InputChannels { get; set; }

    /// <summary>若填寫且與 manifest 不同，視為修改唯讀類別數。</summary>
    public int? ClassCount { get; set; }

    /// <summary>若填寫且與 manifest 不同，視為修改唯讀正規化常數。</summary>
    public VzNormalizationConstants? Normalization { get; set; }

    /// <summary>深層複製。</summary>
    public VzModelRuntimeConfig Clone() => new()
    {
        DeviceMode = DeviceMode,
        GpuIndex = GpuIndex,
        EnableFp16 = EnableFp16,
        CpuThreadMode = CpuThreadMode,
        CpuThreads = CpuThreads,
        FastDecisionMode = FastDecisionMode,
        BatchSize = BatchSize,
        InputWidth = InputWidth,
        InputHeight = InputHeight,
        SplitW = SplitW,
        SplitH = SplitH,
        TileOverlap = TileOverlap,
        Roi = Roi.Clone(),
        MorphologyRadius = MorphologyRadius,
        MorphologyErodeFirst = MorphologyErodeFirst,
        FillHoles = FillHoles,
        EnableRotationDeskew = EnableRotationDeskew,
        CropPadding = CropPadding,
        CropLargestComponentOnly = CropLargestComponentOnly,
        RegionFilter = RegionFilter?.Clone(),
        ComprehensiveDecision = ComprehensiveDecision?.Clone(),
        LabelDecisionMode = LabelDecisionMode,
        KeepRawNativeJson = KeepRawNativeJson,
        Backbone = Backbone,
        InputChannels = InputChannels,
        ClassCount = ClassCount,
        Normalization = Normalization?.Clone()
    };

    /// <summary>把可調參數夾到合理範圍。</summary>
    public void Clamp()
    {
        BatchSize = Math.Clamp(BatchSize, 1, 64);
        InputWidth = Math.Clamp(InputWidth, 8, 8192);
        InputHeight = Math.Clamp(InputHeight, 8, 8192);
        SplitW = Math.Clamp(SplitW, 1, 64);
        SplitH = Math.Clamp(SplitH, 1, 64);
        TileOverlap = Math.Max(0, TileOverlap);
        MorphologyRadius = Math.Clamp(MorphologyRadius, 0, 64);
        CropPadding = Math.Max(0, CropPadding);
        GpuIndex = Math.Max(0, GpuIndex);
        CpuThreadMode = string.Equals(CpuThreadMode, "fixed", StringComparison.OrdinalIgnoreCase) ? "fixed" : "auto";
        CpuThreads = CpuThreads < 0 ? 0 : Math.Min(CpuThreads, 256);
        Roi ??= new VzRoiRect();
    }
}

/// <summary>匯出 .vzmodel 所需資料。</summary>
public sealed class VzModelExportRequest
{
    /// <summary>唯讀結構清單。</summary>
    public VzModelManifest Manifest { get; set; } = new();

    /// <summary>產線可調參數。</summary>
    public VzModelRuntimeConfig RuntimeConfig { get; set; } = new();

    /// <summary>權重檔：鍵為檔名，值為位元組。</summary>
    public Dictionary<string, byte[]> Weights { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>允許以評估用途匯出含受限資料的模型。預設 false，一律阻擋。</summary>
    public bool AllowEvaluationOnly { get; set; }
}

/// <summary>單一階段耗時。</summary>
public sealed class VzStageTiming
{
    /// <summary>階段識別碼。</summary>
    public string StageId { get; set; } = "";

    /// <summary>階段名稱。</summary>
    public string StageName { get; set; } = "";

    /// <summary>耗時毫秒。</summary>
    public double ElapsedMs { get; set; }
}

/// <summary>原圖座標系的缺陷區域。</summary>
public sealed class VzDefectRegion
{
    /// <summary>區域識別碼。</summary>
    public string Id { get; set; } = "";

    /// <summary>類別編號。</summary>
    public int ClassId { get; set; }

    /// <summary>類別名稱。</summary>
    public string ClassName { get; set; } = "";

    /// <summary>面積。</summary>
    public double Area { get; set; }

    /// <summary>分數。</summary>
    public double Score { get; set; }

    /// <summary>原圖外接框 X。</summary>
    public double X { get; set; }

    /// <summary>原圖外接框 Y。</summary>
    public double Y { get; set; }

    /// <summary>寬。</summary>
    public double Width { get; set; }

    /// <summary>高。</summary>
    public double Height { get; set; }

    /// <summary>中心 X。</summary>
    public double CenterX { get; set; }

    /// <summary>中心 Y。</summary>
    public double CenterY { get; set; }

    /// <summary>原圖輪廓。</summary>
    public List<FilterPoint> Contour { get; set; } = new();
}

/// <summary>產線推論結果。</summary>
public sealed class VzInspectionResult
{
    /// <summary>是否成功完成推論（與 OK／NG 無關）。</summary>
    public bool Success { get; set; }

    /// <summary>OK 或 NG。</summary>
    public string Verdict { get; set; } = "OK";

    /// <summary>true 代表 NG。</summary>
    public bool IsNg => string.Equals(Verdict, "NG", StringComparison.OrdinalIgnoreCase);

    /// <summary>命中規則識別碼。</summary>
    public List<string> HitRuleIds { get; set; } = new();

    /// <summary>命中規則名稱。</summary>
    public List<string> HitRuleNames { get; set; } = new();

    /// <summary>通過過濾後、已反算回原圖的缺陷。</summary>
    public List<VzDefectRegion> Defects { get; set; } = new();

    /// <summary>各階段耗時。</summary>
    public List<VzStageTiming> StageTimings { get; set; } = new();

    /// <summary>總耗時毫秒。</summary>
    public double TotalElapsedMs { get; set; }

    /// <summary>實際使用的裝置：CPU 或 CUDA。</summary>
    public string ResolvedDevice { get; set; } = "CPU";

    /// <summary>是否使用 FP16。</summary>
    public bool UsedFp16 { get; set; }

    /// <summary>裝置狀態繁中說明。</summary>
    public string DeviceStatusMessage { get; set; } = "";

    /// <summary>解析度或流程警告。</summary>
    public List<string> Warnings { get; set; } = new();

    /// <summary>失敗時的繁中錯誤。</summary>
    public string ErrorMessage { get; set; } = "";

    /// <summary>繁中摘要。</summary>
    public string Message { get; set; } = "";
}
