using VzAiStudio.Core.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VzAiStudio.Core.AutoLabeling;

/// <summary>
/// AI 標註來源四大分類。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AutoLabelSourceCategory
{
    /// <summary>本地可用（本機分割模型、本機特徵貼邊、本機 Ollama）。</summary>
    LocalAvailable = 0,

    /// <summary>遠端我的主機（內網 AI 標註閘道 Server）。</summary>
    RemoteMyServer = 1,

    /// <summary>上網免付費（例如 OpenRouter 免費模型）。</summary>
    CloudFree = 2,

    /// <summary>上網付費（例如 OpenRouter 付費進階模型）。</summary>
    CloudPaid = 3
}

/// <summary>
/// 單一 AI 標註來源描述。每一項都必須附帶繁體中文用途說明，方便現場挑選時理解適用場景。
/// </summary>
public sealed class AutoLabelProviderDescriptor
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public AutoLabelSourceCategory Category { get; set; } = AutoLabelSourceCategory.LocalAvailable;
    public string CategoryDisplayName { get; set; } = "本地可用";

    /// <summary>繁體中文用途與適用場景說明。</summary>
    public string PurposeDescription { get; set; } = "";

    public bool RequiresInternet { get; set; }
    public bool SupportsPixelIrregularMask { get; set; }
    public bool SupportsServerRelay { get; set; }
    public string DefaultEndpoint { get; set; } = "";
    public string DefaultModelName { get; set; } = "";

    /// <summary>下拉選單顯示文字。</summary>
    [JsonIgnore]
    public string ComboDisplayText =>
        $"[{CategoryDisplayName}] {DisplayName}" + (SupportsPixelIrregularMask ? "（不規則遮罩）" : "（輔助／分類）");
}

/// <summary>
/// 內建 AI 標註來源目錄：完整涵蓋四大類，並固定將 OpenRouter 排在雲端清單第一位。
/// </summary>
public static class AutoLabelProviderCatalog
{
    public const string LocalSegmentationModelId = "local-segmentation-model";
    public const string LocalEdgeFeatureMaskId = "local-edge-feature-mask";
    public const string LocalOllamaVisionId = "local-ollama-vision";
    public const string RemoteLanGatewayId = "remote-lan-gateway";
    public const string OpenRouterFreeId = "openrouter-free";
    public const string OpenRouterPaidId = "openrouter-paid";

    public static string GetCategoryDisplayName(AutoLabelSourceCategory category) => category switch
    {
        AutoLabelSourceCategory.LocalAvailable => "本地可用",
        AutoLabelSourceCategory.RemoteMyServer => "遠端我的主機",
        AutoLabelSourceCategory.CloudFree => "上網免付費",
        AutoLabelSourceCategory.CloudPaid => "上網付費",
        _ => "本地可用"
    };

