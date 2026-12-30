using Xunit;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Runtime.Pipeline;

namespace VzAiStudio.HeadlessTests;

/// <summary>CPU 效能改動必須維持與舊路徑相同的像素結果。</summary>
public sealed class CpuPerfUnchangedTests
{
    [Fact]
    public void ToGrayscaleBytes_CachedEqualsFreshAndDoesNotChangeValues()
    {
        var rgb = new byte[4 * 3 * 3];
        for (int i = 0; i < 12; i++)
        {
            rgb[i * 3] = (byte)(10 + i);
            rgb[i * 3 + 1] = (byte)(20 + i);
            rgb[i * 3 + 2] = (byte)(30 + i);
        }
        var color = new RgbImageBuffer(4, 3, rgb, isGrayscale: false);
        var first = color.ToGrayscaleBytes();
        var second = color.ToGrayscaleBytes();
        Assert.Same(first, second);
        for (int i = 0; i < 12; i++)
        {
            int p = i * 3;
            byte expect = (byte)((rgb[p] * 77 + rgb[p + 1] * 150 + rgb[p + 2] * 29) >> 8);
            Assert.Equal(expect, first[i]);
        }

        var grayRgb = new byte[4 * 3 * 3];
        for (int i = 0; i < 12; i++)
            grayRgb[i * 3] = grayRgb[i * 3 + 1] = grayRgb[i * 3 + 2] = (byte)(40 + i);
        var gray = new RgbImageBuffer(4, 3, grayRgb, isGrayscale: true);
        var g1 = gray.ToGrayscaleBytes();
        var g2 = gray.ToGrayscaleBytes();
        Assert.Same(g1, g2);
        for (int i = 0; i < 12; i++)
            Assert.Equal((byte)(40 + i), g1[i]);
        var (data, ch) = gray.GetModelInput();
        Assert.Equal(1, ch);
        Assert.Equal(g1, data);
    }

    [Fact]
    public void GrayscaleCrop_MatchesThreeChannelCrop()
    {
        const int w = 32, h = 24;
        var rgb = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            byte v = (byte)((x * 7 + y * 13) & 255);
            int p = (y * w + x) * 3;
            rgb[p] = rgb[p + 1] = rgb[p + 2] = v;
        }
        var src = new RgbImageBuffer(w, h, rgb, isGrayscale: true);
        var view = new ViewItem { Cx = 16.3, Cy = 12.7, Width = 11, Height = 9, AngleDeg = 17 };
        var cropped = ViewImageCropper.Crop(src, view);
        var (refRgb, ow, oh) = ViewImageCropper.CropRgb(src.Rgb, w, h, 3, view);
        Assert.Equal(ow, cropped.Width);
        Assert.Equal(oh, cropped.Height);
        Assert.True(cropped.IsGrayscale);
        Assert.Equal(refRgb, cropped.Rgb);
    }

    [Fact]
    public void ColorCrop_UnchangedByGrayFastPath()
    {
        const int w = 20, h = 16;
        var rgb = new byte[w * h * 3];
        for (int i = 0; i < rgb.Length; i++)
            rgb[i] = (byte)(i * 3);
        var src = new RgbImageBuffer(w, h, rgb, isGrayscale: false);
        var view = new ViewItem { Cx = 10, Cy = 8, Width = 8, Height = 6, AngleDeg = 0 };
        var cropped = ViewImageCropper.Crop(src, view);
        var (refRgb, ow, oh) = ViewImageCropper.CropRgb(src.Rgb, w, h, 3, view);
        Assert.Equal(ow, cropped.Width);
        Assert.Equal(oh, cropped.Height);
        Assert.Equal(refRgb, cropped.Rgb);
    }

    [Fact]
    public void Extract1Ch_MatchesReferenceBilinear()
    {
        const int sw = 18, sh = 14, dw = 9, dh = 7;
        var src = new byte[sw * sh];
        for (int i = 0; i < src.Length; i++)
            src[i] = (byte)(i * 5);
        var t = VzCropPlanner.Make(VzViewTransform.Identity(sw, sh), 9.2, 7.1, dw, dh, 12).Transform;
        var got = VzCropPlanner.Extract(src, sw, sh, 1, t);
        var expect = ReferenceExtract(src, sw, sh, 1, t);
        Assert.Equal(expect, got);
    }

    private static byte[] ReferenceExtract(byte[] s, int sw, int sh, int c, VzViewTransform t)
    {
        int w = t.Width, h = t.Height;
        var outBuf = new byte[w * h * c];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            t.ToOriginal(x + 0.5, y + 0.5, out double fx, out double fy);
            double sx = fx - 0.5, sy = fy - 0.5;
            if (sx < -0.5 || sy < -0.5 || sx > sw - 0.5 || sy > sh - 0.5) continue;
            sx = sx < 0 ? 0 : sx > sw - 1 ? sw - 1 : sx;
            sy = sy < 0 ? 0 : sy > sh - 1 ? sh - 1 : sy;
            int ix = (int)sx, iy = (int)sy;
            int jx = Math.Min(ix + 1, sw - 1), jy = Math.Min(iy + 1, sh - 1);
            double ax = sx - ix, ay = sy - iy;
            int i00 = (iy * sw + ix) * c, i10 = (iy * sw + jx) * c, i01 = (jy * sw + ix) * c, i11 = (jy * sw + jx) * c;
            int di = (y * w + x) * c;
            for (int k = 0; k < c; k++)
            {
                double v = s[i00 + k] * (1 - ax) * (1 - ay) + s[i10 + k] * ax * (1 - ay) + s[i01 + k] * (1 - ax) * ay + s[i11 + k] * ax * ay;
                outBuf[di + k] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(v)));
            }
        }
        return outBuf;
    }
}
