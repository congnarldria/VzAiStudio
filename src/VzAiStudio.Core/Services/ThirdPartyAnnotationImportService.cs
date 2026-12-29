using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.ExternalLabeling;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Services;

public sealed class ThirdPartyImportResult
{
    public List<DetectionBox> Boxes { get; } = new();
    public List<ThirdPartyPolygon> Polygons { get; } = new();
    public int ImageWidth { get; set; }
    public int ImageHeight { get; set; }
    public string ImageFileName { get; set; } = "";
}

public sealed class ThirdPartyPolygon
{
    public string Label { get; set; } = "";
    public List<(double X, double Y)> Points { get; set; } = new();
    public bool IsHole { get; set; }
    public int? GroupId { get; set; }
    public string ShapeType { get; set; } = "polygon";
    public LabelmeShapeRecord? SourceShape { get; set; }
}

/// <summary>匯入 Labelme JSON 與 LabelImg XML／JSON。</summary>
public static class ThirdPartyAnnotationImportService
{
    public static ThirdPartyImportResult ImportLabelme(string jsonPath)
    {
        if (!File.Exists(jsonPath))
            throw new StudioException($"找不到 Labelme 檔：{jsonPath}");
        return FromLabelme(LabelmeJsonCodec.ReadFile(jsonPath));
    }

    /// <summary>把已解析的 LabelMe／X-AnyLabeling 文件轉成匯入結果。</summary>
    public static ThirdPartyImportResult FromLabelme(LabelmeDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var result = new ThirdPartyImportResult
        {
            ImageWidth = document.ImageWidth,
            ImageHeight = document.ImageHeight,
            ImageFileName = document.ImagePath
        };

        byte classId = 1;
        var classMap = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        foreach (var shape in document.Shapes)
        {
            var label = StripHoleLabel(string.IsNullOrWhiteSpace(shape.Label) ? "object" : shape.Label);
            if (!classMap.TryGetValue(label, out var id))
            {
                id = classId++;
                classMap[label] = id;
            }

            var points = ShapeRasterizer.ToPolygonPoints(shape);
            if (points.Count == 0 && shape.Points.Count == 0)
                continue;
            if (points.Count == 0)
                points = [.. shape.Points];

            result.Polygons.Add(new ThirdPartyPolygon
            {
                Label = label,
                Points = points,
                IsHole = shape.IsHole,
                GroupId = shape.GroupId,
                ShapeType = shape.ShapeType,
                SourceShape = shape
            });

            if (!shape.IsHole)
                result.Boxes.Add(ShapeRasterizer.ToBox(shape, id, result.ImageWidth, result.ImageHeight));
        }

        return result;
    }

    /// <summary>讀取 ISAT JSON 並轉成與 LabelMe 相同的匯入結果。</summary>
    public static ThirdPartyImportResult ImportIsat(string jsonPath)
    {
        if (!File.Exists(jsonPath))
            throw new StudioException($"找不到 ISAT 檔：{jsonPath}");
        return FromLabelme(IsatJsonCodec.ToLabelme(IsatJsonCodec.ReadFile(jsonPath)));
    }

    private static string StripHoleLabel(string label) =>
        label.EndsWith(LabelmeJsonCodec.HoleLabelSuffix, StringComparison.Ordinal)
            ? label[..^LabelmeJsonCodec.HoleLabelSuffix.Length]
            : label;

