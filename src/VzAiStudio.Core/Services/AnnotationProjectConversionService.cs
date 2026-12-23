using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 把標注互轉結果寫回專案。工廠模式禁止呼叫。
/// </summary>
public static class AnnotationProjectConversionService
{
    public static int ConvertProjectImages(
        StudioSession session,
        OpenProjectState project,
        FlowNodeRecord source,
        FlowNodeRecord target,
        string direction,
        bool factoryMode)
    {
        FactoryModeService.EnsureNotAnnotating(factoryMode);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);

        int converted = 0;
        foreach (var image in project.Catalog.Images)
        {
            int width = Math.Max(1, image.Width);
            int height = Math.Max(1, image.Height);
            if (ConvertOne(session, project, source, target, image.Id, width, height, direction))
                converted++;
        }

        return converted;
    }

    public static bool ConvertOne(
        StudioSession session,
        OpenProjectState project,
        FlowNodeRecord source,
        FlowNodeRecord target,
        string imageId,
        int width,
        int height,
        string direction)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        return direction switch
        {
            "分割→檢測" => SegToDet(session, project, source, target, imageId, width, height),
            "檢測→分割" => DetToSeg(session, project, source, target, imageId, width, height),
            "OCR→檢測" => OcrToDet(session, project, source, target, imageId, width, height),
            "檢測→OCR" => DetToOcr(session, project, source, target, imageId, width, height),
            "檢測→定位" => DetToLoc(session, project, source, target, imageId, width, height, assembly: false),
            "定位→檢測" => LocToDet(session, project, source, target, imageId, width, height),
            "檢測→裝配檢查" => DetToLoc(session, project, source, target, imageId, width, height, assembly: true),
            "裝配檢查→檢測" => LocToDet(session, project, source, target, imageId, width, height),
            _ => throw new StudioException($"不支援的標注互轉方向：{direction}")
        };
    }

    private static bool SegToDet(StudioSession session, OpenProjectState project, FlowNodeRecord source, FlowNodeRecord target, string imageId, int width, int height)
    {
        var srcDoc = session.Segmentations.LoadOrCreate(project, source.Id);
        var canvas = session.Segmentations.LoadCanvas(project.RootPath, source.Id, imageId, "full", width, height);
        var boxes = AnnotationConversionService.SegmentationToDetection(canvas, srcDoc.Palette, imageId, "full");
        var dstDoc = session.Detections.LoadOrCreate(project, target.Id);
        session.Detections.SaveView(project.RootPath, dstDoc, imageId, "full", width, height, boxes, new byte[width * height]);
        return true;
    }

    private static bool DetToSeg(StudioSession session, OpenProjectState project, FlowNodeRecord source, FlowNodeRecord target, string imageId, int width, int height)
    {
        var boxes = session.Detections.LoadBoxes(project.RootPath, source.Id, imageId, "full");
        var canvas = AnnotationConversionService.DetectionToSegmentation(boxes, width, height);
        var dstDoc = session.Segmentations.LoadOrCreate(project, target.Id);
        session.Segmentations.SaveCanvas(project.RootPath, dstDoc, imageId, "full", canvas);
        return true;
    }

    private static bool OcrToDet(StudioSession session, OpenProjectState project, FlowNodeRecord source, FlowNodeRecord target, string imageId, int width, int height)
    {
        var chars = session.Ocrs.LoadBoxes(project.RootPath, source.Id, imageId, "full");
        var boxes = AnnotationConversionService.OcrToDetection(chars, width, height);
        var dstDoc = session.Detections.LoadOrCreate(project, target.Id);
        session.Detections.SaveView(project.RootPath, dstDoc, imageId, "full", width, height, boxes, new byte[width * height]);
        return true;
    }

    private static bool DetToOcr(StudioSession session, OpenProjectState project, FlowNodeRecord source, FlowNodeRecord target, string imageId, int width, int height)
    {
        var boxes = session.Detections.LoadBoxes(project.RootPath, source.Id, imageId, "full");
        var chars = AnnotationConversionService.DetectionToOcr(boxes, width, height);
        var dstDoc = session.Ocrs.LoadOrCreate(project, target.Id);
        session.Ocrs.SaveView(project.RootPath, dstDoc, imageId, "full", width, height, chars, new byte[width * height]);
        return true;
    }

    private static bool DetToLoc(StudioSession session, OpenProjectState project, FlowNodeRecord source, FlowNodeRecord target, string imageId, int width, int height, bool assembly)
    {
        var boxes = session.Detections.LoadBoxes(project.RootPath, source.Id, imageId, "full");
        List<LocationPoint> points = assembly
            ? AnnotationConversionService.DetectionToAssembly(boxes, width, height)
            : AnnotationConversionService.DetectionToLocation(boxes, width, height);
        if (assembly)
        {
            var asm = session.Assemblies.LoadOrCreate(project, target.Id);
            if (!asm.Images.TryGetValue(imageId, out var image))
                asm.Images[imageId] = image = new LocationImageRecord { ImageId = imageId };
            image.Views["full"] = new LocationViewRecord
            {
                ViewId = "full",
                Width = width,
                Height = height,
                Points = points.Select(p => p.Clone()).ToList()
            };
            image.Status = points.Count > 0 ? LocationImageStatus.Ng : image.Status;
            session.Assemblies.Save(project.RootPath, asm);
            return true;
        }

        var dstDoc = session.Locations.LoadOrCreate(project, target.Id);
        session.Locations.SaveView(project.RootPath, dstDoc, imageId, "full", width, height, points, new byte[width * height]);
        return true;
    }

    private static bool LocToDet(StudioSession session, OpenProjectState project, FlowNodeRecord source, FlowNodeRecord target, string imageId, int width, int height)
    {
        List<LocationPoint> points;
        if (string.Equals(source.TypeId, "assembly-check", StringComparison.OrdinalIgnoreCase))
        {
            var asm = session.Assemblies.LoadOrCreate(project, source.Id);
            points = asm.Images.TryGetValue(imageId, out var rec) && rec.Views.TryGetValue("full", out var view)
                ? view.Points
                : [];
        }
        else
        {
            points = session.Locations.LoadPoints(project.RootPath, source.Id, imageId, "full");
        }

        var boxes = AnnotationConversionService.LocationToDetection(points, width, height);
        var dstDoc = session.Detections.LoadOrCreate(project, target.Id);
        session.Detections.SaveView(project.RootPath, dstDoc, imageId, "full", width, height, boxes, new byte[width * height]);
        return true;
    }
}
