using VzAiStudio.Core.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VzAiStudio.Sdk;

/// <summary>硬體探測結果，供產線程式判斷目前能否使用 CUDA 或必須走 CPU。</summary>
public sealed class VzHardwareStatus
{
    /// <summary>是否已成功載入唯一原生 DLL <c>VzAiStudio.Native</c>。</summary>
    public bool NativeDllLoaded { get; set; }

    /// <summary>原生引擎是否連結 LibTorch。</summary>
    public bool LibTorchLinked { get; set; }

    /// <summary>CUDA 是否可用。</summary>
    public bool CudaAvailable { get; set; }

    /// <summary>是否偵測到 nvcuda.dll／libcuda。</summary>
    public bool NvCudaPresent { get; set; }

    /// <summary>GPU 名稱。無顯卡時為空字串。</summary>
    public string GpuName { get; set; } = "";

    /// <summary>可用 GPU 數量。</summary>
    public int GpuCount { get; set; }

    /// <summary>依目前選項解析後的預設裝置，通常為 CPU 或 CUDA。</summary>
    public string DefaultDevice { get; set; } = "CPU";

    /// <summary>實際會使用的 CPU 執行緒數。</summary>
    public int CpuThreads { get; set; }

    /// <summary>LibTorch 版本字串。未連結時為空。</summary>
    public string TorchVersion { get; set; } = "";

    /// <summary>繁體中文狀態說明。</summary>
    public string Message { get; set; } = "";
}

/// <summary>分割／非監督／斑點／測量輸出的區域。</summary>
public sealed class VzRegionResult
{
    /// <summary>類別名稱。非監督分割可為空或「缺陷」。</summary>
    public string ClassName { get; set; } = "";

    /// <summary>面積（像素）。</summary>
    public double Area { get; set; }

    /// <summary>長邊。</summary>
    public double LongSide { get; set; }

    /// <summary>短邊。</summary>
    public double ShortSide { get; set; }

    /// <summary>外接矩形左上 X。</summary>
    public double X { get; set; }

    /// <summary>外接矩形左上 Y。</summary>
    public double Y { get; set; }

    /// <summary>外接矩形寬。</summary>
    public double Width { get; set; }

    /// <summary>外接矩形高。</summary>
    public double Height { get; set; }

    /// <summary>分數。</summary>
    public double Score { get; set; }

    /// <summary>輪廓點，格式為 [x,y] 陣列。</summary>
    public List<double[]> Contour { get; set; } = new();
}

/// <summary>檢測／定位／裝配／幾何匹配／VLM 框。</summary>
public sealed class VzBoxResult
{
    /// <summary>類別名稱。</summary>
    public string ClassName { get; set; } = "";

    /// <summary>左上 X。</summary>
    public double X { get; set; }

    /// <summary>左上 Y。</summary>
    public double Y { get; set; }

    /// <summary>寬。</summary>
    public double Width { get; set; }

    /// <summary>高。</summary>
    public double Height { get; set; }

    /// <summary>分數。</summary>
    public double Score { get; set; }

    /// <summary>角度（度）。</summary>
    public double AngleDeg { get; set; }

    /// <summary>縮放。幾何匹配使用；其他工具預設 1。</summary>
    public double Scale { get; set; } = 1;
}

/// <summary>OCR 或讀碼文字結果。</summary>
public sealed class VzTextResult
{
    /// <summary>辨識字串。</summary>
    public string Text { get; set; } = "";

    /// <summary>格式或類別，例如 QR、Code128。</summary>
    public string Format { get; set; } = "";

    /// <summary>左上 X。</summary>
    public double X { get; set; }

    /// <summary>左上 Y。</summary>
    public double Y { get; set; }

    /// <summary>寬。</summary>
    public double Width { get; set; }

    /// <summary>高。</summary>
    public double Height { get; set; }

    /// <summary>分數。</summary>
    public double Score { get; set; }
}

/// <summary>分類／非監督分類／EL 異常分數。</summary>
public sealed class VzClassificationResult
{
    /// <summary>預測類別。</summary>
    public string ClassName { get; set; } = "";

    /// <summary>分數或信心。</summary>
    public double Score { get; set; }

    /// <summary>OK／NG／類別名等判定文字。</summary>
    public string Judgment { get; set; } = "";
}