    /// <summary>
    /// 取得預設 AI 來源完整清單。雲端免付費與付費皆將 OpenRouter 置頂。
    /// </summary>
    public static IReadOnlyList<AutoLabelProviderDescriptor> GetDefaultProviders()
    {
        return new List<AutoLabelProviderDescriptor>
        {
            new()
            {
                Id = LocalSegmentationModelId,
                DisplayName = "本機分割模型預標（VzAiStudio）",
                Category = AutoLabelSourceCategory.LocalAvailable,
                CategoryDisplayName = GetCategoryDisplayName(AutoLabelSourceCategory.LocalAvailable),
                PurposeDescription = "本機分割模型預標：直接呼叫本專案已訓練的專用分割模型，輸出貼合瑕疵邊緣的像素級不規則遮罩，最適合產線生鏽、牙傷等缺陷半自動與批量預標。",
                RequiresInternet = false,
                SupportsPixelIrregularMask = true,
                SupportsServerRelay = true,
                DefaultEndpoint = "local://segmentation",
                DefaultModelName = "project-segmentation"
            },
            new()
            {
                Id = LocalEdgeFeatureMaskId,
                DisplayName = "本機特徵貼邊預標（免訓練草稿）",
                Category = AutoLabelSourceCategory.LocalAvailable,
                CategoryDisplayName = GetCategoryDisplayName(AutoLabelSourceCategory.LocalAvailable),
                PurposeDescription = "本機特徵貼邊預標：不需先訓練模型、純 CPU 即可即時依色差／灰階異常與輪廓產生像素級不規則遮罩草稿，適合首批快速起手標註與疑似缺陷初篩。",
                RequiresInternet = false,
                SupportsPixelIrregularMask = true,
                SupportsServerRelay = true,
                DefaultEndpoint = "local://feature-mask",
                DefaultModelName = "adaptive-contrast-mask"
            },
            new()
            {
                Id = LocalOllamaVisionId,
                DisplayName = "本機 Ollama 視覺模型",
                Category = AutoLabelSourceCategory.LocalAvailable,
                CategoryDisplayName = GetCategoryDisplayName(AutoLabelSourceCategory.LocalAvailable),
                PurposeDescription = "本機 Ollama 視覺模型：適合圖檔分類、文字 OCR 與大範圍初篩，不適合精細像素級不規則分割；需主機 VRAM／RAM 達標才允許啟動。",
                RequiresInternet = false,
                SupportsPixelIrregularMask = false,
                SupportsServerRelay = true,
                DefaultEndpoint = "http://127.0.0.1:11434",
                DefaultModelName = "qwen2.5vl:7b"
            },
            new()
            {
                Id = RemoteLanGatewayId,
                DisplayName = "遠端我的主機（內網 AI 標註閘道）",
                Category = AutoLabelSourceCategory.RemoteMyServer,
                CategoryDisplayName = GetCategoryDisplayName(AutoLabelSourceCategory.RemoteMyServer),
                PurposeDescription = "遠端我的主機：產線無外網機台透過內網 IP 連回主機借用算力或由主機代轉雲端 API；只回傳不規則遮罩資料，圖片算完即釋放不留存於主機硬碟。",
                RequiresInternet = false,
                SupportsPixelIrregularMask = true,
                SupportsServerRelay = true,
                DefaultEndpoint = "http://192.168.1.100:5890",
                DefaultModelName = "lan-gateway"
            },
            new()
            {
                Id = OpenRouterFreeId,
                DisplayName = "OpenRouter（免費視覺／輔助模型）",
                Category = AutoLabelSourceCategory.CloudFree,
                CategoryDisplayName = GetCategoryDisplayName(AutoLabelSourceCategory.CloudFree),
                PurposeDescription = "OpenRouter 雲端免費模型（雲端首選）：適合遠端多模態輔助、圖檔分類與文字說明，支援 API Key 與經由內網主機代轉給無外網產線機台；不直接輸出精細像素級不規則遮罩。",
                RequiresInternet = true,
                SupportsPixelIrregularMask = false,
                SupportsServerRelay = true,
                DefaultEndpoint = "https://openrouter.ai/api/v1",
                DefaultModelName = "google/gemma-3-27b-it:free"
            },
            new()
            {
                Id = OpenRouterPaidId,
                DisplayName = "OpenRouter（付費進階模型）",
                Category = AutoLabelSourceCategory.CloudPaid,
                CategoryDisplayName = GetCategoryDisplayName(AutoLabelSourceCategory.CloudPaid),
                PurposeDescription = "OpenRouter 雲端付費模型（付費首選）：可呼叫高階多模態與邏輯模型協助複雜影像初篩、分類與參數建議，需填入 API Key，並支援透過內網主機轉派。",
                RequiresInternet = true,
                SupportsPixelIrregularMask = false,
                SupportsServerRelay = true,
                DefaultEndpoint = "https://openrouter.ai/api/v1",
                DefaultModelName = "anthropic/claude-sonnet-4"
            }
        };
    }

    /// <summary>僅回傳雲端來源（保證 OpenRouter 排在第一位）。</summary>
    public static IReadOnlyList<AutoLabelProviderDescriptor> GetCloudProviders() =>
        GetDefaultProviders()
            .Where(p => p.Category is AutoLabelSourceCategory.CloudFree or AutoLabelSourceCategory.CloudPaid)
            .ToList();

