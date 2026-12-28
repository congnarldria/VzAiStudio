namespace VzAiStudio.Core.Deployment;

/// <summary>非分割模組的推論輸出。</summary>
public sealed class VzModuleInferenceOutput
{
    /// <summary>是否成功。</summary>
    public bool Success { get; set; }

    /// <summary>失敗時的繁中說明。</summary>
    public string Message { get; set; } = "";

    /// <summary>OK 或 NG。</summary>
    public string Verdict { get; set; } = "OK";

    /// <summary>原生回傳 JSON。</summary>
    public string Json { get; set; } = "";

    /// <summary>耗時毫秒。</summary>
    public double ElapsedMs { get; set; }

    /// <summary>可轉成產線缺陷／框的結果。</summary>
    public List<VzDefectRegion> Regions { get; set; } = [];
}

/// <summary>分類、檢測、定位、OCR、裝配、非監督模組的推論後端。</summary>
public interface IVzModuleInferenceBackend
{
    /// <summary>對單一非分割階段執行推論。</summary>
    VzModuleInferenceOutput Infer(VzStageInferenceRequest request);
}
