using VzAiStudio.Core.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using VzAiStudio.Core.Exceptions;

namespace VzAiStudio.Core.ExternalLabeling;

/// <summary>
/// 讀寫 ISAT 官方 JSON。只依公開格式文件實作，不引用 ISAT 程式碼。
/// 文件：https://isat-with-segment-anything.readthedocs.io/en/latest/export.html
/// </summary>
public static class IsatJsonCodec
{
    public const string FormatId = "ISAT";
    public const string HoleNote = "vz_hole";

    private static readonly HashSet<string> RootKeys = new(StringComparer.Ordinal) { "info", "objects" };
    private static readonly HashSet<string> ObjectKeys = new(StringComparer.Ordinal)
    {
        "category", "group", "segmentation", "area", "layer", "bbox", "iscrowd", "note", "shape_type"
    };

    /// <summary>從檔案讀取 ISAT JSON。</summary>
    public static IsatDocument ReadFile(string path)
    {
        if (!File.Exists(path))
            throw new StudioException($"找不到 ISAT JSON：{path}");
        return Read(File.ReadAllText(path, Encoding.UTF8));
    }

    /// <summary>解析 JSON 文字。</summary>
    public static IsatDocument Read(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new StudioException("ISAT JSON 根節點必須是物件。");
        if (!root.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object)
            throw new StudioException("ISAT JSON 缺少 info 區塊。");

        var result = new IsatDocument
        {
            Info = new IsatInfo
            {
                Description = ReadString(info, "description") ?? FormatId,
                Folder = ReadString(info, "folder") ?? "",
                Name = ReadString(info, "name") ?? "",
                Width = ReadInt(info, "width"),
                Height = ReadInt(info, "height"),
                Depth = info.TryGetProperty("depth", out var depth) && depth.ValueKind == JsonValueKind.Number
                    ? depth.GetInt32()
                    : 3,
                Note = ReadString(info, "note") ?? ""
            }
        };

        if (root.TryGetProperty("objects", out var objects) && objects.ValueKind == JsonValueKind.Array)
        {
            foreach (var obj in objects.EnumerateArray())
            {
                if (obj.ValueKind == JsonValueKind.Object)
                    result.Objects.Add(ReadObject(obj));
            }
        }

        foreach (var prop in root.EnumerateObject())
        {
            if (!RootKeys.Contains(prop.Name))
                result.Extra[prop.Name] = prop.Value.Clone();
        }

        return result;
    }

