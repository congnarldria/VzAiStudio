namespace VzAiStudio.Core.Detection;

/// <summary>檢測標注工具。</summary>
public enum DetectionTool
{
    /// <summary>自由框：滑鼠斜拉矩形。</summary>
    FreeBox = 0,

    /// <summary>標準框：點選放置固定寬高矩形。</summary>
    StandardBox = 1,

    /// <summary>不學習區畫筆（共用分割遮罩結構）。</summary>
    IgnoreBrush = 2,

    /// <summary>智能標注前景點。</summary>
    SmartForeground = 3,

    /// <summary>智能標注背景點。</summary>
    SmartBackground = 4,

    /// <summary>選取／移動既有框。</summary>
    Select = 5,

    /// <summary>平移畫布。</summary>
    Pan = 6
}

/// <summary>檢測網路。對齊 3.3 簡單／中等／複雜三重網路。</summary>
public enum DetectionArchitecture
{
    /// <summary>簡單：輕量單尺度。</summary>
    Simple = 0,

    /// <summary>中等：雙尺度。</summary>
    Medium = 1,

    /// <summary>複雜：多尺度 FPN，強化小目標檢出。</summary>
    Complex = 2,

    /// <summary>YOLO11n：官方 COCO 預訓練，LibTorch 載入 TorchScript 後微調。</summary>
    Yolo11n = 3,

    /// <summary>YOLO11s：官方 COCO 預訓練，LibTorch 載入 TorchScript 後微調。</summary>
    Yolo11s = 4,

    /// <summary>RT-DETR-R18：官方 COCO 預訓練，LibTorch 載入 TorchScript 後微調。</summary>
    RtDetrR18 = 5,

    /// <summary>D-FINE-N：官方 COCO 預訓練，LibTorch 載入 TorchScript 後微調。</summary>
    DFineN = 6
}

/// <summary>檢測架構輔助：辨識 DETR 系與權重檔名。</summary>
public static class DetectionArchitectureHelper
{
    public static bool IsDetrFamily(DetectionArchitecture architecture) =>
        architecture is DetectionArchitecture.RtDetrR18 or DetectionArchitecture.DFineN;

    public static bool IsDetrFamily(string? architecture)
    {
        if (string.IsNullOrWhiteSpace(architecture))
            return false;
        var a = architecture.Trim().Replace("-", "").Replace("_", "").ToLowerInvariant();
        return a is "rtdetrr18" or "rtdetr" or "dfinen" or "dfine";
    }

    public static string WireName(DetectionArchitecture architecture) => architecture.ToString();
}

/// <summary>影像標注狀態。</summary>
public enum DetectionImageStatus
{
    Unlabeled = 0,
    Ok = 1,
    Ng = 2
}

/// <summary>P2-1：檢測 CNN 速度／精度三檔預設（高速／均衡／高精度），對應原生不同骨幹寬度、深度與建議解析度。</summary>
public enum DetectionSpeedPreset
{
    /// <summary>高速：輕量 0.5× 基礎通道寬度與較小建議解析度（256），適合高速節拍與純 CPU 推論。</summary>
    Fast = 0,
    /// <summary>均衡（預設）：維持標準通道寬度與解析度，與既有模型 100% 向後相容。</summary>
    Balanced = 1,
    /// <summary>高精度：1.5× 基礎通道寬度＋雙段特徵細化殘差區塊與較高建議解析度（640），強化小缺陷檢出與定位。</summary>
    HighPrecision = 2
}

/// <summary>檢測速度／精度三檔預設的字串轉換、中文化說明與建議參數套用工具。</summary>
public static class DetectionSpeedPresetHelper
{
    /// <summary>轉成寫入原生 JSON 與 model-meta.json 的標準鍵名。</summary>
    public static string ToWireName(DetectionSpeedPreset preset) => preset switch
    {
        DetectionSpeedPreset.Fast => "fast",
        DetectionSpeedPreset.HighPrecision => "high_precision",
        _ => "balanced"
    };

    /// <summary>解析中繼檔或組態字串；缺失或未知值一律回退 Balanced，確保舊模型零破壞。</summary>
    public static DetectionSpeedPreset ParseOrDefault(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return DetectionSpeedPreset.Balanced;
        var norm = raw.Trim().Replace("-", "").Replace(" ", "").ToLowerInvariant();
        return norm switch
        {
            "fast" or "speed" or "高速" => DetectionSpeedPreset.Fast,
            "high_precision" or "highprecision" or "hp" or "高精度" => DetectionSpeedPreset.HighPrecision,
            _ => DetectionSpeedPreset.Balanced
        };
    }

    /// <summary>介面顯示名稱（繁體中文）。</summary>
    public static string DisplayName(DetectionSpeedPreset preset) => preset switch
    {
        DetectionSpeedPreset.Fast => "高速",
        DetectionSpeedPreset.HighPrecision => "高精度",
        _ => "均衡（預設）"
    };

    /// <summary>介面簡短說明文字。</summary>
    public static string Description(DetectionSpeedPreset preset) => preset switch
    {
        DetectionSpeedPreset.Fast =>
            "輕量骨幹（0.5× 通道寬度）、建議最大邊長 256、批次 8，純 CPU 推論最快，適合高速產線節拍。",
        DetectionSpeedPreset.HighPrecision =>
            "加寬骨幹（1.5× 通道寬度）＋雙段殘差細化區塊、建議最大邊長 640、批次 2，提升小目標檢出與框選精度。",
        _ =>
            "標準骨幹（1.0× 通道寬度）、建議最大邊長 512、批次 4，兼顧速度與精度並完全相容既有模型。"
    };

    /// <summary>各檔位建議代表輸入邊長（用於未指定影像尺寸或對照測試）。</summary>
    public static int DefaultInputSize(DetectionSpeedPreset preset) => preset switch
    {
        DetectionSpeedPreset.Fast => 256,
        DetectionSpeedPreset.HighPrecision => 384,
        _ => 320
    };

    /// <summary>一鍵套用檔位建議訓練參數，套用後仍允許使用者手動微調。</summary>
    public static void ApplyPreset(DetectionTrainConfig config, DetectionSpeedPreset preset)
    {
        config.SpeedPreset = preset;
        config.CustomInputWidth = null;
        config.CustomInputHeight = null;
        switch (preset)
        {
            case DetectionSpeedPreset.Fast:
                config.MaxSide = 256;
                config.BatchSize = 8;
                config.HighPrecision = false;
                break;
            case DetectionSpeedPreset.HighPrecision:
                config.MaxSide = 640;
                config.BatchSize = 2;
                config.HighPrecision = false;
                break;
            default:
                config.MaxSide = 512;
                config.BatchSize = 4;
                config.HighPrecision = false;
                break;
        }
    }
}