    public static ThirdPartyImportResult ImportLabelImgXml(string xmlPath)
    {
        if (!File.Exists(xmlPath))
            throw new StudioException($"找不到 LabelImg XML：{xmlPath}");
        var xml = XDocument.Load(xmlPath);
        var root = xml.Root ?? throw new StudioException("LabelImg XML 缺少根節點。");
        var result = new ThirdPartyImportResult
        {
            ImageFileName = root.Element("filename")?.Value ?? "",
            ImageWidth = ParseInt(root.Element("size")?.Element("width")?.Value),
            ImageHeight = ParseInt(root.Element("size")?.Element("height")?.Value)
        };

        byte classId = 1;
        var classMap = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        foreach (var obj in root.Elements("object"))
        {
            var name = obj.Element("name")?.Value ?? "object";
            if (!classMap.TryGetValue(name, out var id))
            {
                id = classId++;
                classMap[name] = id;
            }

            var box = obj.Element("bndbox");
            if (box is null)
                continue;
            double xmin = ParseDouble(box.Element("xmin")?.Value);
            double ymin = ParseDouble(box.Element("ymin")?.Value);
            double xmax = ParseDouble(box.Element("xmax")?.Value);
            double ymax = ParseDouble(box.Element("ymax")?.Value);
            result.Boxes.Add(RectToBox((xmin, ymin), (xmax, ymax), id, result.ImageWidth, result.ImageHeight));
        }

        return result;
    }

    public static ThirdPartyImportResult ImportLabelImgJson(string jsonPath)
    {
        if (!File.Exists(jsonPath))
            throw new StudioException($"找不到 LabelImg JSON：{jsonPath}");
        using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
        var root = doc.RootElement;
        var result = new ThirdPartyImportResult();

        JsonElement boxes = default;
        bool hasBoxes = false;
        if (root.ValueKind == JsonValueKind.Array)
        {
            boxes = root;
            hasBoxes = true;
        }
        else if (root.TryGetProperty("shapes", out var shapes))
        {
            return ImportLabelme(jsonPath);
        }
        else if (root.TryGetProperty("boxes", out var b))
        {
            boxes = b;
            hasBoxes = true;
            result.ImageFileName = root.TryGetProperty("filename", out var fn) ? fn.GetString() ?? "" : "";
            result.ImageWidth = root.TryGetProperty("width", out var w) ? w.GetInt32() : 0;
            result.ImageHeight = root.TryGetProperty("height", out var h) ? h.GetInt32() : 0;
        }

        if (!hasBoxes)
            throw new StudioException("LabelImg JSON 無法辨識框清單。");

        byte classId = 1;
        foreach (var item in boxes.EnumerateArray())
        {
            double x = GetNum(item, "x", "xmin");
            double y = GetNum(item, "y", "ymin");
            double w = item.TryGetProperty("width", out var ww) ? ww.GetDouble() : GetNum(item, "xmax") - x;
            double h = item.TryGetProperty("height", out var hh) ? hh.GetDouble() : GetNum(item, "ymax") - y;
            var box = new DetectionBox
            {
                ClassId = classId,
                X = x,
                Y = y,
                Width = Math.Max(1, w),
                Height = Math.Max(1, h)
            };
            if (result.ImageWidth > 0 && result.ImageHeight > 0)
                box.ClampTo(result.ImageWidth, result.ImageHeight);
            result.Boxes.Add(box);
        }

        return result;
    }

