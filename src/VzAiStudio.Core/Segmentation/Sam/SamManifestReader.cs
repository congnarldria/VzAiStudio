using System.Text.Json;

namespace VzAiStudio.Core.Segmentation.Sam;

/// <summary>
/// 讀取 sam.json 的兩種格式，輸出同一份 <see cref="SamManifest"/>。
/// 舊格式：sourceUrl、encoderFile、encoderSha256、decoderFile、decoderSha256。
/// 實際格式：format=vzsam、source、encoder.{file,sha256}、decoder.{file,sha256}、resizeMode。
/// 此檔獨立於探測流程，方便與其他分支合併。
/// </summary>
public static class SamManifestReader
{
    /// <summary>把 sam.json 文字轉成正規化清單。格式無法辨識時擲出 SamException。</summary>
    public static SamManifest Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new SamException("sam.json 內容是空的。");

        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new SamException("sam.json 必須是 JSON 物件。");

        var root = doc.RootElement;
        var manifest = new SamManifest();

        // 名稱可省略；實際格式沒有 name 時用 SAM。
        manifest.Name = ReadString(root, "name") ?? "SAM";
        manifest.License = ReadString(root, "license") ?? "";
        manifest.OriginalSourceUrl = ReadString(root, "originalSourceUrl") ?? "";

        // 來源：舊格式用 sourceUrl，實際格式用 source。兩者都接受。
        manifest.SourceUrl = FirstNonEmpty(
            ReadString(root, "sourceUrl"),
            ReadString(root, "source")) ?? "";

        // 巢狀 encoder／decoder 是實際格式；扁平欄位是舊格式。
        if (TryGetObject(root, "encoder", out var encoder))
        {
            manifest.EncoderFile = ReadString(encoder, "file") ?? "encoder.onnx";
            manifest.EncoderSha256 = ReadString(encoder, "sha256") ?? "";
        }
        else
        {
            manifest.EncoderFile = ReadString(root, "encoderFile") ?? "encoder.onnx";
            manifest.EncoderSha256 = ReadString(root, "encoderSha256") ?? "";
        }

        if (TryGetObject(root, "decoder", out var decoder))
        {
            manifest.DecoderFile = ReadString(decoder, "file") ?? "decoder.onnx";
            manifest.DecoderSha256 = ReadString(decoder, "sha256") ?? "";
        }
        else
        {
            manifest.DecoderFile = ReadString(root, "decoderFile") ?? "decoder.onnx";
            manifest.DecoderSha256 = ReadString(root, "decoderSha256") ?? "";
        }

        if (TryGetInt(root, "inputSize", out int inputSize) && inputSize > 0)
            manifest.InputSize = inputSize;
        if (TryGetInt(root, "maskSize", out int maskSize) && maskSize > 0)
            manifest.MaskSize = maskSize;

        if (TryGetBool(root, "padWithNotAPoint", out bool pad))
            manifest.PadWithNotAPoint = pad;
        if (TryGetBool(root, "hasSingleMaskOutput", out bool single))
            manifest.HasSingleMaskOutput = single;

        // keepAspectRatio 是舊欄位；resizeMode 是實際格式。
        if (TryGetBool(root, "keepAspectRatio", out bool keep))
            manifest.KeepAspectRatio = keep;
        else if (ReadString(root, "resizeMode") is { } resizeMode)
            manifest.KeepAspectRatio = IsKeepAspectResizeMode(resizeMode);

        manifest.EncoderInput = ReadString(root, "encoderInput") ?? "normalized";
        if (TryGetFloatArray(root, "pixelMean", out var mean))
            manifest.PixelMean = mean;
        if (TryGetFloatArray(root, "pixelStd", out var std))
            manifest.PixelStd = std;
        if (TryGetFloatArray(root, "padColor", out var padColor))
            manifest.PadColor = padColor;

        return manifest;
    }

    /// <summary>實際格式 resizeMode：letterbox／keepAspectRatio 維持比例；stretch 則拉成正方形。</summary>
    public static bool IsKeepAspectResizeMode(string? resizeMode)
    {
        if (string.IsNullOrWhiteSpace(resizeMode))
            return true;
        string n = resizeMode.Trim().Replace("_", "", StringComparison.Ordinal)
            .Replace("-", "", StringComparison.Ordinal)
            .ToLowerInvariant();
        return n is not ("stretch" or "resize" or "squash" or "fill");
    }

    private static bool TryGetObject(JsonElement root, string name, out JsonElement value)
    {
        if (root.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Object)
            return true;
        // 屬性名稱大小寫不敏感。
        foreach (var prop in root.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.Object)
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? ReadString(JsonElement root, string name)
    {
        if (!TryGetProperty(root, name, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static bool TryGetInt(JsonElement root, string name, out int value)
    {
        value = 0;
        if (!TryGetProperty(root, name, out var el))
            return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value))
            return true;
        return el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out value);
    }

    private static bool TryGetBool(JsonElement root, string name, out bool value)
    {
        value = false;
        if (!TryGetProperty(root, name, out var el))
            return false;
        if (el.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = el.GetBoolean();
            return true;
        }

        return el.ValueKind == JsonValueKind.String && bool.TryParse(el.GetString(), out value);
    }

    private static bool TryGetFloatArray(JsonElement root, string name, out float[] values)
    {
        values = [];
        if (!TryGetProperty(root, name, out var el) || el.ValueKind != JsonValueKind.Array)
            return false;
        var list = new List<float>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Number && item.TryGetSingle(out float f))
                list.Add(f);
            else if (item.ValueKind == JsonValueKind.String && float.TryParse(item.GetString(), out f))
                list.Add(f);
        }

        if (list.Count != 3)
            return false;
        values = [.. list];
        return true;
    }

    private static bool TryGetProperty(JsonElement root, string name, out JsonElement value)
    {
        if (root.TryGetProperty(name, out value))
            return true;
        foreach (var prop in root.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v))
                return v.Trim();
        }

        return null;
    }
}
