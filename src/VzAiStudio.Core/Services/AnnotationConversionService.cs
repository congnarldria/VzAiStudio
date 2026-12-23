using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 標注互轉：分割↔檢測、OCR↔檢測、檢測↔定位／裝配檢查。純幾何轉換，不依賴 WPF。
/// </summary>
public static class AnnotationConversionService
{
    public static List<DetectionBox> SegmentationToDetection(
        MaskCanvas canvas,
        LabelPalette palette,
        string imageId = "img",
        string viewId = "full")
    {
        var components = ConnectedComponentEngine.Extract(canvas, imageId, viewId, palette, includeFocus: false, includeIgnore: false);
        var boxes = new List<DetectionBox>();
        foreach (var c in components.Where(x => x.Layer == AnnotationLayerType.Defect))
        {
            var box = new DetectionBox
            {
                ClassId = c.ClassId,
                X = c.X,
                Y = c.Y,
                Width = Math.Max(1, c.Width),
                Height = Math.Max(1, c.Height),
                Score = 1
            };
            box.ClampTo(canvas.Width, canvas.Height);
            boxes.Add(box);
        }

        return boxes;
    }

    public static MaskCanvas DetectionToSegmentation(
        IEnumerable<DetectionBox> boxes,
        int width,
        int height)
    {
        var canvas = new MaskCanvas(width, height);
        foreach (var box in boxes)
        {
            var clone = box.Clone();
            clone.ClampTo(width, height);
            int x0 = (int)Math.Floor(clone.X);
            int y0 = (int)Math.Floor(clone.Y);
            int x1 = (int)Math.Ceiling(clone.X + clone.Width);
            int y1 = (int)Math.Ceiling(clone.Y + clone.Height);
            x0 = Math.Clamp(x0, 0, width);
            y0 = Math.Clamp(y0, 0, height);
            x1 = Math.Clamp(x1, 0, width);
            y1 = Math.Clamp(y1, 0, height);
            for (int y = y0; y < y1; y++)
            {
                for (int x = x0; x < x1; x++)
                    canvas.Defect[canvas.Index(x, y)] = clone.ClassId;
            }
        }

        return canvas;
    }

    public static List<DetectionBox> OcrToDetection(IEnumerable<OcrCharBox> chars, int width, int height)
    {
        var boxes = new List<DetectionBox>();
        foreach (var c in chars)
        {
            var box = new DetectionBox
            {
                ClassId = c.ClassId,
                X = c.X,
                Y = c.Y,
                Width = c.Width,
                Height = c.Height,
                Score = c.Score
            };
            box.ClampTo(width, height);
            boxes.Add(box);
        }

        return boxes;
    }

    public static List<OcrCharBox> DetectionToOcr(IEnumerable<DetectionBox> boxes, int width, int height)
    {
        var chars = new List<OcrCharBox>();
        foreach (var box in boxes)
        {
            var c = new OcrCharBox
            {
                ClassId = box.ClassId,
                Text = "",
                X = box.X,
                Y = box.Y,
                Width = box.Width,
                Height = box.Height,
                Score = box.Score
            };
            c.ClampTo(width, height);
            chars.Add(c);
        }

        return chars;
    }

    public static List<LocationPoint> DetectionToLocation(IEnumerable<DetectionBox> boxes, int width, int height)
    {
        var points = new List<LocationPoint>();
        foreach (var box in boxes)
        {
            var p = new LocationPoint
            {
                ClassId = box.ClassId,
                X = box.CenterX,
                Y = box.CenterY,
                Width = Math.Max(1, box.Width),
                Height = Math.Max(1, box.Height),
                Score = box.Score
            };
            p.ClampTo(width, height);
            points.Add(p);
        }

        return points;
    }

    public static List<DetectionBox> LocationToDetection(IEnumerable<LocationPoint> points, int width, int height)
    {
        var boxes = new List<DetectionBox>();
        foreach (var p in points)
        {
            var box = new DetectionBox
            {
                ClassId = p.ClassId,
                X = p.X - p.Width * 0.5,
                Y = p.Y - p.Height * 0.5,
                Width = Math.Max(1, p.Width),
                Height = Math.Max(1, p.Height),
                Score = p.Score
            };
            box.ClampTo(width, height);
            boxes.Add(box);
        }

        return boxes;
    }

    public static List<LocationPoint> DetectionToAssembly(IEnumerable<DetectionBox> boxes, int width, int height)
        => DetectionToLocation(boxes, width, height);

    public static List<DetectionBox> AssemblyToDetection(IEnumerable<LocationPoint> points, int width, int height)
        => LocationToDetection(points, width, height);
}