    /// <summary>把第三方標注寫入目前專案對應影像。工廠模式禁止。</summary>
    public static int ApplyToProject(
        StudioSession session,
        OpenProjectState project,
        FlowNodeRecord node,
        ThirdPartyImportResult imported,
        bool factoryMode)
    {
        FactoryModeService.EnsureNotAnnotating(factoryMode);
        var image = project.Catalog.Images.FirstOrDefault(i =>
            string.Equals(i.FileName, Path.GetFileName(imported.ImageFileName), StringComparison.OrdinalIgnoreCase))
            ?? throw new StudioException($"專案中找不到對應影像：{imported.ImageFileName}");
        int width = Math.Max(1, imported.ImageWidth > 0 ? imported.ImageWidth : image.Width);
        int height = Math.Max(1, imported.ImageHeight > 0 ? imported.ImageHeight : image.Height);

        if (string.Equals(node.TypeId, "segment", StringComparison.OrdinalIgnoreCase))
        {
            var doc = session.Segmentations.LoadOrCreate(project, node.Id);
            var canvas = PolygonsToMask(imported, doc.Palette);
            if (canvas.Width != width || canvas.Height != height)
                canvas = AnnotationConversionService.DetectionToSegmentation(imported.Boxes, width, height);
            session.Segmentations.SaveCanvas(project.RootPath, doc, image.Id, "full", canvas);
            return imported.Polygons.Count + imported.Boxes.Count;
        }

        if (string.Equals(node.TypeId, "detection", StringComparison.OrdinalIgnoreCase))
        {
            var doc = session.Detections.LoadOrCreate(project, node.Id);
            session.Detections.SaveView(project.RootPath, doc, image.Id, "full", width, height, imported.Boxes, new byte[width * height]);
            return imported.Boxes.Count;
        }

        if (string.Equals(node.TypeId, "vlm-detection", StringComparison.OrdinalIgnoreCase))
        {
            var doc = session.VlmDetections.LoadOrCreate(project, node.Id);
            var vlmBoxes = imported.Boxes.Select(b => new VzAiStudio.Core.VlmDetection.VlmBox
            {
                ClassId = b.ClassId,
                X = b.X,
                Y = b.Y,
                Width = b.Width,
                Height = b.Height,
                Score = b.Score
            }).ToList();
            session.VlmDetections.SaveView(project.RootPath, doc, image.Id, "full", width, height, vlmBoxes, new byte[width * height]);
            return vlmBoxes.Count;
        }

        throw new StudioException("第三方標注目前支援寫入分割或檢測模組。");
    }

    public static MaskCanvas PolygonsToMask(ThirdPartyImportResult imported, LabelPalette palette)
    {
        int width = Math.Max(1, imported.ImageWidth);
        int height = Math.Max(1, imported.ImageHeight);
        var canvas = new MaskCanvas(width, height);
        byte nextId = 1;
        var classIds = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        byte Resolve(string name)
        {
            if (classIds.TryGetValue(name, out var cached))
                return cached;
            var label = palette.Classes.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
            byte id = label?.Id ?? nextId++;
            classIds[name] = id;
            return id;
        }

        // 依類別先填外輪廓再挖孔，避免其他類別填進孔洞後又被清掉。
        foreach (var group in imported.Polygons.GroupBy(p => p.Label, StringComparer.OrdinalIgnoreCase))
        {
            byte id = Resolve(group.Key);
            foreach (var poly in group.Where(p => !p.IsHole))
                ShapeRasterizer.FillPolygon(canvas, poly.Points, id, clear: false);
            foreach (var poly in group.Where(p => p.IsHole))
                ShapeRasterizer.FillPolygon(canvas, poly.Points, id, clear: true);
        }

        if (imported.Polygons.Count == 0)
        {
            foreach (var box in imported.Boxes)
            {
                var filled = AnnotationConversionService.DetectionToSegmentation([box], width, height);
                for (int i = 0; i < canvas.Defect.Length; i++)
                {
                    if (filled.Defect[i] != 0)
                        canvas.Defect[i] = filled.Defect[i];
                }
            }
        }

        return canvas;
    }

    private static DetectionBox RectToBox((double X, double Y) a, (double X, double Y) b, byte classId, int width, int height)
    {
        var box = new DetectionBox
        {
            ClassId = classId,
            X = Math.Min(a.X, b.X),
            Y = Math.Min(a.Y, b.Y),
            Width = Math.Abs(a.X - b.X),
            Height = Math.Abs(a.Y - b.Y)
        };
        if (width > 0 && height > 0)
            box.ClampTo(width, height);
        return box;
    }

    private static int ParseInt(string? text) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;

    private static double ParseDouble(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

    private static double GetNum(JsonElement item, params string[] names)
    {
        foreach (var name in names)
        {
            if (item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number)
                return v.GetDouble();
        }

        return 0;
    }
}
