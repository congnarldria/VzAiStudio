using VzAiStudio.Core.GeometricMatching;
using VzAiStudio.Core.Viewing;
using Xunit.Abstractions;

namespace VzAiStudio.Tests;

/// <summary>
/// 幾何匹配 C# 後備路徑必須與原生一樣能把週期性螺牙工件對準真實中心。
/// 舊後備以粗步長搜尋，來源圖會鎖在 (189, 170)／-1°，定位對齊中心誤差達 10.126 px。
/// </summary>
public sealed class GeometricMatchFallbackAccuracyTests
{
    private readonly ITestOutputHelper _output;

    public GeometricMatchFallbackAccuracyTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void CsharpFallback_SyntheticScrew_FindsTrueCenterWithinTwoPixels()
    {
        const int tmplW = 160, tmplH = 80, imgW = 480, imgH = 360;
        var screw = MakeSyntheticScrew(tmplW, tmplH);
        var templ = GeometricMatchEngine.CropTemplate(screw, tmplW, tmplH, 3, 1, "螺絲範本", "#3498DB", 0, 0, tmplW, tmplH);
        var config = new GeometricMatchConfig
        {
            AngleMinDeg = -45,
            AngleMaxDeg = 45,
            AngleStepDeg = 1.0,
            ScaleMin = 1.0,
            ScaleMax = 1.0,
            ScaleStep = 0.1,
            MinScore = 0.35,
            MaxOutputs = 4
        };

        var src = StampRotated(screw, tmplW, tmplH, imgW, imgH, 200, 170, 0);
        var dst = StampRotated(screw, tmplW, tmplH, imgW, imgH, 270, 205, 25);
        var srcHits = GeometricMatchEngine.Find(src, imgW, imgH, 3, [templ], config);
        var dstHits = GeometricMatchEngine.Find(dst, imgW, imgH, 3, [templ], config);
        Assert.NotEmpty(srcHits);
        Assert.NotEmpty(dstHits);

        double srcErr = Dist(srcHits[0].X, srcHits[0].Y, 200, 170);
        double dstErr = Dist(dstHits[0].X, dstHits[0].Y, 270, 205);
        _output.WriteLine($"C# 後備來源 ({srcHits[0].X:F3},{srcHits[0].Y:F3}) 角度 {srcHits[0].AngleDeg:F2}° 誤差 {srcErr:F3} px");
        _output.WriteLine($"C# 後備目標 ({dstHits[0].X:F3},{dstHits[0].Y:F3}) 角度 {dstHits[0].AngleDeg:F2}° 誤差 {dstErr:F3} px");
        Assert.True(srcErr <= 2.0, $"C# 後備來源中心誤差過大：{srcErr:F3} px，命中 ({srcHits[0].X:F3},{srcHits[0].Y:F3}) 角度 {srcHits[0].AngleDeg:F2}°");
        Assert.True(dstErr <= 2.0, $"C# 後備目標中心誤差過大：{dstErr:F3} px，命中 ({dstHits[0].X:F3},{dstHits[0].Y:F3}) 角度 {dstHits[0].AngleDeg:F2}°");
        Assert.InRange(srcHits[0].AngleDeg, -2, 2);
        Assert.InRange(dstHits[0].AngleDeg, 23, 27);
    }

