using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.AutoLabeling;

public sealed class CloudDefectBox
{
    public string ClassName { get; init; } = "";
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public double Score { get; init; }
}

public sealed class CloudVisionCallResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public int HttpStatus { get; init; }
    public IReadOnlyList<CloudDefectBox> Boxes { get; init; } = [];
    public int IgnoredBoxCount { get; init; }
    public int? PromptTokens { get; init; }
    public int? CompletionTokens { get; init; }
    public int? TotalTokens { get; init; }
    public int Attempts { get; init; }
    public CloudVisionPreparedImage? Prepared { get; init; }

    public static CloudVisionCallResult Fail(string message, int status = 0, int attempts = 0) => new()
    {
        Success = false,
        Message = message,
        HttpStatus = status,
        Attempts = attempts
    };
}

/// <summary>
/// OpenAI 相容 chat/completions 雲端預標客戶端。預設端點是 OpenRouter，也可改成自訂 Base URL。
/// 失敗時回傳繁中訊息，不擲出未處理例外，也不把金鑰寫進日誌。
/// </summary>
public sealed class CloudVisionPreLabelClient
{
    public const string MissingKeyMessage =
        "尚未設定 API 金鑰。請開啟「AI 標註」設定頁，填入金鑰並按「測試連線」後再使用雲端預標。";

    private readonly HttpMessageHandler? _handler;
    private readonly Func<string, string?>? _keyLoader;

    public CloudVisionPreLabelClient(HttpMessageHandler? handler = null, Func<string, string?>? keyLoader = null)
    {
        _handler = handler;
        _keyLoader = keyLoader;
    }

    public string? ResolveKey(AiGatewaySettingsDocument settings)
    {
        if (_keyLoader is not null)
            return _keyLoader(settings.KeyDirectory ?? "");
        if (!string.IsNullOrWhiteSpace(settings.OpenRouterApiKey))
            return settings.OpenRouterApiKey.Trim();
        return CloudVisionKeyStore.TryLoad(settings.KeyDirectory);
    }

