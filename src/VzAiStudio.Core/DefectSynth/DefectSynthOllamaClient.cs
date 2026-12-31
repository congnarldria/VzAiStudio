using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using VzAiStudio.Core.AutoLabeling;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.DefectSynth;

/// <summary>
/// 本機 Ollama 看圖客戶端。預設只連 localhost:11434，影像不出本機。
/// 可注入 HttpMessageHandler，測試時不必真的啟動 Ollama。
/// </summary>
public sealed class DefectSynthOllamaClient
{
    private readonly HttpMessageHandler? _handler;

    public DefectSynthOllamaClient(HttpMessageHandler? handler = null)
    {
        _handler = handler;
    }

    public async Task<DefectSynthAdvice> AdviseAsync(
        RgbImageBuffer image,
        DefectSynthKind requestedKind,
        string? endpoint = null,
        string? model = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        endpoint = string.IsNullOrWhiteSpace(endpoint) ? DefectSynthPaths.DefaultOllamaEndpoint : endpoint.Trim();
        model = string.IsNullOrWhiteSpace(model) ? DefectSynthPaths.DefaultOllamaModel : model.Trim();

        var fallback = HeuristicAdvice(image, requestedKind);
        try
        {
            var jpeg = EncodeJpegApprox(image);
            var b64 = Convert.ToBase64String(jpeg);
            var prompt = BuildPrompt(requestedKind, image.Width, image.Height);
            var payload = BuildPayload(model, prompt, b64);
            var url = endpoint.TrimEnd('/') + "/api/chat";

            using var client = _handler is null ? new HttpClient() : new HttpClient(_handler, disposeHandler: false);
            client.Timeout = TimeSpan.FromSeconds(90);
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await client.PostAsync(url, content, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                fallback.Message = $"Ollama 回傳 HTTP {(int)response.StatusCode}，改用本機啟發式區域。";
                return fallback;
            }

            var text = ExtractAssistantText(body);
            if (TryParseAdvice(text, image.Width, image.Height, requestedKind, out var parsed))
            {
                parsed.Success = true;
                parsed.RawText = text;
                parsed.Message = "已取得看圖模型建議。";
                return parsed;
            }

            fallback.RawText = text;
            fallback.Message = "看圖模型回應無法解析，改用本機啟發式區域。";
            return fallback;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            fallback.Message = "無法連線本機 Ollama（" + ex.Message + "），改用本機啟發式區域。";
            return fallback;
        }
    }

    /// <summary>Ollama 不可用時，依通道與長寬比給出牙紋／工件中段建議。</summary>
    public static DefectSynthAdvice HeuristicAdvice(RgbImageBuffer image, DefectSynthKind requestedKind)
    {
        var kind = requestedKind;
        if (kind == DefectSynthKind.Auto)
            kind = image.IsGrayscale ? DefectSynthKind.ThreadDamage : DefectSynthKind.Rust;

        int x, y, w, h;
        string region;
        if (kind == DefectSynthKind.ThreadDamage)
        {
            // 灰階螺絲：牙紋多半在長軸中段，避開兩端高光。
            x = Math.Max(2, image.Width / 8);
            y = Math.Max(2, image.Height / 6);
            w = Math.Max(8, image.Width * 3 / 4);
            h = Math.Max(8, image.Height * 2 / 3);
            region = "牙紋區";
        }
        else
        {
            x = Math.Max(2, image.Width / 5);
            y = Math.Max(2, image.Height / 5);
            w = Math.Max(8, image.Width * 3 / 5);
            h = Math.Max(8, image.Height * 3 / 5);
            region = "工件表面中段";
        }

        return new DefectSynthAdvice
        {
            Success = true,
            Message = "使用本機啟發式區域。",
            ObjectName = image.IsGrayscale ? "灰階螺絲" : "彩色工件",
            SuggestedKind = kind,
            RegionName = region,
            X = x,
            Y = y,
            Width = w,
            Height = h
        };
    }

