using System.Text.Json;

namespace VzAiStudio.Core.Segmentation.Sam;

/// <summary>
/// 讀取 sam.json 的兩種格式，輸出同一份 <see cref="SamManifest"/>。
/// 舊格式：sourceUrl、encoderFile、encoderSha256、decoderFile、decoderSha256。
/// 實際格式：format=vzsam、architecture（sam1／sam2）、source、encoder.{file,sha256}、decoder.{file,sha256}、resizeMode。
/// 巢狀欄位優先；缺少巢狀欄位時仍接受扁平欄位。這是 sam.json 的單一讀取實作。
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

        // 架構識別（sam1／sam2）：支援 architecture、arch、modelFamily。
        var rawArch = FirstNonEmpty(
            ReadString(root, "architecture"),
            ReadString(root, "arch"),
            ReadString(root, "modelFamily"));
        manifest.Architecture = NormalizeArchitecture(rawArch);

        // SAM 2.1 / HQ-SAM 2 預設直接拉伸 1024×1024、三候選取 argmax（無獨立單遮罩通道）。
        if (string.Equals(manifest.Architecture, "sam2", StringComparison.OrdinalIgnoreCase))
        {
            manifest.KeepAspectRatio = false;
            manifest.HasSingleMaskOutput = false;
        }

        // 來源：巢狀／實際格式的 source 優先，缺少時才用舊格式 sourceUrl。
        manifest.SourceUrl = FirstNonEmpty(
            ReadString(root, "source"),
            ReadString(root, "sourceUrl")) ?? "";

        // 巢狀 encoder／decoder 優先；缺少巢狀物件或欄位時才用扁平欄位。
        if (TryGetObject(root, "encoder", out var encoder))
        {
            manifest.EncoderFile = FirstNonEmpty(
                ReadString(encoder, "file"),
                ReadString(root, "encoderFile")) ?? "encoder.onnx";
            manifest.EncoderSha256 = FirstNonEmpty(
                ReadString(encoder, "sha256"),
                ReadString(root, "encoderSha256")) ?? "";
        }
        else
        {
            manifest.EncoderFile = ReadString(root, "encoderFile") ?? "encoder.onnx";
            manifest.EncoderSha256 = ReadString(root, "encoderSha256") ?? "";
        }

        if (TryGetObject(root, "decoder", out var decoder))
        {
            manifest.DecoderFile = FirstNonEmpty(
                ReadString(decoder, "file"),
                ReadString(root, "decoderFile")) ?? "decoder.onnx";
            manifest.DecoderSha256 = FirstNonEmpty(
                ReadString(decoder, "sha256"),
                ReadString(root, "decoderSha256")) ?? "";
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

        // resizeMode 是實際／巢狀格式，優先於舊欄位 keepAspectRatio。
        if (ReadString(root, "resizeMode") is { } resizeMode)
            manifest.KeepAspectRatio = IsKeepAspectResizeMode(resizeMode);
        else if (TryGetBool(root, "keepAspectRatio", out bool keep))
            manifest.KeepAspectRatio = keep;

        manifest.EncoderInput = ReadString(root, "encoderInput") ?? "normalized";
        if (TryGetFloatArray(root, "pixelMean", out var mean))
            manifest.PixelMean = mean;
        if (TryGetFloatArray(root, "pixelStd", out var std))
            manifest.PixelStd = std;
        if (TryGetFloatArray(root, "padColor", out var padColor))
            manifest.PadColor = padColor;

        return manifest;
    }

    /// <summary>正規化架構字串：sam2／sam2.1／hq-sam2 統一對應 sam2，其餘為 sam1。</summary>
    public static string NormalizeArchitecture(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "sam1";
        string n = raw.Trim().Replace("_", "", StringComparison.Ordinal)
            .Replace("-", "", StringComparison.Ordinal)
            .Replace(".", "", StringComparison.Ordinal)
            .ToLowerInvariant();
        if (n.Contains("sam2", StringComparison.Ordinal))
            return "sam2";
        return "sam1";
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