    public async Task<CloudVisionCallResult> DetectBoxesAsync(
        AiGatewaySettingsDocument settings,
        string providerId,
        RgbImageBuffer image,
        IReadOnlyList<string> classNames,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(image);

        var key = ResolveKey(settings);
        if (string.IsNullOrWhiteSpace(key))
            return CloudVisionCallResult.Fail(MissingKeyMessage);

        var baseUrl = string.IsNullOrWhiteSpace(settings.CloudBaseUrl)
            ? AiGatewaySettingsDocument.DefaultCloudBaseUrl
            : settings.CloudBaseUrl.Trim();
        var model = settings.ResolveCloudModel(providerId);
        if (string.IsNullOrWhiteSpace(model))
            return CloudVisionCallResult.Fail("尚未填寫模型名稱。免付費與付費的差別只在建議清單，請在設定頁填入實際要呼叫的模型名稱。");

        CloudVisionPreparedImage prepared;
        try
        {
            prepared = CloudVisionImageEncoder.Prepare(image, settings.CloudMaxSide);
        }
        catch (Exception ex)
        {
            return CloudVisionCallResult.Fail("影像編碼失敗：" + CloudVisionKeyStore.Redact(ex.Message, key));
        }

        var url = BuildChatCompletionsUrl(baseUrl);
        var payload = BuildRequestJson(model, classNames, prepared, useRelative1000: VlmCoordinateHelper.IsRelative1000Model(model), disableThinking: VlmCoordinateHelper.ShouldDisableThinking(model));
        int timeout = Math.Clamp(settings.CloudTimeoutSeconds <= 0 ? 90 : settings.CloudTimeoutSeconds, 5, 600);
        int retries = Math.Clamp(settings.CloudRetryCount, 0, 5);
        int delayMs = Math.Clamp(settings.CloudRetryDelayMs <= 0 ? 800 : settings.CloudRetryDelayMs, 10, 10_000);

        int attempts = 0;
        string lastMessage = "雲端預標失敗。";
        int lastStatus = 0;
        for (int attempt = 0; attempt <= retries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            attempts++;
            try
            {
                using var client = CreateClient(timeout);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var response = await client.PostAsync(url, content, ct).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                lastStatus = (int)response.StatusCode;

                if (lastStatus == 401)
                {
                    return CloudVisionCallResult.Fail(
                        "雲端端點拒絕存取（HTTP 401）。請到 AI 標註設定頁檢查 API 金鑰是否正確。",
                        401,
                        attempts);
                }

                if (lastStatus == 429)
                {
                    lastMessage = "雲端端點忙碌或超過速率限制（HTTP 429）。請稍後再試，或降低批量張數。";
                    if (attempt < retries)
                    {
                        await Task.Delay(delayMs * (attempt + 1), ct).ConfigureAwait(false);
                        continue;
                    }

                    return CloudVisionCallResult.Fail(lastMessage, 429, attempts);
                }

                if (!response.IsSuccessStatusCode)
                {
                    lastMessage = $"雲端端點回傳 HTTP {lastStatus}。請檢查端點、模型名稱與網路。";
                    if (attempt < retries && lastStatus >= 500)
                    {
                        await Task.Delay(delayMs * (attempt + 1), ct).ConfigureAwait(false);
                        continue;
                    }

                    return CloudVisionCallResult.Fail(lastMessage, lastStatus, attempts);
                }

                var text = ExtractAssistantText(body);
                ReadUsage(body, out var promptTokens, out var completionTokens, out var totalTokens);
                if (!TryParseBoxes(text, prepared, out var boxes, out var ignored, out var parseError, modelName: model))
                {
                    StudioLogService.Default.Warn("雲端預標 JSON 無法解析：" + CloudVisionKeyStore.Redact(parseError, key));
                    return new CloudVisionCallResult
                    {
                        Success = false,
                        Message = "雲端模型回應不是可解析的缺陷框 JSON：" + parseError,
                        HttpStatus = lastStatus,
                        Attempts = attempts,
                        PromptTokens = promptTokens,
                        CompletionTokens = completionTokens,
                        TotalTokens = totalTokens,
                        Prepared = prepared
                    };
                }

                string tokenText = totalTokens is int t
                    ? $" 本次 token：提示 {promptTokens ?? 0}、完成 {completionTokens ?? 0}、合計 {t}。"
                    : " 回應未提供 token 用量。";
                return new CloudVisionCallResult
                {
                    Success = true,
                    Message = $"雲端模型回傳 {boxes.Count} 個缺陷框" +
                              (ignored > 0 ? $"，已忽略 {ignored} 個無法解析或超出邊界的框。" : "。") +
                              tokenText,
                    HttpStatus = lastStatus,
                    Boxes = boxes,
                    IgnoredBoxCount = ignored,
                    PromptTokens = promptTokens,
                    CompletionTokens = completionTokens,
                    TotalTokens = totalTokens,
                    Attempts = attempts,
                    Prepared = prepared
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                lastMessage = "雲端預標逾時。請檢查網路，或在設定頁加大逾時秒數。";
                lastStatus = 0;
                if (attempt < retries)
                {
                    await Task.Delay(delayMs * (attempt + 1), ct).ConfigureAwait(false);
                    continue;
                }

                return CloudVisionCallResult.Fail(lastMessage, 0, attempts);
            }
            catch (HttpRequestException ex)
            {
                lastMessage = "無法連線雲端端點：" + CloudVisionKeyStore.Redact(ex.Message, key) + "。請檢查網路與 Base URL。";
                if (attempt < retries)
                {
                    await Task.Delay(delayMs * (attempt + 1), ct).ConfigureAwait(false);
                    continue;
                }

                return CloudVisionCallResult.Fail(lastMessage, 0, attempts);
            }
            catch (Exception ex)
            {
                return CloudVisionCallResult.Fail(
                    "雲端預標失敗：" + CloudVisionKeyStore.Redact(ex.Message, key),
                    lastStatus,
                    attempts);
            }
        }

        return CloudVisionCallResult.Fail(lastMessage, lastStatus, attempts);
    }

    /// <summary>
    /// 呼叫本機 Ollama OpenAI 相容端點偵測缺陷框（全程本機運算、零雲端流量、不需要 API 金鑰）。
    /// 預設支援 qwen3-vl:8b-instruct／qwen3.5:9b（0～1000 相對座標、自動帶入 think: false）與 qwen2.5vl:7b（絕對像素）。
    /// </summary>
    public async Task<CloudVisionCallResult> DetectBoxesFromOllamaAsync(
        AiGatewaySettingsDocument settings,
        RgbImageBuffer image,
        IReadOnlyList<string> classNames,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(image);

        var endpoint = string.IsNullOrWhiteSpace(settings.OllamaEndpoint)
            ? "http://127.0.0.1:11434"
            : settings.OllamaEndpoint.Trim();
        var model = string.IsNullOrWhiteSpace(settings.OllamaModel)
            ? AiGatewaySettingsDocument.DefaultOllamaModel
            : settings.OllamaModel.Trim();

        CloudVisionPreparedImage prepared;
        try
        {
            prepared = CloudVisionImageEncoder.Prepare(image, settings.CloudMaxSide);
        }
        catch (Exception ex)
        {
            return CloudVisionCallResult.Fail("本機 Ollama 影像編碼失敗：" + ex.Message);
        }

        bool relative1000 = VlmCoordinateHelper.IsRelative1000Model(model);
        bool disableThinking = VlmCoordinateHelper.ShouldDisableThinking(model);
        var url = BuildChatCompletionsUrl(endpoint);
        var payload = BuildRequestJson(model, classNames, prepared, useRelative1000: relative1000, disableThinking: disableThinking);
        int timeout = Math.Clamp(settings.CloudTimeoutSeconds <= 0 ? 90 : settings.CloudTimeoutSeconds, 5, 600);

        try
        {
            using var client = CreateClient(timeout);
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(url, content, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                return CloudVisionCallResult.Fail(
                    $"本機 Ollama 端點回傳 HTTP {status}。請確認 Ollama 已啟動且已下載模型「{model}」。",
                    status,
                    attempts: 1);
            }

            var text = ExtractAssistantText(body);
            ReadUsage(body, out var promptTokens, out var completionTokens, out var totalTokens);
            if (!TryParseBoxes(text, prepared, out var boxes, out var ignored, out var parseError, modelName: model))
            {
                StudioLogService.Default.Warn("本機 Ollama 預標 JSON 無法解析：" + parseError);
                return new CloudVisionCallResult
                {
                    Success = false,
                    Message = "本機 Ollama 回應不是可解析的缺陷框 JSON：" + parseError,
                    HttpStatus = status,
                    Attempts = 1,
                    PromptTokens = promptTokens,
                    CompletionTokens = completionTokens,
                    TotalTokens = totalTokens,
                    Prepared = prepared
                };
            }

            return new CloudVisionCallResult
            {
                Success = true,
                Message = $"本機 Ollama（{model}）回傳 {boxes.Count} 個缺陷框" +
                          (ignored > 0 ? $"，已忽略 {ignored} 個無效或超界框。" : "。"),
                HttpStatus = status,
                Boxes = boxes,
                IgnoredBoxCount = ignored,
                PromptTokens = promptTokens,
                CompletionTokens = completionTokens,
                TotalTokens = totalTokens,
                Attempts = 1,
                Prepared = prepared
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return CloudVisionCallResult.Fail($"本機 Ollama（{model}）逾時。請確認 GPU VRAM 足夠或加大逾時秒數。", 0, 1);
        }
        catch (HttpRequestException ex)
        {
            return CloudVisionCallResult.Fail($"無法連線本機 Ollama 端點（{endpoint}）：{ex.Message}。請確認 Ollama 服務已啟動。", 0, 1);
        }
        catch (Exception ex)
        {
            return CloudVisionCallResult.Fail("本機 Ollama 預標失敗：" + ex.Message, 0, 1);
        }
    }

    public async Task<(bool Ok, string Message)> TestConnectionAsync(
        AiGatewaySettingsDocument settings,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var key = ResolveKey(settings);
        if (string.IsNullOrWhiteSpace(key))
            return (false, MissingKeyMessage);

        var baseUrl = string.IsNullOrWhiteSpace(settings.CloudBaseUrl)
            ? AiGatewaySettingsDocument.DefaultCloudBaseUrl
            : settings.CloudBaseUrl.Trim();
        var url = BuildModelsUrl(baseUrl);
        int timeout = Math.Clamp(settings.CloudTimeoutSeconds <= 0 ? 90 : settings.CloudTimeoutSeconds, 5, 600);
        try
        {
            using var client = CreateClient(timeout);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await client.GetAsync(url, ct).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status == 401)
                return (false, "測試連線失敗：端點拒絕存取（HTTP 401）。請檢查 API 金鑰。");
            if (status == 429)
                return (false, "測試連線失敗：端點忙碌或超過速率限制（HTTP 429）。");
            if (!response.IsSuccessStatusCode)
                return (false, $"測試連線失敗：端點回傳 HTTP {status}。");
            return (true, $"測試連線成功：已連上 {url}。");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, "測試連線逾時。請檢查網路與 Base URL。");
        }
        catch (HttpRequestException ex)
        {
            return (false, "測試連線失敗：無法連線。" + CloudVisionKeyStore.Redact(ex.Message, key));
        }
        catch (Exception ex)
        {
            return (false, "測試連線失敗：" + CloudVisionKeyStore.Redact(ex.Message, key));
        }
    }