    public static AutoLabelProviderDescriptor? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        return GetDefaultProviders().FirstOrDefault(p => string.Equals(p.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// 內網 AI 標註閘道目前執行身分。
/// </summary>
public enum AiGatewayRuntimeRole
{
    /// <summary>僅本機模式（未啟用 Server，也未連上遠端主機）。</summary>
    LocalOnly = 0,

    /// <summary>本機正在執行內網 AI 標註主機（Server）。</summary>
    ServerRunning = 1,

    /// <summary>目前為產線端（Client），已連上遠端主機。</summary>
    ClientConnected = 2,

    /// <summary>已勾選啟動 Server，但因真機硬體配置不足由防呆略過啟動。</summary>
    LocalOnlyBlockedByHardware = 3
}

/// <summary>
/// 內網 AI 標註主機／連線設定檔（存於 AppDataLocalVzAiStudioai-gateway-settings.json，絕不碰 recent-projects.json）。
/// </summary>
public sealed class AiGatewaySettingsDocument
{
    public bool AutoStartServerOnLaunch { get; set; }
    public int ServerPort { get; set; } = 5890;
    public string ServerBindHost { get; set; } = "0.0.0.0";

    /// <summary>是否要求具備可用 CUDA GPU 才啟動 Server（預設 false，讓純 CPU 機器在記憶體足夠時也可服務輕量分割預標；若勾選則無 GPU 直接由防呆略過）。</summary>
    public bool RequireGpuForServer { get; set; }

    /// <summary>啟動 Server 所需最低系統可用 RAM（MB）。</summary>
    public double MinSystemAvailableRamMb { get; set; } = 1536;

    /// <summary>啟用 GPU 檢查或載入本機大模型所需最低剩餘 VRAM（MB）。</summary>
    public double MinGpuFreeVramMb { get; set; } = 2048;

    public bool EnableClientMode { get; set; }
    public string RemoteServerUrl { get; set; } = "http://192.168.1.100:5890";
    public string SelectedProviderId { get; set; } = AutoLabelProviderCatalog.LocalSegmentationModelId;
    public string OpenRouterApiKey { get; set; } = "";
    public string OllamaEndpoint { get; set; } = "http://127.0.0.1:11434";

    public void Clamp()
    {
        if (ServerPort < 1024 || ServerPort > 65535)
            ServerPort = 5890;
        if (string.IsNullOrWhiteSpace(ServerBindHost))
            ServerBindHost = "0.0.0.0";
        if (MinSystemAvailableRamMb < 256)
            MinSystemAvailableRamMb = 256;
        if (MinGpuFreeVramMb < 256)
            MinGpuFreeVramMb = 256;
        RemoteServerUrl = (RemoteServerUrl ?? "").Trim();
        OpenRouterApiKey = (OpenRouterApiKey ?? "").Trim();
        OllamaEndpoint = string.IsNullOrWhiteSpace(OllamaEndpoint) ? "http://127.0.0.1:11434" : OllamaEndpoint.Trim();
        if (string.IsNullOrWhiteSpace(SelectedProviderId))
            SelectedProviderId = AutoLabelProviderCatalog.LocalSegmentationModelId;
    }

    public AiGatewaySettingsDocument Clone() => new()
    {
        AutoStartServerOnLaunch = AutoStartServerOnLaunch,
        ServerPort = ServerPort,
        ServerBindHost = ServerBindHost,
        RequireGpuForServer = RequireGpuForServer,
        MinSystemAvailableRamMb = MinSystemAvailableRamMb,
        MinGpuFreeVramMb = MinGpuFreeVramMb,
        EnableClientMode = EnableClientMode,
        RemoteServerUrl = RemoteServerUrl,
        SelectedProviderId = SelectedProviderId,
        OpenRouterApiKey = OpenRouterApiKey,
        OllamaEndpoint = OllamaEndpoint
    };
}

/// <summary>
/// 讀寫 AppDataLocalVzAiStudioai-gateway-settings.json，不影響任何專案檔或 recent-projects.json。
/// </summary>
public static class AiGatewaySettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    }.WithFiniteNumbers();

    public static string DefaultSettingsPath()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VzAiStudio");
        return Path.Combine(dir, "ai-gateway-settings.json");
    }

    public static string DefaultHardwareLogPath()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VzAiStudio",
            "logs");
        return Path.Combine(dir, "ai-gateway-hardware.log");
    }

    public static AiGatewaySettingsDocument Load(string? path = null)
    {
        var file = path ?? DefaultSettingsPath();
        try
        {
            if (!File.Exists(file))
                return new AiGatewaySettingsDocument();
            var json = File.ReadAllText(file);
            var doc = JsonSerializer.Deserialize<AiGatewaySettingsDocument>(json, JsonOptions)
                ?? new AiGatewaySettingsDocument();
            doc.Clamp();
            return doc;
        }
        catch
        {
            return new AiGatewaySettingsDocument();
        }
    }

    public static void Save(AiGatewaySettingsDocument doc, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        doc.Clamp();
        var file = path ?? DefaultSettingsPath();
        var dir = Path.GetDirectoryName(file);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(doc, JsonOptions));
        File.Move(tmp, file, overwrite: true);
    }
}
