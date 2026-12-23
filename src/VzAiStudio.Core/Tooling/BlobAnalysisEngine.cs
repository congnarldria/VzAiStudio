using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Tooling;

/// <summary>斑點分析：二值化、形態學、連通元件、特徵與篩選。可改走 C# 腳本。</summary>
public static class BlobAnalysisEngine
{
    public static byte[] Binarize(byte[] gray, VisionToolDocument document)
    {
        var mask = new byte[gray.Length];
        int t = document.BlobThresholdMode switch
        {
            BlobThresholdMode.Otsu => ImagePreprocessEngine.OtsuThreshold(gray),
            BlobThresholdMode.DarkTarget => ImagePreprocessEngine.OtsuThreshold(gray),
            BlobThresholdMode.BrightTarget => ImagePreprocessEngine.OtsuThreshold(gray),
            _ => document.BlobThreshold
        };

        for (int i = 0; i < gray.Length; i++)
        {
            mask[i] = document.BlobThresholdMode switch
            {
                BlobThresholdMode.Range => gray[i] >= document.BlobThresholdLow && gray[i] <= document.BlobThresholdHigh ? (byte)1 : (byte)0,
                BlobThresholdMode.DarkTarget => gray[i] <= t ? (byte)1 : (byte)0,
                BlobThresholdMode.BrightTarget => gray[i] >= t ? (byte)1 : (byte)0,
                BlobThresholdMode.Manual => gray[i] >= document.BlobThreshold ? (byte)1 : (byte)0,
                _ => gray[i] >= t ? (byte)1 : (byte)0
            };
        }

        return mask;
    }

    public static List<VisionRegion> Analyze(RgbImageBuffer image, VisionToolDocument document)
    {
        var gray = VisionGeometry.ToGray(image);
        var mask = Binarize(gray, document);
        foreach (var step in document.MorphSteps.Where(s => s.Enabled))
            mask = VisionGeometry.Morph(mask, image.Width, image.Height, step.Op, step.KernelSize, step.Iterations);

        var regions = VisionGeometry.MaskToRegions(mask, image.Width, image.Height, gray, "斑點", document.BlobConnectivity);
        return Filter(regions, document.BlobFilter);
    }

    public static List<VisionRegion> Filter(IEnumerable<VisionRegion> regions, BlobFeatureFilter filter)
    {
        return regions.Where(r =>
            filter.Area.Accept(r.Area) &&
            filter.LongSide.Accept(r.LongSide) &&
            filter.ShortSide.Accept(r.ShortSide) &&
            filter.Roundness.Accept(r.Roundness) &&
            filter.FillRatio.Accept(r.FillRatio) &&
            filter.MeanGray.Accept(r.MeanGray) &&
            filter.Angle.Accept(r.AngleDeg)).ToList();
    }

    public static VisionToolImageResult Run(VisionToolDocument document, RgbImageBuffer image, string imageId, VisionScriptView view, VisionToolScriptEngine scripts)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        List<VisionRegion> regions;
        string message;
        if (document.BlobUseScript)
        {
            var script = scripts.RunBlobInfer(document.BlobScriptSource, image, view);
            if (!script.Success)
            {
                sw.Stop();
                return Fail(document, imageId, script.Message, sw.Elapsed.TotalMilliseconds);
            }

            regions = Filter(script.Regions, document.BlobFilter);
            message = $"斑點腳本完成：{regions.Count} 個區域。";
        }
        else
        {
            regions = Analyze(image, document);
            message = $"斑點分析完成：{regions.Count} 個區域。";
        }

        sw.Stop();
        return new VisionToolImageResult
        {
            ImageId = imageId,
            NodeId = document.NodeId,
            TypeId = document.TypeId,
            Success = true,
            Regions = regions,
            RegionCount = regions.Count,
            TotalArea = regions.Sum(r => r.Area),
            ElapsedMs = sw.Elapsed.TotalMilliseconds,
            Message = message + $" 耗時 {sw.Elapsed.TotalMilliseconds:0.00} ms。"
        };
    }

    private static VisionToolImageResult Fail(VisionToolDocument document, string imageId, string message, double ms) => new()
    {
        ImageId = imageId,
        NodeId = document.NodeId,
        TypeId = document.TypeId,
        Success = false,
        Message = message,
        ElapsedMs = ms
    };
}