/// <summary>單一流程節點結果。</summary>
public sealed class VzNodeResult
{
    /// <summary>節點識別碼。</summary>
    public string NodeId { get; set; } = "";

    /// <summary>節點顯示名稱。</summary>
    public string NodeName { get; set; } = "";

    /// <summary>工具類型 TypeId。</summary>
    public string ToolType { get; set; } = "";

    /// <summary>Completed／Skipped／Failed。</summary>
    public VzNodeStatus Status { get; set; }

    /// <summary>耗時（毫秒）。</summary>
    public double ElapsedMs { get; set; }

    /// <summary>失敗原因或誠實略過說明。</summary>
    public string ErrorOrNote { get; set; } = "";

    /// <summary>區域結果。</summary>
    public List<VzRegionResult> Regions { get; set; } = new();

    /// <summary>框結果。</summary>
    public List<VzBoxResult> Boxes { get; set; } = new();

    /// <summary>文字結果。</summary>
    public List<VzTextResult> Texts { get; set; } = new();

    /// <summary>分類結果。</summary>
    public List<VzClassificationResult> Classifications { get; set; } = new();

    /// <summary>節點層級判定：OK／NG／Unknown。</summary>
    public string NodeJudgment { get; set; } = "Unknown";
}

/// <summary>最終綜合判定。</summary>
public sealed class VzJudgmentResult
{
    /// <summary>OK／NG／Unknown。</summary>
    public string Verdict { get; set; } = "Unknown";

    /// <summary>是否為 OK。</summary>
    public bool IsOk { get; set; }

    /// <summary>判定原因（繁中）。</summary>
    public string Reason { get; set; } = "";

    /// <summary>觸發的規則或最終類別名稱。</summary>
    public string RuleName { get; set; } = "";

    /// <summary>觸發判定的節點識別碼。</summary>
    public List<string> TriggeredNodeIds { get; set; } = new();
}

/// <summary>
/// 一次推理的完整結果。可序列化為 JSON，方便產線 LOG 或 MES 對接。
/// </summary>
public sealed class VzInferenceResult
{
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    }.WithFiniteNumbers();

    private static readonly JsonSerializerOptions CompactJsonOptions = new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    }.WithFiniteNumbers();

    /// <summary>執行是否成功。CUDA 無顯卡、輸入無效、已釋放後呼叫都會是 false。</summary>
    public bool Ok { get; set; }

    /// <summary>失敗時的繁體中文錯誤。</summary>
    public string ErrorMessage { get; set; } = "";

    /// <summary>呼叫端要求的裝置：Auto／CUDA／CPU。</summary>
    public string RequestedDevice { get; set; } = "Auto";

    /// <summary>實際使用裝置：CPU、CUDA 或 GPU 名稱。</summary>
    public string ResolvedDevice { get; set; } = "CPU";

    /// <summary>裝置說明，含無顯卡自動改用 CPU 的訊息。</summary>
    public string DeviceMessage { get; set; } = "";

    /// <summary>是否使用 FP16。CPU 路徑必為 false。</summary>
    public bool UsedFp16 { get; set; }

    /// <summary>總耗時（毫秒）。</summary>
    public double TotalElapsedMs { get; set; }

    /// <summary>影像寬。</summary>
    public int ImageWidth { get; set; }

    /// <summary>影像高。</summary>
    public int ImageHeight { get; set; }

    /// <summary>輸入通道數（1 或 3）。</summary>
    public int Channels { get; set; }

    /// <summary>各節點結果，依流程拓撲順序。</summary>
    public List<VzNodeResult> Nodes { get; set; } = new();

    /// <summary>最終綜合判定。</summary>
    public VzJudgmentResult Judgment { get; set; } = new();

    /// <summary>序列化為 JSON。</summary>
    /// <param name="indented">是否縮排。預設 true。</param>
    public string ToJson(bool indented = true) =>
        JsonSerializer.Serialize(this, indented ? JsonOptions : CompactJsonOptions);

    /// <summary>從 JSON 還原結果。</summary>
    public static VzInferenceResult FromJson(string json) =>
        JsonSerializer.Deserialize<VzInferenceResult>(json, JsonOptions)
        ?? throw new InvalidOperationException("無法解析推理結果 JSON。");
}
