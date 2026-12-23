using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Exceptions;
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
}

/// <summary>匯入 Labelme JSON 與 LabelImg XML／JSON。</summary>
public static class ThirdPartyAnnotationImportService
{
    public static ThirdPartyImportResult ImportLabelme(string jsonPath)
    {
        if (!File.Exists(jsonPath))
            throw new StudioException($"找不到 Labelme 檔：{jsonPath}");
        using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
        var root = doc.RootElement;
        var result = new ThirdPartyImportResult
        {
            ImageWidth = root.TryGetProperty("imageWidth", out var w) ? w.GetInt32() : 0,
            ImageHeight = root.TryGetProperty("imageHeight", out var h) ? h.GetInt32() : 0,
            ImageFileName = root.TryGetProperty("imagePath", out var p) ? p.GetString() ?? "" : ""
        };

        if (!root.TryGetProperty("shapes", out var shapes) || shapes.ValueKind != JsonValueKind.Array)
            return result;

        byte classId = 1;
        var classMap = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        foreach (var shape in shapes.EnumerateArray())
        {
            var label = shape.TryGetProperty("label", out var lb) ? lb.GetString() ?? "object" : "object";
            if (!classMap.TryGetValue(label, out var id))
            {
                id = classId++;
                classMap[label] = id;
            }

            var type = shape.TryGetProperty("shape_type", out var st) ? st.GetString() ?? "polygon" : "polygon";
            var points = ReadPoints(shape);
            if (points.Count == 0)
                continue;

            if (string.Equals(type, "rectangle", StringComparison.OrdinalIgnoreCase) && points.Count >= 2)
            {
                result.Boxes.Add(RectToBox(points[0], points[1], id, result.ImageWidth, result.ImageHeight));
            }
            else
            {
                result.Polygons.Add(new ThirdPartyPolygon { Label = label, Points = points });
                var minX = points.Min(pt => pt.X);
                var minY = points.Min(pt => pt.Y);
                var maxX = points.Max(pt => pt.X);
                var maxY = points.Max(pt => pt.Y);
                result.Boxes.Add(RectToBox((minX, minY), (maxX, maxY), id, result.ImageWidth, result.ImageHeight));
            }
        }

        return result;
    }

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
        foreach (var poly in imported.Polygons)
        {
            var label = palette.Classes.FirstOrDefault(c => string.Equals(c.Name, poly.Label, StringComparison.OrdinalIgnoreCase));
            byte id = label?.Id ?? nextId++;
            FillPolygon(canvas, poly.Points, id);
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

    private static List<(double X, double Y)> ReadPoints(JsonElement shape)
    {
        var points = new List<(double X, double Y)>();
        if (!shape.TryGetProperty("points", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return points;
        foreach (var pt in arr.EnumerateArray())
        {
            if (pt.ValueKind != JsonValueKind.Array || pt.GetArrayLength() < 2)
                continue;
            points.Add((pt[0].GetDouble(), pt[1].GetDouble()));
        }

        return points;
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

    private static void FillPolygon(MaskCanvas canvas, List<(double X, double Y)> points, byte classId)
    {
        if (points.Count < 3)
            return;
        int minY = Math.Clamp((int)Math.Floor(points.Min(p => p.Y)), 0, canvas.Height - 1);
        int maxY = Math.Clamp((int)Math.Ceiling(points.Max(p => p.Y)), 0, canvas.Height - 1);
        for (int y = minY; y <= maxY; y++)
        {
            var xs = new List<double>();
            for (int i = 0, j = points.Count - 1; i < points.Count; j = i++)
            {
                var pi = points[i];
                var pj = points[j];
                if ((pi.Y > y) == (pj.Y > y))
                    continue;
                double x = (pj.X - pi.X) * (y - pi.Y) / ((pj.Y - pi.Y) == 0 ? 1e-9 : (pj.Y - pi.Y)) + pi.X;
                xs.Add(x);
            }

            xs.Sort();
            for (int k = 0; k + 1 < xs.Count; k += 2)
            {
                int x0 = Math.Clamp((int)Math.Ceiling(xs[k]), 0, canvas.Width);
                int x1 = Math.Clamp((int)Math.Floor(xs[k + 1]), 0, canvas.Width - 1);
                for (int x = x0; x <= x1; x++)
                    canvas.Defect[canvas.Index(x, y)] = classId;
            }
        }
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
