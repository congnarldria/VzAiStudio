using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Tooling;

/// <summary>可排序、可開關的影像預處理步驟鏈。輸出仍是影像。</summary>
public static class ImagePreprocessEngine
{
    public static RgbImageBuffer Apply(RgbImageBuffer source, IEnumerable<PreprocessStep> steps)
    {
        var current = VisionGeometry.Clone(source);
        foreach (var step in steps)
        {
            if (!step.Enabled)
                continue;
            current = ApplyStep(current, step);
        }

        return current;
    }

    public static RgbImageBuffer ApplyStep(RgbImageBuffer source, PreprocessStep step)
    {
        return step.Kind switch
        {
            PreprocessStepKind.Grayscale => ToGrayImage(source),
            PreprocessStepKind.Invert => Invert(source),
            PreprocessStepKind.Brightness => Brightness(source, step.Param1),
            PreprocessStepKind.Illumination => Illumination(source, Math.Max(3, step.KernelSize | 1)),
            PreprocessStepKind.ContrastLinear => ContrastLinear(source, step.Param1 == 0 ? 1 : step.Param1, step.Param2),
            PreprocessStepKind.ContrastStretch => ContrastStretch(source),
            PreprocessStepKind.GaussianBlur => Gaussian(source, Math.Max(3, step.KernelSize | 1)),
            PreprocessStepKind.MedianBlur => Median(source, Math.Max(3, step.KernelSize | 1)),
            PreprocessStepKind.Sharpen => Unsharp(source, step.Param1 <= 0 ? 1.0 : step.Param1, Math.Max(3, step.KernelSize | 1)),
            PreprocessStepKind.Denoise => Median(Gaussian(source, 3), 3),
            PreprocessStepKind.ThresholdManual => Threshold(source, (int)Math.Clamp(step.Param1 == 0 ? 128 : step.Param1, 0, 255)),
            PreprocessStepKind.ThresholdOtsu => Threshold(source, OtsuThreshold(VisionGeometry.ToGray(source))),
            _ => VisionGeometry.Clone(source)
        };
    }

    public static int OtsuThreshold(byte[] gray)
    {
        var hist = new int[256];
        foreach (var g in gray)
            hist[g]++;
        int total = gray.Length;
        double sum = 0;
        for (int i = 0; i < 256; i++)
            sum += i * hist[i];

        double sumB = 0;
        int wB = 0;
        double maxVar = -1;
        int threshold = 128;
        for (int t = 0; t < 256; t++)
        {
            wB += hist[t];
            if (wB == 0)
                continue;
            int wF = total - wB;
            if (wF == 0)
                break;
            sumB += t * hist[t];
            double mB = sumB / wB;
            double mF = (sum - sumB) / wF;
            double between = wB * (double)wF * (mB - mF) * (mB - mF);
            if (between > maxVar)
            {
                maxVar = between;
                threshold = t;
            }
        }

        return threshold;
    }

