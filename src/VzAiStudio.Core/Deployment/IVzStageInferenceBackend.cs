namespace VzAiStudio.Core.Deployment;

/// <summary>單一分割階段的推論請求。</summary>
public sealed class VzStageInferenceRequest
{
    /// <summary>階段識別碼。</summary>
    public string StageId { get; set; } = "";

    /// <summary>階段定義。</summary>
    public VzPipelineStageSpec Stage { get; set; } = new();

    /// <summary>已解開的權重完整路徑。測試後端可忽略。</summary>
    public string WeightsPath { get; set; } = "";

    /// <summary>輸入影像。</summary>
    public VzImageBuffer Image { get; set; } = null!;

    /// <summary>唯讀結構。</summary>
    public VzModelManifest Manifest { get; set; } = new();

    /// <summary>目前可調參數。</summary>
    public VzModelRuntimeConfig Config { get; set; } = new();

    /// <summary>實際裝置。</summary>
    public VzDeviceMode ResolvedDevice { get; set; } = VzDeviceMode.Cpu;

    /// <summary>是否使用 FP16。</summary>
    public bool UseFp16 { get; set; }
}

/// <summary>單一分割階段的推論輸出。</summary>
public sealed class VzStageInferenceOutput
{
    /// <summary>是否成功。</summary>
    public bool Success { get; set; }

    /// <summary>失敗時的繁中說明。</summary>
    public string Message { get; set; } = "";

    /// <summary>類別遮罩，長度 = Width × Height。</summary>
    public byte[] ClassMask { get; set; } = [];

    /// <summary>每像素分數，可空白；空白時由遮罩推成 1。</summary>
    public float[] Scores { get; set; } = [];

    /// <summary>遮罩寬。</summary>
    public int Width { get; set; }

    /// <summary>遮罩高。</summary>
    public int Height { get; set; }

    /// <summary>耗時毫秒。</summary>
    public double ElapsedMs { get; set; }
}

/// <summary>
/// 可替換的階段推論後端。預設串接既有 NativeSegmentationBridge；
/// 單元測試可注入確定性後端，完整驗證多段管線而不依賴 GPU 或原生 DLL。
/// </summary>
public interface IVzStageInferenceBackend
{
    /// <summary>對單一階段執行分割推論。</summary>
    VzStageInferenceOutput Infer(VzStageInferenceRequest request);
}