    public static string BuildChatCompletionsUrl(string baseUrl)
    {
        var trimmed = (baseUrl ?? "").Trim().TrimEnd('/');
        if (trimmed.Contains("/chat/completions", StringComparison.OrdinalIgnoreCase))
            return trimmed;
        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return trimmed + "/chat/completions";
        return trimmed + "/v1/chat/completions";
    }

    public static string BuildModelsUrl(string baseUrl)
    {
        var trimmed = (baseUrl ?? "").Trim().TrimEnd('/');
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^"/chat/completions".Length];
        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return trimmed + "/models";
        return trimmed + "/v1/models";
    }

    public static string BuildRequestJson(
        string model,
        IReadOnlyList<string> classNames,
        CloudVisionPreparedImage prepared,
        bool useRelative1000 = false,
        bool disableThinking = false)
    {
        var names = classNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).Distinct().ToList();
        if (names.Count == 0)
            names.Add("缺陷");

        var sb = new StringBuilder();
        sb.AppendLine("你是工業視覺缺陷檢測助手。只輸出 JSON，不要其他說明或 Markdown。");
        if (useRelative1000)
        {
            sb.AppendLine("座標原點在左上，請使用 0～1000 相對座標（整張圖寬=1000、高=1000）。");
            sb.AppendLine("請依下列類別名稱找出缺陷，回傳嚴格 JSON：");
            sb.AppendLine("{\"boxes\":[{\"className\":\"類別\",\"x\":0,\"y\":0,\"w\":0,\"h\":0,\"score\":0.0}]}");
            sb.AppendLine("（也可使用 bbox_2d: [x1, y1, x2, y2] 0～1000 相對座標）。沒有缺陷時回傳 {\"boxes\":[]}。");
        }
        else
        {
            sb.AppendLine($"這張影像寬={prepared.SentWidth}、高={prepared.SentHeight}，座標原點在左上，單位是像素。");
            sb.AppendLine("請依下列類別名稱找出缺陷，回傳嚴格 JSON：");
            sb.AppendLine("{\"boxes\":[{\"className\":\"類別\",\"x\":0,\"y\":0,\"w\":0,\"h\":0,\"score\":0.0}]}");
            sb.AppendLine("x、y 是框左上角；w、h 是寬與高。score 介於 0 與 1。沒有缺陷時回傳 {\"boxes\":[]}。");
        }

        sb.AppendLine("類別名稱必須是下列之一：");
        foreach (var name in names)
            sb.Append("- ").AppendLine(name);

        var payload = new Dictionary<string, object>
        {
            ["model"] = model,
            ["temperature"] = 0,
            ["messages"] = new object[]
            {
                new { role = "system", content = "只輸出缺陷框 JSON。" },
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = sb.ToString() },
                        new { type = "image_url", image_url = new { url = prepared.DataUrl } }
                    }
                }
            }
        };
        if (disableThinking)
            payload["think"] = false;

        return JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }.WithFiniteNumbers());
    }

    public static bool TryParseBoxes(
        string text,
        CloudVisionPreparedImage prepared,
        out List<CloudDefectBox> boxes,
        out int ignored,
        out string error,
        string? modelName = null,
        bool? forceRelative1000 = null)
    {
        boxes = [];
        ignored = 0;
        error = "";
        var json = UnwrapJson(text);
        bool relative1000 = forceRelative1000 ?? VlmCoordinateHelper.IsRelative1000Model(modelName);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            JsonElement arr;
            if (root.ValueKind == JsonValueKind.Array)
                arr = root;
            else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("boxes", out var b) && b.ValueKind == JsonValueKind.Array)
                arr = b;
            else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("detections", out var d) && d.ValueKind == JsonValueKind.Array)
                arr = d;
            else
            {
                error = "根節點不是框陣列。";
                return false;
            }

            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    ignored++;
                    StudioLogService.Default.Warn("預標忽略非物件框。");
                    continue;
                }

                string className = ReadString(item, "className", "class", "label", "name");
                double score = ReadNumber(item, "score", "confidence");
                if (score <= 0)
                    score = 0.5;
                if (string.IsNullOrWhiteSpace(className) ||
                    !VlmCoordinateHelper.TryExtractBox(item, prepared.SentWidth, prepared.SentHeight, relative1000, out var x, out var y, out var w, out var h))
                {
                    ignored++;
                    StudioLogService.Default.Warn("預標忽略缺少類別或尺寸無效的框。");
                    continue;
                }

                if (!CloudVisionImageEncoder.TryMapBox(x, y, w, h, prepared, out var mx, out var my, out var mw, out var mh))
                {
                    ignored++;
                    StudioLogService.Default.Warn($"預標忽略超出邊界的框：類別 {className}。");
                    continue;
                }

                boxes.Add(new CloudDefectBox
                {
                    ClassName = className,
                    X = mx,
                    Y = my,
                    Width = mw,
                    Height = mh,
                    Score = Math.Clamp(score, 0, 1)
                });
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static string ExtractAssistantText(string responseBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            var root = doc.RootElement;
            if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
            {
                var msg = choices[0].GetProperty("message");
                if (msg.TryGetProperty("content", out var content))
                {
                    if (content.ValueKind == JsonValueKind.String)
                        return content.GetString() ?? "";
                    if (content.ValueKind == JsonValueKind.Array)
                    {
                        var sb = new StringBuilder();
                        foreach (var part in content.EnumerateArray())
                        {
                            if (part.ValueKind == JsonValueKind.String)
                                sb.Append(part.GetString());
                            else if (part.TryGetProperty("text", out var t))
                                sb.Append(t.GetString());
                        }

                        return sb.ToString();
                    }
                }
            }

            return responseBody;
        }
        catch
        {
            return responseBody;
        }
    }

    private HttpClient CreateClient(int timeoutSeconds)
    {
        var client = _handler is null
            ? new HttpClient()
            : new HttpClient(_handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
        return client;
    }

    private static void ReadUsage(string body, out int? prompt, out int? completion, out int? total)
    {
        prompt = completion = total = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
                return;
            prompt = ReadInt(usage, "prompt_tokens");
            completion = ReadInt(usage, "completion_tokens");
            total = ReadInt(usage, "total_tokens");
        }
        catch
        {
            // 用量欄位可缺，不影響框解析。
        }
    }

    private static int? ReadInt(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v))
            return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n))
            return n;
        return null;
    }

    private static string UnwrapJson(string text)
    {
        var raw = VlmCoordinateHelper.StripThinkTags(text);
        var fence = Regex.Match(raw, "```(?:json)?\\s*([\\s\\S]*?)```", RegexOptions.IgnoreCase);
        if (fence.Success)
            raw = fence.Groups[1].Value.Trim();
        int arr = raw.IndexOf('[');
        int obj = raw.IndexOf('{');
        int start = -1;
        if (arr >= 0 && (obj < 0 || arr < obj)) start = arr;
        else if (obj >= 0) start = obj;
        if (start > 0)
            raw = raw[start..];
        return raw;
    }

    private static string ReadString(JsonElement item, params string[] names)
    {
        foreach (var name in names)
        {
            if (item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString() ?? "";
        }

        return "";
    }

    private static double ReadNumber(JsonElement item, params string[] names)
    {
        foreach (var name in names)
        {
            if (!item.TryGetProperty(name, out var v))
                continue;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n))
                return n;
            if (v.ValueKind == JsonValueKind.String &&
                double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var p))
                return p;
        }

        return 0;
    }
}
