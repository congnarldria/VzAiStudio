using System.IO;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.Core.Training;

// 這些型別獨立成檔，供 VzAiStudio.Runtime 以同一份原始碼編入產線 SDK。

/// <summary>幾何增強（9 項）。</summary>
public sealed class GeometryAugmentConfig
{
    public bool FlipVertical { get; set; }
    public bool FlipHorizontal { get; set; }
    public bool Rotate90 { get; set; }
    public bool Rotate180 { get; set; }
    public bool CropOverflow { get; set; }
    public bool SlightRotate { get; set; }
    public bool ShiftVertical { get; set; }
    public bool ShiftHorizontal { get; set; }
    public bool Scale { get; set; }
    public bool Distort { get; set; }

    public GeometryAugmentConfig Clone() => (GeometryAugmentConfig)MemberwiseClone();
}

/// <summary>圖像預處理增強（6 項）。</summary>
public sealed class PreprocessAugmentConfig
{
    public double Lighting { get; set; }
    public double Contrast { get; set; }
    public double Noise { get; set; }
    public double Sharpen { get; set; }
    public double ColorFilter { get; set; }
    public double LightingGradient { get; set; }

    public PreprocessAugmentConfig Clone() => (PreprocessAugmentConfig)MemberwiseClone();
}

/// <summary>單一類別的特徵閾值。</summary>
public sealed class ClassFeatureThreshold
{
    public byte ClassId { get; set; }
    public bool Enabled { get; set; }
    public int MinArea { get; set; }
    public int MaxArea { get; set; } = int.MaxValue;
    public double MinLongSide { get; set; }
    public double MaxLongSide { get; set; } = double.MaxValue;
    public double MinShortSide { get; set; }
    public double MaxShortSide { get; set; } = double.MaxValue;
}

/// <summary>
/// 分割像素如何判定類別。
/// ArgMax：先取機率最高的類別，若最高者是背景或未達像素門檻則視為背景。工作站與格式版本 2 預設用這個。
/// ClassProbabilityThreshold：前景類別只要自身機率達到像素門檻就算該類，不必贏過背景。格式版本 1 預設用這個。
/// 小模型若前景最高只有 0.41、背景 0.63，ArgMax 找不到個體，類別機率門檻在門檻 ≤ 0.41 時仍會出框。
/// </summary>
public enum SegmentationLabelDecisionMode
{
    /// <summary>argmax：每個像素取機率最高的類別，再套像素門檻。</summary>
    ArgMax = 0,
    /// <summary>類別機率門檻：前景類別機率 ≥ 像素門檻即成立，可與背景機率同時偏高。</summary>
    ClassProbabilityThreshold = 1
}

/// <summary>測試／推理與閾值參數。</summary>
public sealed class SegmentationInferConfig
{
    public int BatchSize { get; set; } = 1;
    public InferMode InferMode { get; set; } = InferMode.FastStart;
    public double PixelThreshold { get; set; } = 0.5;
    public double RegionThreshold { get; set; } = 0.5;
    /// <summary>
    /// 分割判定方式。預設 <see cref="SegmentationLabelDecisionMode.ArgMax"/>，與工作站及格式版本 2 現行行為相同。
    /// </summary>
    public SegmentationLabelDecisionMode LabelDecisionMode { get; set; } = SegmentationLabelDecisionMode.ArgMax;
    public ComputeDeviceMode DeviceMode { get; set; } = ComputeDeviceMode.Auto;
    public int CpuThreads { get; set; }
    public bool PreferCuda { get; set; } = true;
    public bool StableTransform { get; set; }
    public List<ClassFeatureThreshold> FeatureThresholds { get; set; } = new();

    // ===== P0-1 連通域後處理與缺陷過濾（預設全部不啟用，舊專案行為不變） =====

    /// <summary>連通域前的形態學運算（預設 None）。</summary>
    public SegmentationMorphologyOperation MorphologyOperation { get; set; } = SegmentationMorphologyOperation.None;

    /// <summary>形態學結構元素半徑（像素），0 代表不套用。</summary>
    public int MorphologyRadius { get; set; }

    /// <summary>全域最小面積（像素），0 代表不限。</summary>
    public int MinArea { get; set; }

    /// <summary>全域最大面積（像素），0 代表不限。</summary>
    public int MaxArea { get; set; }

    /// <summary>連通域內平均信心下限，0 代表不限。</summary>
    public double MinMeanConfidence { get; set; }

    /// <summary>長寬比（長邊／短邊）下限，0 代表不限。</summary>
    public double MinAspectRatio { get; set; }

