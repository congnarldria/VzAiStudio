using VzAiStudio.Core.AutoLabeling;
using VzAiStudio.Core.IO;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.VlmDetection;

/// <summary>
/// 外部／本機 OpenAI-compatible VLM 客戶端。真正以 HTTP POST 送出影像與結構化 Prompt。
/// 同時支援 Qwen3-VL／Qwen3.5（0～1000 相對座標、think: false）與 Qwen2.5-VL（絕對像素）。
/// 失敗時誠實回報，絕不產生假檢測框。
/// </summary>
public sealed class VlmOpenAiClient
{
    public const string Honesty =
        "目前模式：外部／本機 OpenAI-compatible VLM 端點。未連接外部廠商雲端，也不使用外部廠商權重。";

    public const string SetupGuide =
        "請確認：1) 本機已啟動 Ollama／LM Studio／vLLM 等 OpenAI-compatible 服務；" +
        "2) Base URL 例如 http://127.0.0.1:11434/v1；3) 模型名稱例如 qwen3-vl:8b-instruct（或 qwen3.5:9b、qwen2.5vl:7b）；" +
        "4) 若端點需要金鑰，請設定環境變數（預設 VZ_VLM_API_KEY），金鑰不會寫入專案或版控。";

    private readonly HttpMessageHandler? _handler;
    private readonly Func<string, string?> _readEnv;

    public VlmOpenAiClient(HttpMessageHandler? handler = null, Func<string, string?>? readEnv = null)
    {
        _handler = handler;
        _readEnv = readEnv ?? (name => Environment.GetEnvironmentVariable(name));
    }

    public static bool ResolveUseRelative1000(string? modelName, VlmCoordinateMode mode) => mode switch
    {
        VlmCoordinateMode.Relative1000 => true,
        VlmCoordinateMode.AbsolutePixels => false,
        _ => VlmCoordinateHelper.IsRelative1000Model(modelName)
    };

    public string BuildDetectionPrompt(VlmPalette palette, int width, int height) =>
        BuildDetectionPrompt(palette, width, height, useRelative1000: false);

    public string BuildDetectionPrompt(VlmPalette palette, int width, int height, bool useRelative1000)
    {
        var enabled = palette.Classes.Where(c => c.Enabled).ToList();
        var sb = new StringBuilder();
        sb.AppendLine("你是工業視覺檢測助手。請只輸出 JSON，不要其他說明。");
        if (useRelative1000)
        {
            sb.AppendLine("座標原點在左上，請使用 0～1000 相對座標（整張圖寬=1000、高=1000）。");
            sb.AppendLine("請依下列啟用類別與文字提示詞找出目標，回傳 JSON 陣列，每個元素欄位必須是：");
            sb.AppendLine("className, x, y, w, h, score, reason（或 bbox_2d: [x1, y1, x2, y2]）");
            sb.AppendLine("若沒有目標，回傳空陣列 []。座標必須落在 0～1000 範圍內。");
        }
        else
        {
            sb.AppendLine($"影像寬={width}、高={height}，座標原點在左上，單位為像素。");
            sb.AppendLine("請依下列啟用類別與文字提示詞找出目標，回傳 JSON 陣列，每個元素欄位必須是：");
            sb.AppendLine("className, x, y, w, h, score, reason");
            sb.AppendLine("若沒有目標，回傳空陣列 []。座標必須落在影像範圍內。");
        }

        foreach (var c in enabled)
        {
            sb.Append("- 類別「").Append(c.Name).Append("」");
            if (!string.IsNullOrWhiteSpace(c.Prompt))
                sb.Append("：").Append(c.Prompt);
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public string BuildRequestJson(VlmEndpointSettings settings, VlmPalette palette, RgbImageBuffer image)
    {
        bool relative1000 = ResolveUseRelative1000(settings.ModelName, settings.CoordinateMode);
        var prompt = BuildDetectionPrompt(palette, image.Width, image.Height, relative1000);
        var dataUrl = VlmPngEncoder.ToDataUrl(image);
        var payload = new Dictionary<string, object>
        {
            ["model"] = settings.ModelName,
            ["temperature"] = 0,
            ["messages"] = new object[]
            {
                new { role = "system", content = "只輸出 JSON 框清單。" },
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = prompt },
                        new { type = "image_url", image_url = new { url = dataUrl } }
                    }
                }
            }
        };
        if (settings.DisableThinking && VlmCoordinateHelper.ShouldDisableThinking(settings.ModelName))
            payload["think"] = false;

