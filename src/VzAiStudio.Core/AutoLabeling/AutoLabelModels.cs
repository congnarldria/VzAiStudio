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
    /// <summary>本地可用（本機分割模型、本機自動像素標記、本機 Ollama）。</summary>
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

    /// <summary>模型授權名稱（依 2026-12-30 廠內自用規範，所有模型皆須明確記錄授權）。</summary>
    public string License { get; set; } = "";

    /// <summary>選用的 repo 外部權重目錄（例如 D:\Models\AutoLabel\...）。</summary>
    public string ExternalWeightsPath { get; set; } = "";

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
    public const string LocalMmGroundingDinoId = "local-mm-grounding-dino";
    public const string LocalYoloe26Id = "local-yoloe-26";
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
                DisplayName = "自動像素標記（免訓練，CPU）",
                Category = AutoLabelSourceCategory.LocalAvailable,
                CategoryDisplayName = GetCategoryDisplayName(AutoLabelSourceCategory.LocalAvailable),
                PurposeDescription = "自動像素標記（免訓練，CPU）：不用先訓練模型，直接用 CPU 找出這張圖中顏色或明暗與周圍不同的區域，沿著邊緣產生綠色遮罩草稿。按下「接受草稿」才會寫入標註，接受後仍可用筆刷修改。",
                RequiresInternet = false,
                SupportsPixelIrregularMask = true,
                SupportsServerRelay = true,
                DefaultEndpoint = "local://feature-mask",
                DefaultModelName = "adaptive-contrast-mask"
            },
            new()
            {
                Id = LocalOllamaVisionId,
                DisplayName = "本機 Ollama 視覺模型（Qwen3-VL／Qwen3.5）",
                Category = AutoLabelSourceCategory.LocalAvailable,
                CategoryDisplayName = GetCategoryDisplayName(AutoLabelSourceCategory.LocalAvailable),
                PurposeDescription = "本機 Ollama 視覺模型（預設 qwen3-vl:8b-instruct，備援 qwen3.5:9b 關閉推理模式，亦相容舊版 qwen2.5vl:7b）：全程本機輸出缺陷框（支援 0～1000 相對座標與絕對像素），再由 SAM 2.1／MobileSAM，或在框內自動像素標記來產生不規則遮罩，零雲端流量。",
                RequiresInternet = false,
                SupportsPixelIrregularMask = true,
                SupportsServerRelay = true,
                DefaultEndpoint = "http://127.0.0.1:11434",
                DefaultModelName = AiGatewaySettingsDocument.DefaultOllamaModel,
                License = "Apache-2.0"
            },
            new()
            {
                Id = LocalMmGroundingDinoId,
                DisplayName = "本機開放詞彙檢測：MM-Grounding-DINO",
                Category = AutoLabelSourceCategory.LocalAvailable,
                CategoryDisplayName = GetCategoryDisplayName(AutoLabelSourceCategory.LocalAvailable),
                PurposeDescription = "本機開放詞彙檢測（MM-Grounding-DINO，Apache-2.0）：以文字描述找出未知類別或新缺陷候選框，再交由 SAM 轉成像素遮罩；權重置於 repo 外部 D:\\Models\\AutoLabel\\MM-Grounding-DINO。",
                RequiresInternet = false,
                SupportsPixelIrregularMask = true,
                SupportsServerRelay = true,
                DefaultEndpoint = "local://open-vocab/mm-grounding-dino",
                DefaultModelName = "mm-grounding-dino-large",
                License = "Apache-2.0",
                ExternalWeightsPath = @"D:\Models\AutoLabel\MM-Grounding-DINO"
            },
            new()
            {
                Id = LocalYoloe26Id,
                DisplayName = "本機開放詞彙／視覺提示檢測：YOLOE-26",
                Category = AutoLabelSourceCategory.LocalAvailable,
                CategoryDisplayName = GetCategoryDisplayName(AutoLabelSourceCategory.LocalAvailable),
                PurposeDescription = "本機開放詞彙與視覺範例檢測（YOLOE-26，AGPL-3.0）：支援文字提示與以圖找圖（框一個缺陷範例找出同類缺陷），再交由 SAM 精修遮罩；權重置於 repo 外部 D:\\Models\\AutoLabel\\YOLOE-26。",
                RequiresInternet = false,
                SupportsPixelIrregularMask = true,
                SupportsServerRelay = true,
                DefaultEndpoint = "local://open-vocab/yoloe-26",
                DefaultModelName = "yoloe-26l-seg",
                License = "AGPL-3.0",
                ExternalWeightsPath = @"D:\Models\AutoLabel\YOLOE-26"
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
                PurposeDescription = "雲端免付費預標：預設端點 OpenRouter，也可改成自訂 OpenAI 相容 Base URL。視覺模型依類別名稱回傳缺陷框，再由 SAM 轉成不規則遮罩草稿，或在框內自動像素標記疑似異常區。須自備 API 金鑰；影像會送出本機。模型名稱請自行填寫。",
                RequiresInternet = true,
                SupportsPixelIrregularMask = true,
                SupportsServerRelay = false,
                DefaultEndpoint = "https://openrouter.ai/api/v1",
                DefaultModelName = ""
            },
            new()
            {
                Id = OpenRouterPaidId,
                DisplayName = "OpenRouter（付費進階模型）",
                Category = AutoLabelSourceCategory.CloudPaid,
                CategoryDisplayName = GetCategoryDisplayName(AutoLabelSourceCategory.CloudPaid),
                PurposeDescription = "雲端付費預標：預設端點 OpenRouter，也可改成 xAI、OpenAI 或自架的 OpenAI 相容服務。流程與免付費相同：模型只回傳缺陷框，遮罩來自 SAM，或在框內自動像素標記。須自備 API 金鑰，呼叫可能產生費用。模型名稱請自行填寫。",
                RequiresInternet = true,
                SupportsPixelIrregularMask = true,
                SupportsServerRelay = false,
                DefaultEndpoint = "https://openrouter.ai/api/v1",
                DefaultModelName = ""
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

    /// <summary>只存在記憶體。磁碟上的金鑰由 CloudVisionKeyStore 以 DPAPI 保存，不寫進此 JSON。</summary>
    [JsonIgnore]
    public string OpenRouterApiKey { get; set; } = "";

    /// <summary>測試可把金鑰目錄指到暫存資料夾；正式執行使用 %LOCALAPPDATA%\VzAiStudio。</summary>
    [JsonIgnore]
    public string? KeyDirectory { get; set; }

    public const string DefaultOllamaModel = "qwen3-vl:8b-instruct";

    public string OllamaEndpoint { get; set; } = "http://127.0.0.1:11434";
    public string OllamaModel { get; set; } = DefaultOllamaModel;
    public string CloudBaseUrl { get; set; } = DefaultCloudBaseUrl;
    public string CloudFreeModel { get; set; } = "";
    public string CloudPaidModel { get; set; } = "";
    public int CloudTimeoutSeconds { get; set; } = 90;
    public int CloudRetryCount { get; set; } = 2;
    public int CloudRetryDelayMs { get; set; } = 800;
    public int CloudMaxSide { get; set; } = CloudVisionImageEncoder.DefaultMaxSide;

    public const string DefaultCloudBaseUrl = "https://openrouter.ai/api/v1";
    public const string SuggestedFreeModels = "google/gemma-4-31b-it:free、google/gemma-4-26b-a4b-it:free";
    public const string SuggestedPaidModels = "google/gemini-helium、google/gemini-4-carbon、anthropic/claude-sonnet-5.6、openai/gpt-6.3-astra、openai/gpt-6.2-sol、x-ai/grok-4.7";

    public string ResolveCloudModel(string providerId) =>
        string.Equals(providerId, AutoLabelProviderCatalog.OpenRouterPaidId, StringComparison.OrdinalIgnoreCase)
            ? (CloudPaidModel ?? "").Trim()
            : (CloudFreeModel ?? "").Trim();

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
        OllamaModel = string.IsNullOrWhiteSpace(OllamaModel) ? DefaultOllamaModel : OllamaModel.Trim();
        CloudBaseUrl = string.IsNullOrWhiteSpace(CloudBaseUrl) ? DefaultCloudBaseUrl : CloudBaseUrl.Trim();
        CloudFreeModel = (CloudFreeModel ?? "").Trim();
        CloudPaidModel = (CloudPaidModel ?? "").Trim();
        if (CloudTimeoutSeconds < 5 || CloudTimeoutSeconds > 600)
            CloudTimeoutSeconds = 90;
        CloudRetryCount = Math.Clamp(CloudRetryCount, 0, 5);
        if (CloudRetryDelayMs < 10 || CloudRetryDelayMs > 10_000)
            CloudRetryDelayMs = 800;
        if (CloudMaxSide < 64 || CloudMaxSide > 4096)
            CloudMaxSide = CloudVisionImageEncoder.DefaultMaxSide;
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
        KeyDirectory = KeyDirectory,
        OllamaEndpoint = OllamaEndpoint,
        OllamaModel = OllamaModel,
        CloudBaseUrl = CloudBaseUrl,
        CloudFreeModel = CloudFreeModel,
        CloudPaidModel = CloudPaidModel,
        CloudTimeoutSeconds = CloudTimeoutSeconds,
        CloudRetryCount = CloudRetryCount,
        CloudRetryDelayMs = CloudRetryDelayMs,
        CloudMaxSide = CloudMaxSide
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
        var dir = VzAiStudio.Runtime.StudioAppPaths.UserHome();
        return Path.Combine(dir, "ai-gateway-settings.json");
    }

    public static string DefaultHardwareLogPath()
    {
        var dir = VzAiStudio.Runtime.StudioAppPaths.LogsDirectory();
        return Path.Combine(dir, "ai-gateway-hardware.log");
    }

    public static AiGatewaySettingsDocument Load(string? path = null, string? keyDirectory = null)
    {
        var file = path ?? DefaultSettingsPath();
        try
        {
            if (!File.Exists(file))
            {
                var empty = new AiGatewaySettingsDocument { KeyDirectory = keyDirectory };
                empty.OpenRouterApiKey = CloudVisionKeyStore.TryLoad(keyDirectory) ?? "";
                return empty;
            }

            var json = File.ReadAllText(file);
            var doc = JsonSerializer.Deserialize<AiGatewaySettingsDocument>(json, JsonOptions)
                ?? new AiGatewaySettingsDocument();
            doc.KeyDirectory = keyDirectory;
            MigratePlaintextKey(json, doc, file);
            doc.OpenRouterApiKey = CloudVisionKeyStore.TryLoad(doc.KeyDirectory) ?? "";
            doc.Clamp();
            return doc;
        }
        catch
        {
            return new AiGatewaySettingsDocument { KeyDirectory = keyDirectory };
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
        if (!string.IsNullOrWhiteSpace(doc.OpenRouterApiKey))
            CloudVisionKeyStore.Save(doc.OpenRouterApiKey, doc.KeyDirectory);
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(doc, JsonOptions));
        File.Move(tmp, file, overwrite: true);
    }

    /// <summary>舊版把金鑰明文寫在 JSON。讀到後改存 DPAPI，並立刻重寫設定檔去掉明文。</summary>
    private static void MigratePlaintextKey(string json, AiGatewaySettingsDocument doc, string settingsFile)
    {
        try
        {
            using var parsed = JsonDocument.Parse(json);
            if (!parsed.RootElement.TryGetProperty("OpenRouterApiKey", out var keyEl) &&
                !parsed.RootElement.TryGetProperty("openRouterApiKey", out keyEl))
                return;
            var plain = keyEl.ValueKind == JsonValueKind.String ? keyEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(plain))
                return;
            if (!CloudVisionKeyStore.HasKey(doc.KeyDirectory))
                CloudVisionKeyStore.Save(plain, doc.KeyDirectory);
            doc.OpenRouterApiKey = "";
            var rewritten = JsonSerializer.Deserialize<AiGatewaySettingsDocument>(json, JsonOptions) ?? doc;
            rewritten.OpenRouterApiKey = "";
            rewritten.Clamp();
            File.WriteAllText(settingsFile, JsonSerializer.Serialize(rewritten, JsonOptions));
        }
        catch
        {
            // 遷移失敗時不把金鑰內容寫進日誌。
        }
    }
}
