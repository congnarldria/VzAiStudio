using VzAiStudio.Core.AssemblyCheck;
using VzAiStudio.Core.Classification;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Core.VlmDetection;

namespace VzAiStudio.Core.Training;

/// <summary>
/// 五個非分割模組（檢測、分類、定位、OCR、VLM）的統一視圖連動訓練樣本建構器。
/// 若上游有已套用的視圖轉換，會對每個已套用視圖實際裁切影像並讀取該 viewId 對應標注；
/// 沒有上游視圖轉換或尚未套用時，安全回退為整張原圖（full）。
/// </summary>
public static class ModuleViewSampleBuilder
{
    public static List<DetectionTrainSample> BuildDetectionSamples(
        OpenProjectState project,
        string nodeId,
        IEnumerable<string> imageIds,
        Func<string, RgbImageBuffer?> loadImage,
        DetectionService detections,
        ViewConverterService viewConverters)
    {
        var samples = new List<DetectionTrainSample>();
        foreach (var imageId in imageIds)
        {
            var source = loadImage(imageId);
            if (source is null)
                continue;

            var targets = UpstreamViewResolver.ResolveExecutionTargets(
                project.Flow, nodeId, imageId, vcId => viewConverters.PeekOrDefault(project.RootPath, vcId));
            foreach (var target in targets)
            {
                var cropped = ViewImageCropper.Crop(source, target.View);
                var boxes = detections.LoadBoxes(project.RootPath, nodeId, imageId, target.ViewId);
                var ignore = detections.LoadIgnore(project.RootPath, nodeId, imageId, target.ViewId, cropped.Width, cropped.Height);
                samples.Add(new DetectionTrainSample
                {
                    ImageId = UpstreamViewResolver.MakeSampleId(imageId, target.ViewId),
                    Width = cropped.Width,
                    Height = cropped.Height,
                    Channels = cropped.ModelChannels,
                    Image = cropped.ModelBytes,
                    Ignore = ignore,
                    Boxes = boxes
                });
            }
        }

        return samples;
    }

    public static List<ClassificationTrainSample> BuildClassificationSamples(
        OpenProjectState project,
        string nodeId,
        ClassificationAnnotationDocument labels,
        IEnumerable<string> imageIds,
        Func<string, RgbImageBuffer?> loadImage,
        ClassificationService classifications,
        ViewConverterService viewConverters)
    {
        var samples = new List<ClassificationTrainSample>();
        foreach (var imageId in imageIds)
        {
            var source = loadImage(imageId);
            if (source is null)
                continue;

            var targets = UpstreamViewResolver.ResolveExecutionTargets(
                project.Flow, nodeId, imageId, vcId => viewConverters.PeekOrDefault(project.RootPath, vcId));
            foreach (var target in targets)
            {
                byte classId = ClassificationService.GetViewClassId(labels, imageId, target.ViewId);
                if (classId == 0)
                    continue;

                var cropped = ViewImageCropper.Crop(source, target.View);
                var ignore = classifications.LoadIgnore(project.RootPath, nodeId, imageId, target.ViewId, cropped.Width, cropped.Height);
                var copy = (byte[])cropped.Rgb.Clone();
                ClassificationService.WeakenIgnore(copy, cropped.Width, cropped.Height, 3, ignore);
                samples.Add(new ClassificationTrainSample
                {
                    ImageId = UpstreamViewResolver.MakeSampleId(imageId, target.ViewId),
                    Width = cropped.Width,
                    Height = cropped.Height,
                    Channels = 3,
                    Image = copy,
                    ClassId = classId
                });
            }
        }

        return samples;
    }