    public static bool TryParseAdvice(
        string? text,
        int imageWidth,
        int imageHeight,
        DefectSynthKind requestedKind,
        out DefectSynthAdvice advice)
    {
        advice = new DefectSynthAdvice();
        if (string.IsNullOrWhiteSpace(text))
            return false;

        text = VlmCoordinateHelper.StripThinkTags(text);
        int start = text.IndexOf('{');
        int end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
            return false;

        try
        {
            using var doc = JsonDocument.Parse(text[start..(end + 1)]);
            var root = doc.RootElement;
            advice.ObjectName = ReadString(root, "object") ?? ReadString(root, "objectName") ?? "螺絲";
            advice.RegionName = ReadString(root, "region") ?? ReadString(root, "regionName") ?? "建議區";
            var kindText = (ReadString(root, "defect") ?? ReadString(root, "suggestedDefect") ?? "").Trim();
            advice.SuggestedKind = ParseKind(kindText, requestedKind);

            if (TryReadBox(root, imageWidth, imageHeight, out int x, out int y, out int w, out int h))
            {
                advice.X = x;
                advice.Y = y;
                advice.Width = w;
                advice.Height = h;
                return w > 0 && h > 0;
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static DefectSynthKind ParseKind(string text, DefectSynthKind requested)
    {
        if (requested is DefectSynthKind.ThreadDamage or DefectSynthKind.Rust)
            return requested;
        if (text.Contains("鏽", StringComparison.Ordinal) || text.Contains("锈", StringComparison.Ordinal) ||
            text.Contains("rust", StringComparison.OrdinalIgnoreCase))
            return DefectSynthKind.Rust;
        return DefectSynthKind.ThreadDamage;
    }

    private static bool TryReadBox(JsonElement root, int imageWidth, int imageHeight, out int x, out int y, out int w, out int h)
    {
        x = y = w = h = 0;
        JsonElement box = default;
        bool hasBox = root.TryGetProperty("bbox", out box) || root.TryGetProperty("box", out box);
        if (!hasBox || box.ValueKind != JsonValueKind.Array || box.GetArrayLength() < 4)
            return false;

        double a = box[0].GetDouble();
        double b = box[1].GetDouble();
        double c = box[2].GetDouble();
        double d = box[3].GetDouble();

        // Qwen3-VL 常用 0～1000 相對座標；若數值明顯大於影像尺寸也視為相對座標。
        bool relative = a <= 1000 && b <= 1000 && c <= 1000 && d <= 1000 &&
                        (c > imageWidth || d > imageHeight || a > imageWidth || b > imageHeight || (c <= 1000 && imageWidth > 1000) || Math.Max(Math.Max(a, b), Math.Max(c, d)) <= 1000 && imageWidth >= 64);

        if (relative && Math.Max(Math.Max(a, b), Math.Max(c, d)) <= 1000.0)
        {
            // 若第三、四值看起來像右下角（大於左上），當 xyxy；否則當 xywh。
            if (c > a && d > b && c <= 1000 && d <= 1000 && (c - a) < 1000)
            {
                x = (int)Math.Round(a / 1000.0 * imageWidth);
                y = (int)Math.Round(b / 1000.0 * imageHeight);
                w = (int)Math.Round((c - a) / 1000.0 * imageWidth);
                h = (int)Math.Round((d - b) / 1000.0 * imageHeight);
            }
            else
            {
                x = (int)Math.Round(a / 1000.0 * imageWidth);
                y = (int)Math.Round(b / 1000.0 * imageHeight);
                w = (int)Math.Round(c / 1000.0 * imageWidth);
                h = (int)Math.Round(d / 1000.0 * imageHeight);
            }
        }
        else if (c > a && d > b)
        {
            x = (int)Math.Round(a);
            y = (int)Math.Round(b);
            w = (int)Math.Round(c - a);
            h = (int)Math.Round(d - b);
        }
        else
        {
            x = (int)Math.Round(a);
            y = (int)Math.Round(b);
            w = (int)Math.Round(c);
            h = (int)Math.Round(d);
        }

        x = Math.Clamp(x, 0, Math.Max(0, imageWidth - 1));
        y = Math.Clamp(y, 0, Math.Max(0, imageHeight - 1));
        w = Math.Clamp(w, 1, imageWidth - x);
        h = Math.Clamp(h, 1, imageHeight - y);
        return true;
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string BuildPrompt(DefectSynthKind kind, int width, int height)
    {
        var kindHint = kind switch
        {
            DefectSynthKind.ThreadDamage => "這批是灰階螺絲，優先考慮牙傷，區域應在牙紋。",
            DefectSynthKind.Rust => "這批是彩色工件，優先考慮紅鏽／鏽水，只標深褐色中間層可能出現的位置。",
            _ => "請判斷這是灰階螺絲還是彩色工件，並建議牙傷或紅鏽。"
        };

        return
            "你是工業視覺助手。請看這張 OK 圖，判斷物體與適合加上的缺陷位置。" +
            kindHint +
            $"影像尺寸 {width}x{height}。" +
            "只輸出 JSON，不要其他文字：" +
            "{\"object\":\"螺絲\",\"defect\":\"牙傷或紅鏽\",\"region\":\"牙紋區或表面\",\"bbox\":[x1,y1,x2,y2]}" +
            "。bbox 使用 0 到 1000 的相對座標。不要建議把缺陷加在背景。";
    }

    private static string BuildPayload(string model, string prompt, string imageB64)
    {
        var obj = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["stream"] = false,
            ["think"] = false,
            ["messages"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["role"] = "user",
                    ["content"] = prompt,
                    ["images"] = new[] { imageB64 }
                }
            }
        };
        return JsonSerializer.Serialize(obj);
    }

    private static string ExtractAssistantText(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("message", out var msg) &&
                msg.TryGetProperty("content", out var content))
                return content.GetString() ?? "";
            if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0)
            {
                var first = choices[0];
                if (first.TryGetProperty("message", out var m) && m.TryGetProperty("content", out var c))
                    return c.GetString() ?? "";
            }
        }
        catch (JsonException)
        {
            // 保留原文，讓後續解析失敗時走啟發式。
        }

