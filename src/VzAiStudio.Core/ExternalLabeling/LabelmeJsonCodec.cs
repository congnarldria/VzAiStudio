using VzAiStudio.Core.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.ExternalLabeling;

/// <summary>
/// 讀寫 LabelMe 與 X-AnyLabeling 相容 JSON。
/// 只處理公開檔案格式，不引用、不複製外部工具的程式碼。
/// </summary>
public static class LabelmeJsonCodec
{
    public const string HoleFlagName = "vz_hole";
    public const string HoleDescription = "vz_hole";
    public const string HoleLabelSuffix = "（孔洞）";
    public const string DefaultVersion = "5.5.0";

    private static readonly HashSet<string> DocumentKeys = new(StringComparer.Ordinal)
    {
        "version", "flags", "shapes", "imagePath", "imageData", "imageHeight", "imageWidth",
        "description", "checked"
    };

    private static readonly HashSet<string> ShapeKeys = new(StringComparer.Ordinal)
    {
        "label", "points", "group_id", "description", "shape_type", "flags", "difficult",
        "attributes", "score", "direction", "mask", "kie_linking"
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>從檔案讀取 LabelMe／X-AnyLabeling JSON。</summary>
    public static LabelmeDocument ReadFile(string path)
    {
        if (!File.Exists(path))
            throw new StudioException($"找不到 LabelMe JSON：{path}");
        return Read(File.ReadAllText(path, Encoding.UTF8));
    }

    /// <summary>解析 JSON 文字。</summary>
    public static LabelmeDocument Read(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new StudioException("LabelMe JSON 根節點必須是物件。");

        var result = new LabelmeDocument
        {
            Version = ReadString(root, "version") ?? DefaultVersion,
            ImagePath = ReadString(root, "imagePath") ?? "",
            ImageData = root.TryGetProperty("imageData", out var data) && data.ValueKind == JsonValueKind.String
                ? data.GetString()
                : null,
            ImageHeight = ReadInt(root, "imageHeight"),
            ImageWidth = ReadInt(root, "imageWidth"),
            Description = ReadString(root, "description"),
            Checked = root.TryGetProperty("checked", out var chk) && chk.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? chk.GetBoolean()
                : null
        };

        if (root.TryGetProperty("flags", out var flags) && flags.ValueKind == JsonValueKind.Object)
            result.Flags = ReadBoolMap(flags);

        if (root.TryGetProperty("shapes", out var shapes) && shapes.ValueKind == JsonValueKind.Array)
        {
            foreach (var shape in shapes.EnumerateArray())
            {
                if (shape.ValueKind == JsonValueKind.Object)
                    result.Shapes.Add(ReadShape(shape));
            }
        }

        foreach (var prop in root.EnumerateObject())
        {
            if (!DocumentKeys.Contains(prop.Name))
                result.Extra[prop.Name] = prop.Value.Clone();
        }

        return result;
    }

    /// <summary>寫成 UTF-8 JSON 文字（不含 BOM）。</summary>
    public static string Write(LabelmeDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }))
        {
            writer.WriteStartObject();
            writer.WriteString("version", string.IsNullOrWhiteSpace(document.Version) ? DefaultVersion : document.Version);
            WriteBoolMap(writer, "flags", document.Flags);
            writer.WritePropertyName("shapes");
            writer.WriteStartArray();
            foreach (var shape in document.Shapes)
                WriteShape(writer, shape);
            writer.WriteEndArray();
            writer.WriteString("imagePath", document.ImagePath ?? "");
            if (document.ImageData is null)
                writer.WriteNull("imageData");
            else
                writer.WriteString("imageData", document.ImageData);
            writer.WriteNumber("imageHeight", document.ImageHeight);
            writer.WriteNumber("imageWidth", document.ImageWidth);
            if (document.Description is not null)
                writer.WriteString("description", document.Description);
            if (document.Checked is { } checkedValue)
                writer.WriteBoolean("checked", checkedValue);
            foreach (var extra in document.Extra)
            {
                writer.WritePropertyName(extra.Key);
                extra.Value.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>寫入檔案。</summary>
    public static void WriteFile(string path, LabelmeDocument document)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, Write(document), new UTF8Encoding(false));
    }

    /// <summary>判斷 JSON 是否像 LabelMe／X-AnyLabeling（有 shapes 陣列）。</summary>
    public static bool LooksLikeLabelme(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("shapes", out var shapes)
                && shapes.ValueKind == JsonValueKind.Array;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static LabelmeShapeRecord ReadShape(JsonElement shape)
    {
        var record = new LabelmeShapeRecord
        {
            Label = ReadString(shape, "label") ?? "",
            ShapeType = ReadString(shape, "shape_type") ?? "polygon",
            Description = ReadString(shape, "description"),
            Difficult = shape.TryGetProperty("difficult", out var diff) && diff.ValueKind == JsonValueKind.True,
            Score = ReadNullableDouble(shape, "score"),
            Direction = ReadNullableDouble(shape, "direction")
        };

        if (shape.TryGetProperty("group_id", out var gid) && gid.ValueKind == JsonValueKind.Number && gid.TryGetInt32(out var group))
            record.GroupId = group;

        if (shape.TryGetProperty("points", out var points) && points.ValueKind == JsonValueKind.Array)
        {
            foreach (var pt in points.EnumerateArray())
            {
                if (pt.ValueKind == JsonValueKind.Array && pt.GetArrayLength() >= 2)
                    record.Points.Add((pt[0].GetDouble(), pt[1].GetDouble()));
            }
        }

        if (shape.TryGetProperty("flags", out var flags) && flags.ValueKind == JsonValueKind.Object)
            record.Flags = ReadBoolMap(flags);

        if (shape.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in attrs.EnumerateObject())
                record.Attributes[prop.Name] = prop.Value.Clone();
        }

        if (shape.TryGetProperty("mask", out var mask) && mask.ValueKind != JsonValueKind.Undefined)
            record.Mask = mask.Clone();
        if (shape.TryGetProperty("kie_linking", out var kie) && kie.ValueKind != JsonValueKind.Undefined)
            record.KieLinking = kie.Clone();

        foreach (var prop in shape.EnumerateObject())
        {
            if (!ShapeKeys.Contains(prop.Name))
                record.Extra[prop.Name] = prop.Value.Clone();
        }

        return record;
    }

    private static void WriteShape(Utf8JsonWriter writer, LabelmeShapeRecord shape)
    {
        writer.WriteStartObject();
        writer.WriteString("label", shape.Label ?? "");
        writer.WritePropertyName("points");
        writer.WriteStartArray();
        foreach (var (x, y) in shape.Points)
        {
            writer.WriteStartArray();
            writer.WriteNumberValue(JsonFinite.OrZero(Math.Round(x, 3)));
            writer.WriteNumberValue(JsonFinite.OrZero(Math.Round(y, 3)));
            writer.WriteEndArray();
        }

        writer.WriteEndArray();
        if (shape.GroupId is { } gid)
            writer.WriteNumber("group_id", gid);
        else
            writer.WriteNull("group_id");
        if (shape.Description is null)
            writer.WriteNull("description");
        else
            writer.WriteString("description", shape.Description);
        writer.WriteString("shape_type", string.IsNullOrWhiteSpace(shape.ShapeType) ? "polygon" : shape.ShapeType);
        if (shape.Flags.Count == 0)
            writer.WriteNull("flags");
        else
            WriteBoolMap(writer, "flags", shape.Flags);
        writer.WriteBoolean("difficult", shape.Difficult);
        writer.WritePropertyName("attributes");
        writer.WriteStartObject();
        foreach (var attr in shape.Attributes)
        {
            writer.WritePropertyName(attr.Key);
            attr.Value.WriteTo(writer);
        }

        writer.WriteEndObject();
        if (shape.Score is { } score)
            writer.WriteNumber("score", JsonFinite.OrZero(score));
        else
            writer.WriteNull("score");
        if (shape.Mask is { } mask)
        {
            writer.WritePropertyName("mask");
            mask.WriteTo(writer);
        }
        else
        {
            writer.WriteNull("mask");
        }

        if (string.Equals(shape.ShapeType, "rotation", StringComparison.OrdinalIgnoreCase) || shape.Direction is not null)
            writer.WriteNumber("direction", shape.Direction ?? 0);
        if (shape.KieLinking is { } kie)
        {
            writer.WritePropertyName("kie_linking");
            kie.WriteTo(writer);
        }

        foreach (var extra in shape.Extra)
        {
            writer.WritePropertyName(extra.Key);
            extra.Value.WriteTo(writer);
        }

        writer.WriteEndObject();
    }

    private static Dictionary<string, bool> ReadBoolMap(JsonElement obj)
    {
        var map = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                map[prop.Name] = prop.Value.GetBoolean();
        }

        return map;
    }

    private static void WriteBoolMap(Utf8JsonWriter writer, string name, Dictionary<string, bool> map)
    {
        writer.WritePropertyName(name);
        writer.WriteStartObject();
        foreach (var pair in map)
            writer.WriteBoolean(pair.Key, pair.Value);
        writer.WriteEndObject();
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int ReadInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;

    private static double? ReadNullableDouble(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v) || v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        return v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
    }
}