    /// <summary>長寬比（長邊／短邊）上限，0 代表不限。</summary>
    public double MaxAspectRatio { get; set; }

    /// <summary>區域與周圍背景環平均灰階差下限，0 代表不限；未提供原圖灰階時略過。</summary>
    public double MinBackgroundGrayDiff { get; set; }

    /// <summary>是否在疊圖與清單上顯示「已過濾」區域（只影響顯示，不影響判定）。</summary>
    public bool ShowFilteredRegions { get; set; } = true;
    public AutoSplitSettings AutoSplit { get; set; } = new();

    public void Clamp()
    {
        BatchSize = Math.Clamp(BatchSize, 1, 512);
        PixelThreshold = Math.Clamp(PixelThreshold, 0, 1);
        RegionThreshold = Math.Clamp(RegionThreshold, 0, 1);
        FeatureThresholds ??= new List<ClassFeatureThreshold>();
        if (!Enum.IsDefined(MorphologyOperation))
            MorphologyOperation = SegmentationMorphologyOperation.None;
        if (!Enum.IsDefined(LabelDecisionMode))
            LabelDecisionMode = SegmentationLabelDecisionMode.ArgMax;
        MorphologyRadius = Math.Clamp(MorphologyRadius, 0, 64);
        MinArea = Math.Max(0, MinArea);
        MaxArea = Math.Max(0, MaxArea);
        MinMeanConfidence = double.IsNaN(MinMeanConfidence) ? 0 : Math.Clamp(MinMeanConfidence, 0, 1);
        MinAspectRatio = double.IsNaN(MinAspectRatio) ? 0 : Math.Max(0, MinAspectRatio);
        MaxAspectRatio = double.IsNaN(MaxAspectRatio) ? 0 : Math.Max(0, MaxAspectRatio);
        MinBackgroundGrayDiff = double.IsNaN(MinBackgroundGrayDiff) ? 0 : Math.Clamp(MinBackgroundGrayDiff, 0, 255);
        AutoSplit ??= new AutoSplitSettings();
        if (InferMode == InferMode.FastStart)
            BatchSize = Math.Max(1, BatchSize);
        CpuThreads = CpuThreads <= 0 ? 0 : Math.Clamp(CpuThreads, 1, 256);
        if (!PreferCuda && DeviceMode == ComputeDeviceMode.Auto)
            DeviceMode = ComputeDeviceMode.Cpu;
    }

    /// <summary>推論數值精度模式（Default 沿用 InferMode；Auto/Fp16 在 CUDA 啟用 FP16，CPU 一律回退 FP32）。</summary>
    public InferencePrecisionMode PrecisionMode { get; set; } = InferencePrecisionMode.Default;

    /// <summary>極速判定模式：僅於裝置端計算 OK/NG、缺陷面積與外接框，不拷貝整張 float32 機率熱圖回主記憶體。</summary>
    public bool FastDecisionMode { get; set; }

    /// <summary>極速判定模式下視為 NG 的最小缺陷像素總面積（預設 1）。</summary>
    public int MinDefectArea { get; set; } = 1;

    /// <summary>切片／多段推論時是否啟用批次一次前向（預設 true，大幅壓低多塊推論延遲）。</summary>
    public bool UseBatchedTileInference { get; set; } = true;

    /// <summary>是否請求 FP16；實際是否啟用由裝置決策決定，CPU 一律關閉。</summary>
    public bool UseFp16 => PrecisionMode switch
    {
        InferencePrecisionMode.Fp32 => false,
        InferencePrecisionMode.Auto or InferencePrecisionMode.Fp16 => true,
        _ => InferMode == InferMode.UltraFast
    };

    public string InferModeHonestyNote =>
        "未連結 TensorRT。快速啟動＝批次 1／FP32；極速推理（高精度）＝較大批次／FP32；極速推理＝較大批次，且僅 CUDA 才用 FP16。CPU 一律 float32。";
}