        return body;
    }

    /// <summary>
    /// 以極簡 JPEG 替代：Ollama 也接受 PNG。這裡輸出未壓縮的 PPM 再當 raw？不行。
    /// 改送 PNG（GrayPng 只能灰階）。彩色圖改寫成 24-bit BMP 位元組，Ollama 多數版本可讀 BMP。
    /// </summary>
    private static byte[] EncodeJpegApprox(RgbImageBuffer image)
    {
        using var ms = new MemoryStream();
        WriteBmp(ms, image);
        return ms.ToArray();
    }

    private static void WriteBmp(Stream stream, RgbImageBuffer image)
    {
        int stride = ((image.Width * 3 + 3) / 4) * 4;
        int pixelBytes = stride * image.Height;
        var header = new byte[54];
        header[0] = (byte)'B';
        header[1] = (byte)'M';
        WriteInt(header, 2, 54 + pixelBytes);
        WriteInt(header, 10, 54);
        WriteInt(header, 14, 40);
        WriteInt(header, 18, image.Width);
        WriteInt(header, 22, image.Height);
        header[26] = 1;
        header[28] = 24;
        stream.Write(header);
        var row = new byte[stride];
        for (int y = image.Height - 1; y >= 0; y--)
        {
            Array.Clear(row);
            for (int x = 0; x < image.Width; x++)
            {
                image.GetPixel(x, y, out var r, out var g, out var b);
                int i = x * 3;
                row[i] = b;
                row[i + 1] = g;
                row[i + 2] = r;
            }

            stream.Write(row);
        }
    }

    private static void WriteInt(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
        buffer[offset + 2] = (byte)(value >> 16);
        buffer[offset + 3] = (byte)(value >> 24);
    }
}
