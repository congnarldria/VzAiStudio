using VzAiStudio.Core.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace VzAiStudio.Core.AutoLabeling;

/// <summary>
/// 內網 AI 標註統一閘道 Client：供產線無外網機台連線至主機查詢健康狀態、來源清單並送圖預標。
/// </summary>
public sealed class AiLabelGatewayClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true
    }.WithFiniteNumbers();

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public AiLabelGatewayClient(HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            _ownsHttp = true;
        }
    }

    public static string NormalizeBaseUrl(string url)
    {
        var trimmed = (url ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(trimmed))
            return "";
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "http://" + trimmed;
        }
        return trimmed;
    }

    public async Task<(bool Ok, AiGatewayHealthResponse? Health, string Message)> CheckHealthAsync(
        string serverBaseUrl,
        CancellationToken ct = default)
    {
        var baseUrl = NormalizeBaseUrl(serverBaseUrl);
        if (string.IsNullOrWhiteSpace(baseUrl))
            return (false, null, "尚未填入遠端主機 IP 或網址。");

        try
        {
            using var resp = await _http.GetAsync($"{baseUrl}/api/health", ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, null, $"遠端主機回應異常（HTTP {(int)resp.StatusCode}）。");

            var health = JsonSerializer.Deserialize<AiGatewayHealthResponse>(body, JsonOptions);
            if (health is null || !health.Ok)
                return (false, health, "遠端主機健康檢查未通過。");

            return (true, health, $"已連上 AI 標註主機（{health.DisplayAddress}，{health.MachineName}）。");
        }
        catch (Exception ex)
        {
            return (false, null, $"無法連線至內網 AI 標註主機（{baseUrl}）：{ex.Message}");
        }
    }

    public async Task<(bool Ok, IReadOnlyList<AutoLabelProviderDescriptor> Providers, string Message)> GetProvidersAsync(
        string serverBaseUrl,
        CancellationToken ct = default)
    {
        var baseUrl = NormalizeBaseUrl(serverBaseUrl);
        if (string.IsNullOrWhiteSpace(baseUrl))
            return (false, Array.Empty<AutoLabelProviderDescriptor>(), "尚未填入遠端主機 IP 或網址。");

        try
        {
            using var resp = await _http.GetAsync($"{baseUrl}/api/providers", ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, Array.Empty<AutoLabelProviderDescriptor>(), $"查詢來源清單失敗（HTTP {(int)resp.StatusCode}）。");

            var providers = JsonSerializer.Deserialize<List<AutoLabelProviderDescriptor>>(body, JsonOptions)
                ?? new List<AutoLabelProviderDescriptor>();
            return (true, providers, $"已取得主機可用的 {providers.Count} 個 AI 來源。");
        }
        catch (Exception ex)
        {
            return (false, Array.Empty<AutoLabelProviderDescriptor>(), $"查詢遠端主機來源失敗：{ex.Message}");
        }
    }

    public async Task<AiGatewayPreLabelResponse> PreLabelAsync(
        string serverBaseUrl,
        AiGatewayPreLabelRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var baseUrl = NormalizeBaseUrl(serverBaseUrl);
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return new AiGatewayPreLabelResponse
            {
                Success = false,
                Message = "尚未填入遠端主機 IP 或網址。"
            };
        }

        try
        {
            var json = JsonSerializer.Serialize(request, JsonOptions);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync($"{baseUrl}/api/prelabel", content, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize<AiGatewayPreLabelResponse>(body, JsonOptions);
            if (!resp.IsSuccessStatusCode || parsed is null || !parsed.Success)
            {
                return new AiGatewayPreLabelResponse
                {
                    Success = false,
                    Message = parsed?.Message ?? $"遠端預標失敗（HTTP {(int)resp.StatusCode}）。"
                };
            }

            if (!string.IsNullOrWhiteSpace(parsed.MaskGzipBase64))
            {
                parsed.Mask = AiLabelGatewayServer.DecompressMask(
                    parsed.MaskGzipBase64,
                    parsed.Width * parsed.Height);
            }

            return parsed;
        }
        catch (Exception ex)
        {
            return new AiGatewayPreLabelResponse
            {
                Success = false,
                Message = $"連線至遠端主機執行預標失敗：{ex.Message}"
            };
        }
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }
}
