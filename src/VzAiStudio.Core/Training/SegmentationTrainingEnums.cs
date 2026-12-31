namespace VzAiStudio.Core.Training;

/// <summary>基準通道。</summary>
public enum ChannelMode
{
    Color = 0,
    Grayscale = 1
}

/// <summary>訓練模式。</summary>
public enum TrainMode
{
    /// <summary>常規訓練：從頭開始。</summary>
    Regular = 0,

    /// <summary>增量訓練：從既有權重接續。</summary>
    Incremental = 1,

    /// <summary>中斷續訓：載入權重、優化器與曲線，從停下的 epoch 接續。</summary>
    Resume = 2
}

/// <summary>分割模型架構。</summary>
public enum SegmentationArchitecture
{
    SmallDefect = 0,
    Comprehensive = 1,
    Contrast = 2,

    /// <summary>YOLO11n-seg：官方 COCO 實例分割預訓練，LibTorch 載入 TorchScript 後微調。</summary>
    Yolo11nSeg = 3,

    /// <summary>YOLO11s-seg：官方 COCO 實例分割預訓練，LibTorch 載入 TorchScript 後微調。</summary>
    Yolo11sSeg = 4,

    /// <summary>RF-DETR-Seg Nano：實例分割，輸入 312。</summary>
    RfDetrSegNano = 5,

    /// <summary>RF-DETR-Seg Small：實例分割，輸入 384。</summary>
    RfDetrSegSmall = 6,

    /// <summary>RF-DETR-Seg Medium：實例分割，輸入 432。</summary>
    RfDetrSegMedium = 7,

    /// <summary>RF-DETR-Seg Large：實例分割，輸入 504。</summary>
    RfDetrSegLarge = 8,

    /// <summary>RF-DETR-Seg XLarge：實例分割，輸入 624。</summary>
    RfDetrSegXLarge = 9,

    /// <summary>RF-DETR-Seg 2XLarge：實例分割，輸入 768。</summary>
    RfDetrSeg2XLarge = 10
}

/// <summary>精度等級模式。</summary>
public enum PrecisionLevelMode
{
    AutoRecommend = 0,
    Manual = 1
}

/// <summary>推理模式。未連結 TensorRT，僅以批次／FP16／穩定變換誠實對應。CPU 上一律 float32。</summary>
public enum InferMode
{
    FastStart = 0,
    UltraFastHighPrecision = 1,
    UltraFast = 2
}

/// <summary>
/// 運算裝置。無顯卡／CPU 是一等公民路徑，後續階段沿用。
/// Auto：有可用 CUDA 就用 CUDA，否則自動改用 CPU。
/// Cuda：無可用顯卡時誠實失敗，不假裝用 GPU。
/// Cpu：強制 CPU，即使機器有顯卡也可切換驗證。
/// </summary>
public enum ComputeDeviceMode
{
    Auto = 0,
    Cuda = 1,
    Cpu = 2
}

/// <summary>資料劃分方式。</summary>
public enum DatasetSplitMode
{
    Ratio = 0,
    Count = 1,
    ClassBalance = 2
}

/// <summary>混淆矩陣範圍篩選。</summary>
public enum ConfusionScope
{
    All = 0,
    NameSearch = 1,
    ViewTag = 2,
    ImageTag = 3,
    TrainSet = 4,
    TestSet = 5
}

/// <summary>混淆矩陣層級。</summary>
public enum ConfusionLevel
{
    Image = 0,
    Region = 1
}

/// <summary>混淆矩陣顯示模式。</summary>
public enum ConfusionDisplayMode
{
    Count = 0,
    Probability = 1
}

/// <summary>推論數值精度模式。CPU 端一律強制回退 FP32。</summary>
public enum InferencePrecisionMode
{
    /// <summary>沿用 InferMode 預設規則（FastStart=FP32，UltraFast=CUDA FP16）。</summary>
    Default = 0,
    /// <summary>自動最佳精度：CUDA 上自動啟用 FP16，CPU 上自動回退 FP32。</summary>
    Auto = 1,
    /// <summary>請求 FP16 半精度（僅 CUDA 生效，CPU 自動回退 FP32 並回傳繁體中文提示）。</summary>
    Fp16 = 2,
    /// <summary>強制使用 FP32 單精度。</summary>
    Fp32 = 3
}

/// <summary>學習率排程模式。</summary>
public enum LrScheduleMode
{
    /// <summary>餘弦退火排程（預設，支援線性暖身與最低學習率比例）。</summary>
    CosineAnnealing = 0,

    /// <summary>固定學習率（每輪維持基礎學習率不衰減）。</summary>
    Constant = 1
}