    /// <summary>寫成 UTF-8 JSON 文字。</summary>
    public static string Write(IsatDocument document)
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
            writer.WritePropertyName("info");
            writer.WriteStartObject();
            writer.WriteString("description", string.IsNullOrWhiteSpace(document.Info.Description) ? FormatId : document.Info.Description);
            writer.WriteString("folder", document.Info.Folder ?? "");
            writer.WriteString("name", document.Info.Name ?? "");
            writer.WriteNumber("width", document.Info.Width);
            writer.WriteNumber("height", document.Info.Height);
            writer.WriteNumber("depth", document.Info.Depth);
            writer.WriteString("note", document.Info.Note ?? "");
            writer.WriteEndObject();
            writer.WritePropertyName("objects");
            writer.WriteStartArray();
            foreach (var obj in document.Objects)
                WriteObject(writer, obj);
            writer.WriteEndArray();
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
    public static void WriteFile(string path, IsatDocument document)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, Write(document), new UTF8Encoding(false));
    }

    /// <summary>判斷是否為 ISAT JSON（info.description 為 ISAT，或同時有 info 與 objects）。</summary>
    public static bool LooksLikeIsat(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;
            if (!root.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object)
                return false;
            if (info.TryGetProperty("description", out var desc) && desc.ValueKind == JsonValueKind.String
                && string.Equals(desc.GetString(), FormatId, StringComparison.OrdinalIgnoreCase))
                return true;
            return root.TryGetProperty("objects", out var objects) && objects.ValueKind == JsonValueKind.Array;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>把 ISAT 物件轉成 LabelMe 形狀，方便共用柵格化。</summary>
    public static LabelmeDocument ToLabelme(IsatDocument isat)
    {
        var doc = new LabelmeDocument
        {
            ImagePath = isat.Info.Name,
            ImageWidth = isat.Info.Width,
            ImageHeight = isat.Info.Height,
            Description = isat.Info.Note
        };
        foreach (var obj in isat.Objects.OrderBy(o => o.Layer))
        {
            var shape = new LabelmeShapeRecord
            {
                Label = StripHoleSuffix(obj.Category),
                Points = [.. obj.Segmentation],
                GroupId = obj.Group,
                Description = obj.IsHole ? LabelmeJsonCodec.HoleDescription : obj.Note,
                ShapeType = string.IsNullOrWhiteSpace(obj.ShapeType) ? "polygon" : obj.ShapeType,
                Difficult = obj.IsCrowd
            };
            if (obj.IsHole)
                shape.Flags[LabelmeJsonCodec.HoleFlagName] = true;
            doc.Shapes.Add(shape);
        }

        return doc;
    }

    /// <summary>由 LabelMe 形狀產生 ISAT 文件。</summary>
    public static IsatDocument FromLabelme(LabelmeDocument labelme, string folder, string imageName, int depth)
    {
        var isat = new IsatDocument
        {
            Info = new IsatInfo
            {
                Description = FormatId,
                Folder = folder,
                Name = imageName,
                Width = labelme.ImageWidth,
                Height = labelme.ImageHeight,
                Depth = depth,
                Note = labelme.Description ?? ""
            }
        };

        int group = 1;
        int layer = 1;
        foreach (var shape in labelme.Shapes)
        {
            var points = ShapeRasterizer.ToPolygonPoints(shape);
            if (points.Count == 0)
                continue;
            double minX = points.Min(p => p.X), minY = points.Min(p => p.Y);
            double maxX = points.Max(p => p.X), maxY = points.Max(p => p.Y);
            isat.Objects.Add(new IsatObjectRecord
            {
                Category = shape.IsHole ? shape.Label + LabelmeJsonCodec.HoleLabelSuffix : shape.Label,
                Group = shape.GroupId ?? group,
                Segmentation = points,
                Area = ShapeRasterizer.PolygonArea(points),
                Layer = layer++,
                Bbox = [minX, minY, maxX, maxY],
                IsCrowd = shape.Difficult,
                Note = shape.IsHole ? HoleNote : (shape.Description ?? ""),
                ShapeType = "polygon"
            });
            group++;
        }

        return isat;
    }

    private static IsatObjectRecord ReadObject(JsonElement obj)
    {
        var record = new IsatObjectRecord
        {
            Category = ReadString(obj, "category") ?? "unknown",
            Group = obj.TryGetProperty("group", out var g) && g.ValueKind == JsonValueKind.Number ? g.GetInt32() : 0,
            Area = obj.TryGetProperty("area", out var a) && a.ValueKind == JsonValueKind.Number ? a.GetDouble() : 0,
            Layer = obj.TryGetProperty("layer", out var l) && l.ValueKind == JsonValueKind.Number ? l.GetDouble() : 1,
            Note = ReadString(obj, "note") ?? "",
            ShapeType = ReadString(obj, "shape_type") ?? "polygon"
        };

        if (obj.TryGetProperty("iscrowd", out var crowd))
        {
            record.IsCrowd = crowd.ValueKind == JsonValueKind.True
                || (crowd.ValueKind == JsonValueKind.Number && crowd.GetInt32() != 0);
        }

        if (obj.TryGetProperty("bbox", out var bbox) && bbox.ValueKind == JsonValueKind.Array && bbox.GetArrayLength() >= 4)
        {
            record.Bbox =
            [
                bbox[0].GetDouble(), bbox[1].GetDouble(), bbox[2].GetDouble(), bbox[3].GetDouble()
            ];
        }

        if (obj.TryGetProperty("segmentation", out var seg) && seg.ValueKind == JsonValueKind.Array)
            record.Segmentation = ReadSegmentation(seg);

        foreach (var prop in obj.EnumerateObject())
        {
            if (!ObjectKeys.Contains(prop.Name))
                record.Extra[prop.Name] = prop.Value.Clone();
        }

        return record;
    }

    private static List<(double X, double Y)> ReadSegmentation(JsonElement seg)
    {
        var points = new List<(double X, double Y)>();
        if (seg.GetArrayLength() == 0)
            return points;

        // 官方格式是 [[x,y], ...]；少數匯出會寫成扁平 [x,y,x,y,...]。
        if (seg[0].ValueKind == JsonValueKind.Array)
        {
            foreach (var pt in seg.EnumerateArray())
            {
                if (pt.ValueKind == JsonValueKind.Array && pt.GetArrayLength() >= 2)
                    points.Add((pt[0].GetDouble(), pt[1].GetDouble()));
            }

            return points;
        }

        var flat = seg.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Number).Select(v => v.GetDouble()).ToList();
        for (int i = 0; i + 1 < flat.Count; i += 2)
            points.Add((flat[i], flat[i + 1]));
        return points;
    }

    private static void WriteObject(Utf8JsonWriter writer, IsatObjectRecord obj)
    {
        writer.WriteStartObject();
        writer.WriteString("category", obj.Category ?? "");
        writer.WriteNumber("group", obj.Group);
        writer.WritePropertyName("segmentation");
        writer.WriteStartArray();
        foreach (var (x, y) in obj.Segmentation)
        {
            writer.WriteStartArray();
            writer.WriteNumberValue(JsonFinite.OrZero(x));
            writer.WriteNumberValue(JsonFinite.OrZero(y));
            writer.WriteEndArray();
        }

        writer.WriteEndArray();
        writer.WriteNumber("area", JsonFinite.OrZero(obj.Area));
        writer.WriteNumber("layer", obj.Layer);
        writer.WritePropertyName("bbox");
        writer.WriteStartArray();
        foreach (var v in obj.Bbox)
            writer.WriteNumberValue(JsonFinite.OrZero(v));
        writer.WriteEndArray();
        writer.WriteBoolean("iscrowd", obj.IsCrowd);
        writer.WriteString("note", obj.Note ?? "");
        writer.WriteString("shape_type", string.IsNullOrWhiteSpace(obj.ShapeType) ? "polygon" : obj.ShapeType);
        foreach (var extra in obj.Extra)
        {
            writer.WritePropertyName(extra.Key);
            extra.Value.WriteTo(writer);
        }

        writer.WriteEndObject();
    }

    private static string StripHoleSuffix(string category) =>
        category.EndsWith(LabelmeJsonCodec.HoleLabelSuffix, StringComparison.Ordinal)
            ? category[..^LabelmeJsonCodec.HoleLabelSuffix.Length]
            : category;

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int ReadInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;
}