    public static List<LocationTrainSample> BuildLocationSamples(
        OpenProjectState project,
        string nodeId,
        bool isAssembly,
        IEnumerable<string> imageIds,
        Func<string, RgbImageBuffer?> loadImage,
        LocationService locations,
        AssemblyCheckService assemblies,
        ViewConverterService viewConverters)
    {
        var samples = new List<LocationTrainSample>();
        AssemblyAnnotationDocument? asmDoc = isAssembly ? assemblies.LoadOrCreate(project, nodeId) : null;

        foreach (var imageId in imageIds)
        {
            var source = loadImage(imageId);
            if (source is null)
                continue;

            var targets = UpstreamViewResolver.ResolveExecutionTargets(
                project.Flow, nodeId, imageId, vcId => viewConverters.PeekOrDefault(project.RootPath, vcId));
            foreach (var target in targets)
            {
                var cropped = ViewImageCropper.Crop(source, target.View);
                List<LocationPoint> points;
                byte[] ignore;
                if (isAssembly)
                {
                    points = asmDoc!.Images.TryGetValue(imageId, out var rec) &&
                             rec.Views.TryGetValue(target.ViewId, out var viewRec)
                        ? viewRec.Points.Select(p => p.Clone()).ToList()
                        : [];
                    ignore = new byte[cropped.Width * cropped.Height];
                }
                else
                {
                    points = locations.LoadPoints(project.RootPath, nodeId, imageId, target.ViewId);
                    ignore = locations.LoadIgnore(project.RootPath, nodeId, imageId, target.ViewId, cropped.Width, cropped.Height);
                }

                if (points.Count == 0)
                    continue;

                samples.Add(new LocationTrainSample
                {
                    ImageId = UpstreamViewResolver.MakeSampleId(imageId, target.ViewId),
                    Width = cropped.Width,
                    Height = cropped.Height,
                    Channels = cropped.ModelChannels,
                    Image = cropped.ModelBytes,
                    Ignore = ignore,
                    Points = points
                });
            }
        }

        return samples;
    }

    public static List<OcrTrainSample> BuildOcrSamples(
        OpenProjectState project,
        string nodeId,
        IEnumerable<string> imageIds,
        Func<string, RgbImageBuffer?> loadImage,
        OcrService ocrs,
        ViewConverterService viewConverters)
    {
        var samples = new List<OcrTrainSample>();
        foreach (var imageId in imageIds)
        {
            var source = loadImage(imageId);
            if (source is null)
                continue;

            var targets = UpstreamViewResolver.ResolveExecutionTargets(
                project.Flow, nodeId, imageId, vcId => viewConverters.PeekOrDefault(project.RootPath, vcId));
            foreach (var target in targets)
            {
                var boxes = ocrs.LoadBoxes(project.RootPath, nodeId, imageId, target.ViewId);
                if (boxes.Count == 0)
                    continue;

                var cropped = ViewImageCropper.Crop(source, target.View);
                var ignore = ocrs.LoadIgnore(project.RootPath, nodeId, imageId, target.ViewId, cropped.Width, cropped.Height);
                samples.Add(new OcrTrainSample
                {
                    ImageId = UpstreamViewResolver.MakeSampleId(imageId, target.ViewId),
                    Width = cropped.Width,
                    Height = cropped.Height,
                    Channels = cropped.ModelChannels,
                    Image = cropped.ModelBytes,
                    Ignore = ignore,
                    Boxes = boxes
                });
            }
        }

        return samples;
    }

    public static List<VlmTrainSample> BuildVlmSamples(
        OpenProjectState project,
        string nodeId,
        VlmAnnotationDocument document,
        IEnumerable<string> imageIds,
        Func<string, RgbImageBuffer?> loadImage,
        VlmDetectionService vlmDetections,
        ViewConverterService viewConverters)
    {
        var samples = new List<VlmTrainSample>();
        foreach (var imageId in imageIds)
        {
            var source = loadImage(imageId);
            if (source is null)
                continue;

            var targets = UpstreamViewResolver.ResolveExecutionTargets(
                project.Flow, nodeId, imageId, vcId => viewConverters.PeekOrDefault(project.RootPath, vcId));
            foreach (var target in targets)
            {
                var boxes = vlmDetections.LoadBoxes(project.RootPath, nodeId, imageId, target.ViewId);
                bool isOk = document.Images.TryGetValue(imageId, out var rec) && rec.Status == VlmImageStatus.Ok;
                if (boxes.Count == 0 && !isOk)
                    continue;

                var cropped = ViewImageCropper.Crop(source, target.View);
                var ignore = vlmDetections.LoadIgnore(project.RootPath, nodeId, imageId, target.ViewId, cropped.Width, cropped.Height);
                samples.Add(new VlmTrainSample
                {
                    ImageId = UpstreamViewResolver.MakeSampleId(imageId, target.ViewId),
                    Width = cropped.Width,
                    Height = cropped.Height,
                    Channels = cropped.ModelChannels,
                    Image = cropped.ModelBytes,
                    Ignore = ignore,
                    Boxes = boxes
                });
            }
        }

        return samples;
    }
}