    public static VisionToolImageResult Run(VisionToolDocument document, RgbImageBuffer source, string imageId, string? cacheRelativePath)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var output = Apply(source, document.PreprocessSteps);
        sw.Stop();
        int diff = VisionGeometry.CountImageDiff(source, output);
        return new VisionToolImageResult
        {
            ImageId = imageId,
            NodeId = document.NodeId,
            TypeId = document.TypeId,
            Success = true,
            OutputWidth = output.Width,
            OutputHeight = output.Height,
            CacheRelativePath = cacheRelativePath,
            ElapsedMs = sw.Elapsed.TotalMilliseconds,
            Message = $"預處理完成：前後差異 {diff} 像素，耗時 {sw.Elapsed.TotalMilliseconds:0.00} ms。"
        };
    }

    private static RgbImageBuffer ToGrayImage(RgbImageBuffer source) =>
        RgbImageBuffer.FromGray(source.Width, source.Height, VisionGeometry.ToGray(source));

    private static RgbImageBuffer Invert(RgbImageBuffer source)
    {
        var rgb = new byte[source.Rgb.Length];
        for (int i = 0; i < rgb.Length; i++)
            rgb[i] = (byte)(255 - source.Rgb[i]);
        return new RgbImageBuffer(source.Width, source.Height, rgb, source.IsGrayscale);
    }

    private static RgbImageBuffer Brightness(RgbImageBuffer source, double delta)
    {
        var rgb = new byte[source.Rgb.Length];
        int d = (int)Math.Round(delta);
        for (int i = 0; i < rgb.Length; i++)
            rgb[i] = (byte)Math.Clamp(source.Rgb[i] + d, 0, 255);
        return new RgbImageBuffer(source.Width, source.Height, rgb, source.IsGrayscale);
    }

    private static RgbImageBuffer ContrastLinear(RgbImageBuffer source, double contrast, double brightness)
    {
        var rgb = new byte[source.Rgb.Length];
        for (int i = 0; i < rgb.Length; i++)
            rgb[i] = (byte)Math.Clamp((source.Rgb[i] - 128) * contrast + 128 + brightness, 0, 255);
        return new RgbImageBuffer(source.Width, source.Height, rgb, source.IsGrayscale);
    }

    private static RgbImageBuffer ContrastStretch(RgbImageBuffer source)
    {
        byte min = 255, max = 0;
        foreach (var v in source.Rgb)
        {
            min = Math.Min(min, v);
            max = Math.Max(max, v);
        }

        if (max <= min)
            return VisionGeometry.Clone(source);
        var rgb = new byte[source.Rgb.Length];
        double scale = 255.0 / (max - min);
        for (int i = 0; i < rgb.Length; i++)
            rgb[i] = (byte)Math.Clamp((source.Rgb[i] - min) * scale, 0, 255);
        return new RgbImageBuffer(source.Width, source.Height, rgb, source.IsGrayscale);
    }

    private static RgbImageBuffer Illumination(RgbImageBuffer source, int kernel)
    {
        var blur = Gaussian(source, Math.Max(kernel, 9));
        var rgb = new byte[source.Rgb.Length];
        for (int i = 0; i < rgb.Length; i++)
            rgb[i] = (byte)Math.Clamp(source.Rgb[i] - blur.Rgb[i] + 128, 0, 255);
        return new RgbImageBuffer(source.Width, source.Height, rgb, source.IsGrayscale);
    }

    private static RgbImageBuffer Threshold(RgbImageBuffer source, int threshold)
    {
        var gray = VisionGeometry.ToGray(source);
        var dest = new byte[gray.Length];
        for (int i = 0; i < gray.Length; i++)
            dest[i] = gray[i] >= threshold ? (byte)255 : (byte)0;
        return RgbImageBuffer.FromGray(source.Width, source.Height, dest);
    }

    private static RgbImageBuffer Gaussian(RgbImageBuffer source, int kernel)
    {
        kernel = Math.Clamp(kernel | 1, 3, 31);
        var k = GaussianKernel(kernel);
        var tmp = ConvolveSeparable(source, k, horizontal: true);
        return ConvolveSeparable(tmp, k, horizontal: false);
    }

    private static RgbImageBuffer Median(RgbImageBuffer source, int kernel)
    {
        kernel = Math.Clamp(kernel | 1, 3, 15);
        int r = kernel / 2;
        var rgb = new byte[source.Rgb.Length];
        var window = new byte[kernel * kernel];
        for (int y = 0; y < source.Height; y++)
        {
            for (int x = 0; x < source.Width; x++)
            {
                for (int c = 0; c < 3; c++)
                {
                    int n = 0;
                    for (int ky = -r; ky <= r; ky++)
                    {
                        int yy = Math.Clamp(y + ky, 0, source.Height - 1);
                        for (int kx = -r; kx <= r; kx++)
                        {
                            int xx = Math.Clamp(x + kx, 0, source.Width - 1);
                            window[n++] = source.Rgb[(yy * source.Width + xx) * 3 + c];
                        }
                    }

                    Array.Sort(window, 0, n);
                    rgb[(y * source.Width + x) * 3 + c] = window[n / 2];
                }
            }
        }

        return new RgbImageBuffer(source.Width, source.Height, rgb, source.IsGrayscale);
    }

    private static RgbImageBuffer Unsharp(RgbImageBuffer source, double amount, int kernel)
    {
        var blur = Gaussian(source, kernel);
        var rgb = new byte[source.Rgb.Length];
        for (int i = 0; i < rgb.Length; i++)
            rgb[i] = (byte)Math.Clamp(source.Rgb[i] + amount * (source.Rgb[i] - blur.Rgb[i]), 0, 255);
        return new RgbImageBuffer(source.Width, source.Height, rgb, source.IsGrayscale);
    }

    private static double[] GaussianKernel(int size)
    {
        int r = size / 2;
        double sigma = Math.Max(0.8, size / 6.0);
        var k = new double[size];
        double sum = 0;
        for (int i = 0; i < size; i++)
        {
            double x = i - r;
            k[i] = Math.Exp(-(x * x) / (2 * sigma * sigma));
            sum += k[i];
        }

        for (int i = 0; i < size; i++)
            k[i] /= sum;
        return k;
    }

    private static RgbImageBuffer ConvolveSeparable(RgbImageBuffer source, double[] kernel, bool horizontal)
    {
        int r = kernel.Length / 2;
        var rgb = new byte[source.Rgb.Length];
        for (int y = 0; y < source.Height; y++)
        {
            for (int x = 0; x < source.Width; x++)
            {
                for (int c = 0; c < 3; c++)
                {
                    double sum = 0;
                    for (int i = -r; i <= r; i++)
                    {
                        int xx = horizontal ? Math.Clamp(x + i, 0, source.Width - 1) : x;
                        int yy = horizontal ? y : Math.Clamp(y + i, 0, source.Height - 1);
                        sum += source.Rgb[(yy * source.Width + xx) * 3 + c] * kernel[i + r];
                    }

                    rgb[(y * source.Width + x) * 3 + c] = (byte)Math.Clamp(sum, 0, 255);
                }
            }
        }

        return new RgbImageBuffer(source.Width, source.Height, rgb, source.IsGrayscale);
    }
}