    [Fact]
    public void LocationAligned_UsingCsharpFallbackPoses_FitsTemplateRoi()
    {
        string root = Path.Combine(Path.GetTempPath(), "vz-geom-fallback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const int tmplW = 160, tmplH = 80, imgW = 480, imgH = 360;
            var screw = MakeSyntheticScrew(tmplW, tmplH);
            var templ = GeometricMatchEngine.CropTemplate(screw, tmplW, tmplH, 3, 1, "螺絲範本", "#3498DB", 0, 0, tmplW, tmplH);
            var geo = new GeometricMatchDocument();
            geo.Templates.Add(templ);
            geo.Config = new GeometricMatchConfig
            {
                AngleMinDeg = -45, AngleMaxDeg = 45, AngleStepDeg = 1.0,
                ScaleMin = 1.0, ScaleMax = 1.0, ScaleStep = 0.1, MinScore = 0.35, MaxOutputs = 4
            };

            var srcCanvas = StampRotated(screw, tmplW, tmplH, imgW, imgH, 200, 170, 0);
            var dstCanvas = StampRotated(screw, tmplW, tmplH, imgW, imgH, 270, 205, 25);
            var srcHits = GeometricMatchEngine.Find(srcCanvas, imgW, imgH, 3, geo.Templates, geo.Config);
            var dstHits = GeometricMatchEngine.Find(dstCanvas, imgW, imgH, 3, geo.Templates, geo.Config);
            Assert.NotEmpty(srcHits);
            Assert.NotEmpty(dstHits);

            var srcPoses = LocationAlignmentEngine.ExtractFromGeometricMatch("geo", geo, [srcHits[0]]);
            var dstPoses = LocationAlignmentEngine.ExtractFromGeometricMatch("geo", geo, [dstHits[0]]);

            var doc = new ViewConverterDocument { NodeId = "vc" };
            var state = new ImageViewState { ImageId = "src" };
            state.Views.Add(new ViewItem { ViewId = "thread", TransformGroupId = "g1", Cx = 214, Cy = 170, Width = 84, Height = 28 });
            state.Views.Add(new ViewItem { ViewId = "head", TransformGroupId = "g2", Cx = 158, Cy = 170, Width = 28, Height = 48 });
            state.Views.Add(new ViewItem { ViewId = "rust", TransformGroupId = "g3", Cx = 200, Cy = 170, Width = 112, Height = 28 });
            doc.Images["src"] = state;
            doc.LocationAlign = new ViewLocationAlignSettings { Enabled = true, CompensateRotation = true, CompensateScale = true };

            var lib = new RoiTemplateLibraryService(Path.Combine(root, "lib"));
            var template = lib.CreateFromView(doc, "src", imgW, imgH, "螺絲區域模板",
                sourcePose: RoiTemplatePose.FromAlignedTarget(srcPoses[0]));
            var target = new ViewConverterDocument { NodeId = "vc2" };
            var result = lib.ApplyToView(template, target, "dst", imgW, imgH, RoiTemplateApplyMode.LocationAligned,
                new RoiTemplateApplyOptions { TargetPoses = dstPoses });
            Assert.True(result.Success, result.Message);

            var trueSrc = new RoiTemplatePose { Cx = 200, Cy = 170, AngleDeg = 0, Scale = 1 };
            var trueDst = new AlignedTargetPose { Cx = 270, Cy = 205, AngleDeg = 25, Scale = 1 };
            double maxErr = 0;
            foreach (var region in template.Regions)
            {
                var applied = result.Regions.Single(r => r.RegionId == region.RegionId);
                var gt = GroundTruth(region.RefCx, region.RefCy, trueSrc, trueDst);
                maxErr = Math.Max(maxErr, Dist(applied.Cx, applied.Cy, gt.X, gt.Y));
            }
            _output.WriteLine($"C# 後備姿態套用後最大中心誤差 {maxErr:F3} px");
            Assert.True(maxErr <= 2.0, $"中心誤差過大：{maxErr:F3}px");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static double Dist(double x1, double y1, double x2, double y2) =>
        Math.Sqrt((x1 - x2) * (x1 - x2) + (y1 - y2) * (y1 - y2));

    private static ViewPoint GroundTruth(double x, double y, RoiTemplatePose s, AlignedTargetPose t)
    {
        double sa = -s.AngleDeg * Math.PI / 180.0;
        double ox = x - s.Cx, oy = y - s.Cy;
        double lx = ox * Math.Cos(sa) - oy * Math.Sin(sa);
        double ly = ox * Math.Sin(sa) + oy * Math.Cos(sa);
        double ta = t.AngleDeg * Math.PI / 180.0;
        return new ViewPoint(t.Cx + lx * Math.Cos(ta) - ly * Math.Sin(ta), t.Cy + lx * Math.Sin(ta) + ly * Math.Cos(ta));
    }

    private static byte[] MakeSyntheticScrew(int width, int height)
    {
        var rgb = new byte[width * height * 3];
        double cx = width * 0.5, cy = height * 0.5;
        for (int y = 0; y < height; y++)
        {
            double dy = y - cy;
            for (int x = 0; x < width; x++)
            {
                double dx = x - cx;
                int p = (y * width + x) * 3;
                byte r = 18, g = 20, b = 24;
                bool inHead = dx >= -56 && dx <= -28 && Math.Abs(dy) <= 24;
                bool inShaft = dx > -28 && dx <= 56 && Math.Abs(dy) <= 14;
                if (inHead)
                {
                    double shade = 195 - Math.Abs(dy) * 1.4;
                    if (dx >= -46 && dx <= -38 && dy >= -14 && dy <= 14) shade -= 55;
                    byte v = (byte)Math.Clamp((int)Math.Round(shade), 40, 240);
                    r = v; g = v; b = (byte)Math.Min(255, v + 6);
                }
                else if (inShaft)
                {
                    double thread = 148 + 52 * Math.Cos(2.0 * Math.PI * (dx + 28.0) / 10.0) - Math.Abs(dy) * 1.8;
                    byte v = (byte)Math.Clamp((int)Math.Round(thread), 45, 240);
                    r = v; g = v; b = (byte)Math.Min(255, v + 4);
                }
                rgb[p] = r; rgb[p + 1] = g; rgb[p + 2] = b;
            }
        }
        return rgb;
    }

    private static byte[] StampRotated(byte[] srcRgb, int srcW, int srcH, int dstW, int dstH, double dstCx, double dstCy, double angleDeg)
    {
        var dst = new byte[dstW * dstH * 3];
        for (int i = 0; i < dstW * dstH; i++) { dst[i * 3] = 18; dst[i * 3 + 1] = 20; dst[i * 3 + 2] = 24; }
        double rad = angleDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad), sin = Math.Sin(rad);
        for (int oy = 0; oy < dstH; oy++)
        {
            double dy = (oy + 0.5) - dstCy;
            for (int ox = 0; ox < dstW; ox++)
            {
                double dx = (ox + 0.5) - dstCx;
                double lx = dx * cos + dy * sin;
                double ly = -dx * sin + dy * cos;
                double sx = lx + srcW * 0.5 - 0.5;
                double sy = ly + srcH * 0.5 - 0.5;
                if (sx < 0 || sy < 0 || sx > srcW - 1 || sy > srcH - 1) continue;
                int x0 = (int)Math.Floor(sx), y0 = (int)Math.Floor(sy);
                int x1 = Math.Min(x0 + 1, srcW - 1), y1 = Math.Min(y0 + 1, srcH - 1);
                double fx = sx - x0, fy = sy - y0;
                int dp = (oy * dstW + ox) * 3;
                for (int c = 0; c < 3; c++)
                {
                    double v00 = srcRgb[(y0 * srcW + x0) * 3 + c];
                    double v10 = srcRgb[(y0 * srcW + x1) * 3 + c];
                    double v01 = srcRgb[(y1 * srcW + x0) * 3 + c];
                    double v11 = srcRgb[(y1 * srcW + x1) * 3 + c];
                    double v = (v00 * (1 - fx) + v10 * fx) * (1 - fy) + (v01 * (1 - fx) + v11 * fx) * fy;
                    dst[dp + c] = (byte)Math.Clamp((int)Math.Round(v), 0, 255);
                }
            }
        }
        return dst;
    }
}
