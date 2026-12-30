using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VzAiStudio.Core.AutoLabeling;

/// <summary>
/// VLM 邊界框座標與推理標籤共用解析工具：
/// - 支援 Qwen3-VL／Qwen3.5／Gemini 的 0～1000 相對座標（含 bbox_2d／box_2d 與 x,y,w,h）
/// - 保留 Qwen2.5-VL 的絕對像素座標相容性
/// - 自動剝除推理模型可能輸出的 &lt;think&gt;...&lt;/think&gt; 區塊
/// </summary>
public static class VlmCoordinateHelper
{
    private static readonly Regex ThinkBlockRegex = new(
        @"<think>[sS]*?</think>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>判斷模型是否預設輸出 0～1000 相對座標（Qwen3-VL、Qwen3.5、Gemini、Gemma 4）。</summary>
    public static bool IsRelative1000Model(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName))
            return false;
        string m = modelName.Trim().ToLowerInvariant();
        if (m.Contains("qwen2.5", StringComparison.Ordinal) || m.Contains("qwen2-vl", StringComparison.Ordinal))
            return false;
        return m.Contains("qwen3-vl", StringComparison.Ordinal)
               || m.Contains("qwen3vl", StringComparison.Ordinal)
               || m.Contains("qwen3.5", StringComparison.Ordinal)
               || m.Contains("qwen3_5", StringComparison.Ordinal)
               || m.Contains("gemini", StringComparison.Ordinal)
               || m.Contains("gemma-4", StringComparison.Ordinal);
    }

    /// <summary>判斷模型在 Ollama／OpenAI 相容介面是否應帶入 think: false 關閉慢速推理模式。</summary>
    public static bool ShouldDisableThinking(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName))
            return false;
        string m = modelName.Trim().ToLowerInvariant();
        return m.Contains("qwen3.5", StringComparison.Ordinal)
               || m.Contains("qwen3_5", StringComparison.Ordinal)
               || m.Contains("qwen3-vl", StringComparison.Ordinal)
               || m.Contains("qwen3vl", StringComparison.Ordinal);
    }

    /// <summary>剝除推理模型輸出的 &lt;think&gt;...&lt;/think&gt; 區塊。</summary>
    public static string StripThinkTags(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        return ThinkBlockRegex.Replace(text, "").Trim();
    }

    /// <summary>
    /// 從單筆 JSON 物件擷取框座標並轉為目標影像尺寸（width × height）下的左上角＋寬高像素值。
    /// 支援：
    /// 1) bbox_2d: [x1, y1, x2, y2]（Qwen3-VL／Qwen3.5，預設 0～1000 相對座標）
    /// 2) box_2d: [y1, x1, y2, x2]（Gemini，0～1000 相對座標）
    /// 3) x, y, w/width, h/height（依 useRelative1000 決定為 0～1000 相對座標或絕對像素）
    /// </summary>
    public static bool TryExtractBox(
        JsonElement item,
        int imageWidth,
        int imageHeight,
        bool useRelative1000,
        out double x,
        out double y,
        out double w,
        out double h)
    {
        x = y = w = h = 0;
        if (imageWidth <= 0 || imageHeight <= 0)
            return false;

        // 若單筆 JSON 明確標示 coordSystem / coords，優先尊重
        bool itemRelative = useRelative1000;
        if (TryGetString(item, out var coordSys, "coordSystem", "coord_system", "coords"))
        {
            if (coordSys.Contains("1000", StringComparison.Ordinal) ||
                coordSys.Contains("relative", StringComparison.OrdinalIgnoreCase))
                itemRelative = true;
            else if (coordSys.Contains("pixel", StringComparison.OrdinalIgnoreCase) ||
                     coordSys.Contains("abs", StringComparison.OrdinalIgnoreCase))
                itemRelative = false;
        }

        // 1) Qwen3-VL / Qwen3.5 常見格式：bbox_2d = [x1, y1, x2, y2]
        if (TryReadFourNumbers(item, "bbox_2d", out var b0, out var b1, out var b2, out var b3) ||
            TryReadFourNumbers(item, "bbox", out b0, out b1, out b2, out b3))
        {
            bool scale1000 = itemRelative || (b0 >= 0 && b1 >= 0 && b2 <= 1000 && b3 <= 1000 && (imageWidth != 1000 || imageHeight != 1000) && item.TryGetProperty("bbox_2d", out _));
            double x1 = scale1000 ? b0 * imageWidth / 1000.0 : b0;
            double y1 = scale1000 ? b1 * imageHeight / 1000.0 : b1;
            double x2 = scale1000 ? b2 * imageWidth / 1000.0 : b2;
            double y2 = scale1000 ? b3 * imageHeight / 1000.0 : b3;
            x = Math.Min(x1, x2);
            y = Math.Min(y1, y2);
            w = Math.Abs(x2 - x1);
            h = Math.Abs(y2 - y1);
            return w > 0 && h > 0;
        }

        // 2) Gemini 常見格式：box_2d = [y1, x1, y2, x2]（0～1000）
        if (TryReadFourNumbers(item, "box_2d", out var g0, out var g1, out var g2, out var g3))
        {
            double y1 = g0 * imageHeight / 1000.0;
            double x1 = g1 * imageWidth / 1000.0;
            double y2 = g2 * imageHeight / 1000.0;
            double x2 = g3 * imageWidth / 1000.0;
            x = Math.Min(x1, x2);
            y = Math.Min(y1, y2);
            w = Math.Abs(x2 - x1);
            h = Math.Abs(y2 - y1);
            return w > 0 && h > 0;
        }

        // 3) 標準欄位：x, y, w/width, h/height
        double rx = ReadNumber(item, "x");
        double ry = ReadNumber(item, "y");
        double rw = ReadNumber(item, "w", "width");
        double rh = ReadNumber(item, "h", "height");
        if (rw <= 0 || rh <= 0)
            return false;

        if (itemRelative)
        {
            x = rx * imageWidth / 1000.0;
            y = ry * imageHeight / 1000.0;
            w = rw * imageWidth / 1000.0;
            h = rh * imageHeight / 1000.0;
        }
        else
        {
            x = rx;
            y = ry;
            w = rw;
            h = rh;
        }

        return w > 0 && h > 0;
    }

    private static bool TryReadFourNumbers(JsonElement item, string propName, out double a, out double b, out double c, out double d)
    {
        a = b = c = d = 0;
        if (!item.TryGetProperty(propName, out var el) || el.ValueKind != JsonValueKind.Array || el.GetArrayLength() != 4)
            return false;
        var nums = new double[4];
        int i = 0;
        foreach (var v in el.EnumerateArray())
        {
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n))
                nums[i++] = n;
            else if (v.ValueKind == JsonValueKind.String &&
                     double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var p))
                nums[i++] = p;
            else
                return false;
        }

        a = nums[0]; b = nums[1]; c = nums[2]; d = nums[3];
        return true;
    }

    private static bool TryGetString(JsonElement item, out string value, params string[] names)
    {
        value = "";
        foreach (var name in names)
        {
            if (item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
            {
                value = v.GetString() ?? "";
                return true;
            }
        }

        return false;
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
                double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var p))
                return p;
        }

        return 0;
    }
}