        return JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }.WithFiniteNumbers());
    }

    public async Task<VlmInferResult> InferAsync(
        VlmEndpointSettings settings,
        VlmPalette palette,
        RgbImageBuffer image,
        CancellationToken cancellationToken = default)
    {
        var result = new VlmInferResult { Honesty = Honesty };
        if (string.IsNullOrWhiteSpace(settings.BaseUrl) || string.IsNullOrWhiteSpace(settings.ModelName))
        {
            result.Success = false;
            result.Message = "尚未設定 VLM 端點 Base URL 或模型名稱。" + SetupGuide;
            return result;
        }

        settings.TimeoutSeconds = Math.Clamp(settings.TimeoutSeconds <= 0 ? 60 : settings.TimeoutSeconds, 5, 600);
        var started = DateTime.UtcNow;
        try
        {
            using var client = _handler is null
                ? new HttpClient { Timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds) }
                : new HttpClient(_handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds) };
            var key = string.IsNullOrWhiteSpace(settings.ApiKeyEnvironmentVariable)
                ? null
                : _readEnv(settings.ApiKeyEnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(key))
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);

            var url = BuildChatCompletionsUrl(settings.BaseUrl);
            var json = BuildRequestJson(settings, palette, image);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(url, content, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            result.ElapsedMs = (DateTime.UtcNow - started).TotalMilliseconds;
            if (!response.IsSuccessStatusCode)
            {
                result.Success = false;
                result.Message = $"VLM 端點回傳 HTTP {(int)response.StatusCode}。{SetupGuide} 回應摘要：{Trim(body)}";
                return result;
            }

            var text = ExtractAssistantText(body);
            if (string.IsNullOrWhiteSpace(text))
            {
                result.Success = false;
                result.Message = "VLM 端點回應沒有可解析的內容。" + SetupGuide;
                return result;
            }

            if (!TryParseBoxes(text, palette, image.Width, image.Height, out var boxes, out var parseError, settings.ModelName, settings.CoordinateMode))
            {
                result.Success = false;
                result.Message = "VLM 回應 JSON 格式錯誤：" + parseError + "。" + SetupGuide;
                return result;
            }

            result.Success = true;
            result.Boxes = boxes;
            result.Message = $"VLM 端點推理完成，候選框 {boxes.Count} 個。";
            return result;
        }
        catch (TaskCanceledException)
        {
            result.Success = false;
            result.ElapsedMs = (DateTime.UtcNow - started).TotalMilliseconds;
            result.Message = "VLM 端點逾時或已取消。" + SetupGuide;
            return result;
        }
        catch (HttpRequestException ex)
        {
            result.Success = false;
            result.ElapsedMs = (DateTime.UtcNow - started).TotalMilliseconds;
            result.Message = "無法連線 VLM 端點：" + ex.Message + "。" + SetupGuide;
            return result;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.ElapsedMs = (DateTime.UtcNow - started).TotalMilliseconds;
            result.Message = "VLM 推理失敗：" + ex.Message + "。" + SetupGuide;
            return result;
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

    public static bool TryParseBoxes(string text, VlmPalette palette, int width, int height, out List<VlmBox> boxes, out string error) =>
        TryParseBoxes(text, palette, width, height, out boxes, out error, modelName: null, coordinateMode: VlmCoordinateMode.Auto);

    public static bool TryParseBoxes(
        string text,
        VlmPalette palette,
        int width,
        int height,
        out List<VlmBox> boxes,
        out string error,
        string? modelName,
        VlmCoordinateMode coordinateMode = VlmCoordinateMode.Auto)
    {
        boxes = [];
        error = "";
        var json = UnwrapJson(text);
        bool relative1000 = ResolveUseRelative1000(modelName, coordinateMode);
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
                    continue;
                if (!VlmCoordinateHelper.TryExtractBox(item, width, height, relative1000, out var x, out var y, out var w, out var h))
                    continue;

                var box = new VlmBox
                {
                    ClassName = ReadString(item, "className", "class", "label", "name"),
                    X = x,
                    Y = y,
                    Width = w,
                    Height = h,
                    Score = ReadNumber(item, "score", "confidence"),
                    Reason = ReadString(item, "reason", "desc", "description")
                };
                if (box.Score <= 0) box.Score = 0.5;
                var cls = palette.Classes.FirstOrDefault(c =>
                    string.Equals(c.Name, box.ClassName, StringComparison.OrdinalIgnoreCase));
                box.ClassId = cls?.Id ?? palette.Classes.FirstOrDefault()?.Id ?? 1;
                if (string.IsNullOrWhiteSpace(box.ClassName))
                    box.ClassName = cls?.Name ?? $"類別{box.ClassId}";
                box.ClampTo(width, height);
                boxes.Add(box);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static string UnwrapJson(string text)
    {
        var raw = VlmCoordinateHelper.StripThinkTags(text);
        var fence = Regex.Match(raw, @"```(?:json)?\s*([\s\S]*?)```", RegexOptions.IgnoreCase);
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
            if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var p))
                return p;
        }

        return 0;
    }

    private static string Trim(string text) =>
        string.IsNullOrWhiteSpace(text) ? "" : (text.Length <= 240 ? text : text[..240] + "…");
}