/// <summary>單輪訓練曲線點。</summary>
public sealed class TrainingCurvePoint
{
    public int Epoch { get; set; }
    public double Loss { get; set; }
    public double PixelRecall { get; set; }
    public double PixelPrecision { get; set; }
    public double ElapsedMs { get; set; }
    /// <summary>該輪驗證集損失（無驗證集時為 null）。</summary>
    public double? ValLoss { get; set; }
    /// <summary>該輪驗證集前景 Dice（無驗證集時為 null）。</summary>
    public double? ValDice { get; set; }
    /// <summary>該輪實際套用的學習率（舊曲線無此欄位時為 null）。</summary>
    public double? LearningRate { get; set; }
    /// <summary>召回率是否可計算。舊曲線沒有此欄位時視為可計算。</summary>
    public bool PixelRecallAvailable { get; set; } = true;
    /// <summary>精確率是否可計算。舊曲線沒有此欄位時視為可計算。</summary>
    public bool PixelPrecisionAvailable { get; set; } = true;
    /// <summary>召回率無法計算時的原因。</summary>
    public string PixelRecallUnavailableReason { get; set; } = "";
    /// <summary>精確率無法計算時的原因。</summary>
    public string PixelPrecisionUnavailableReason { get; set; } = "";
    /// <summary>驗證集像素召回率（無驗證集時為 null）。</summary>
    public double? ValPixelRecall { get; set; }
    /// <summary>驗證集像素精確率（無驗證集時為 null）。</summary>
    public double? ValPixelPrecision { get; set; }
    /// <summary>驗證集召回率是否可計算。</summary>
    public bool? ValPixelRecallAvailable { get; set; }
    /// <summary>驗證集精確率是否可計算。</summary>
    public bool? ValPixelPrecisionAvailable { get; set; }
}

/// <summary>閾值後的區域。</summary>
public sealed class PredictedRegion
{
    public byte ClassId { get; set; }
    public int Area { get; set; }
    public double LongSide { get; set; }
    public double ShortSide { get; set; }
    public double Score { get; set; }
    public int MinX { get; set; }
    public int MinY { get; set; }
    public int MaxX { get; set; }
    public int MaxY { get; set; }
    public List<int> PixelIndices { get; set; } = new();

    /// <summary>長寬比＝外接框長邊／短邊。</summary>
    public double AspectRatio { get; set; } = 1;

    /// <summary>區域平均灰階（未提供原圖灰階時為 -1）。</summary>
    public double MeanGray { get; set; } = -1;

    /// <summary>與周圍背景環的平均灰階差絕對值（未計算時為 -1）。</summary>
    public double BackgroundGrayDiff { get; set; } = -1;

    /// <summary>被過濾的繁體中文原因（有效區域為空字串）。</summary>
    public string FilterReason { get; set; } = "";
}

/// <summary>閾值引擎輸出。</summary>
public sealed class ThresholdApplyResult
{
    public ushort[] Mask { get; set; } = [];
    public List<PredictedRegion> Regions { get; set; } = new();

    /// <summary>被後處理過濾掉的區域（含繁體中文 FilterReason），供 UI 如實顯示「已過濾」。</summary>
    public List<PredictedRegion> FilteredRegions { get; set; } = new();

    /// <summary>啟用背景灰階差但未取得原圖灰階而略過該條件時為 true。</summary>
    public bool BackgroundGrayDiffSkipped { get; set; }
}

/// <summary>訓練樣本（已解碼緩衝）。</summary>
public sealed class SegmentationTrainSample
{
    public string ImageId { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public int Channels { get; set; } = 3;
    public byte[] Image { get; set; } = [];
    public ushort[] Label { get; set; } = [];
    public byte[] Focus { get; set; } = [];
    public byte[] Ignore { get; set; } = [];
    public byte[]? ReferenceImage { get; set; }
}

/// <summary>單一實例分割結果：類別、分數、原圖框與二值遮罩。</summary>
public sealed class SegmentationInstanceMask
{
    public int ClassId { get; set; }
    public float Score { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public float Width { get; set; }
    public float Height { get; set; }
    public int MaskWidth { get; set; }
    public int MaskHeight { get; set; }
    public int MaskArea { get; set; }
    public byte[] Mask { get; set; } = [];
}

/// <summary>機率圖。</summary>
public sealed class ProbabilityMap
{
    public int Width { get; set; }
    public int Height { get; set; }
    public int NumClasses { get; set; }
    public float[] Scores { get; set; } = []; // [c, y, x]
    public double ElapsedMs { get; set; }

    /// <summary>實例分割的逐缺陷遮罩。語意分割路徑維持空清單。</summary>
    public List<SegmentationInstanceMask> Instances { get; set; } = [];

    public float At(int c, int x, int y) => Scores[(c * Height + y) * Width + x];
}

/// <summary>P0-1 分割後處理形態學運算種類。</summary>
public enum SegmentationMorphologyOperation
{
    /// <summary>不套用。</summary>
    None = 0,
    /// <summary>開運算（先腐蝕再膨脹），去除孤立雜點。</summary>
    Open = 1,
    /// <summary>閉運算（先膨脹再腐蝕），補齊細縫。</summary>
    Close = 2,
    /// <summary>先開後閉。</summary>
    OpenThenClose = 3,
    /// <summary>先閉後開。</summary>
    CloseThenOpen = 4
}
