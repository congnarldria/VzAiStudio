using Xunit;
using VzAiStudio.Core.Deployment;
using VzAiStudio.Core.Inference;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Training;
using RtDefect = VzAiStudio.Runtime.VzDefectRegion;
using RtInstance = VzAiStudio.Runtime.VzInstanceResult;
using RtMask = VzAiStudio.Runtime.VzMask;
using RtRect = VzAiStudio.Runtime.VzRect;
using RtResult = VzAiStudio.Runtime.VzInspectionResult;

namespace VzAiStudio.HeadlessTests;

public sealed class FlowCliAndCompareTests
{
    [Fact]
    public void CompareMath_IdenticalBoxesAndMasks_Match()
    {
        var mask = new byte[8 * 8];
        mask[3 * 8 + 3] = 255;
        var ws = new WorkstationFlowResult
        {
            Success = true,
            IsOk = false,
            Instances = [new WorkstationBox { X = 1, Y = 2, Width = 4, Height = 5 }],
            Defects = [new WorkstationBox { X = 3, Y = 3, Width = 1, Height = 1, Mask = mask, MaskWidth = 8, MaskHeight = 8 }]
        };
        var sdk = new RtResult
        {
            IsOk = false,
            Instances = [new RtInstance { Rect = new RtRect(1, 2, 4, 5) }],
            Defects =
            [
                new RtDefect
                {
                    X = 3, Y = 3, Width = 1, Height = 1,
                    Mask = new RtMask(new RtRect(3, 3, 1, 1), [255])
                }
            ]
        };
        var one = FlowCompareMath.Compare("a.png", ws, sdk, 8, 8);
        Assert.True(one.Match, one.Note);
        Assert.Equal(0, one.MaxInstanceRectDiff);
        Assert.Equal(1, one.MinMaskIoU);
    }

    [Fact]
    public void CompareMath_DecisionMismatch_IsReported()
    {
        var ws = new WorkstationFlowResult { Success = true, IsOk = true };
        var sdk = new RtResult { IsOk = false };
        var one = FlowCompareMath.Compare("b.png", ws, sdk, 4, 4);
        Assert.False(one.Match);
        Assert.Contains("OK/NG", one.Note);
    }

    [Fact]
    public void CompareMath_ExtraStageDefects_NamesStage_AndSerializes()
    {
        var ws = new WorkstationFlowResult { Success = true, IsOk = false, Defects = [new WorkstationBox { StageId = "seg2", X = 1, Y = 1, Width = 2, Height = 2 }] };
        var sdk = new RtResult
        {
            IsOk = false,
            Defects = [new RtDefect { StageId = "seg1", Width = 8, Height = 8 }, new RtDefect { StageId = "seg2", X = 1, Y = 1, Width = 2, Height = 2 }]
        };
        var one = FlowCompareMath.Compare("c.png", ws, sdk, 8, 8);
        Assert.False(one.Match);
        Assert.Contains("缺陷 seg1 工作站 0／SDK 1", one.Note);
        Assert.DoesNotContain("seg2", one.Note);

        // 有未配對的框時差異為無限大，寫入 JSON 不可丟例外。
        Assert.True(double.IsInfinity(one.MaxDefectRectDiff));
        string json = System.Text.Json.JsonSerializer.Serialize(one, new System.Text.Json.JsonSerializerOptions().WithFiniteNumbers());
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.True(double.IsFinite(doc.RootElement.GetProperty("MaxDefectRectDiff").GetDouble()));
    }

    [Fact]
    public void BenchStats_PercentileAndMean()
    {
        var stats = FlowBenchStats.Compute("整體", [10, 20, 30, 40, 50]);
        Assert.Equal(5, stats.Count);
        Assert.Equal(30, stats.MeanMs);
        Assert.Equal(30, stats.P50Ms);
        Assert.Equal(48, stats.P95Ms, 5);
    }

    [Fact]
    public void ForceInfer_OverridesResolveInferAndRestores()
    {
        var before = HardwareRuntime.ResolveInfer(ComputeDeviceMode.Auto, cudaAvailable: true, requestedFp16: false);
        using (HardwareRuntime.ForceInfer(ComputeDeviceMode.Cpu, 1))
        {
            var forced = HardwareRuntime.ResolveInfer(ComputeDeviceMode.Cuda, cudaAvailable: true, requestedFp16: false);
            Assert.Equal(ComputeDeviceMode.Cpu, forced.Resolved);
            Assert.Equal(1, forced.CpuThreads);
        }
        var after = HardwareRuntime.ResolveInfer(ComputeDeviceMode.Auto, cudaAvailable: true, requestedFp16: false);
        Assert.Equal(before.Resolved, after.Resolved);
    }

    [Fact]
    public void CsharpFallback_SyntheticScrew_FitsTemplateRoi()
    {
        // 與既有 GeometricMatchFallbackAccuracyTests 相同場景，確認無 WPF 宿主也能跑。
        const int tmplW = 160, tmplH = 80, imgW = 480, imgH = 360;
        var screw = MakeSyntheticScrew(tmplW, tmplH);
        var templ = VzAiStudio.Core.GeometricMatching.GeometricMatchEngine.CropTemplate(
            screw, tmplW, tmplH, 3, 1, "螺絲範本", "#3498DB", 0, 0, tmplW, tmplH);
        var config = new VzAiStudio.Core.GeometricMatching.GeometricMatchConfig
        {
            AngleMinDeg = -45, AngleMaxDeg = 45, AngleStepDeg = 1.0,
            ScaleMin = 1.0, ScaleMax = 1.0, ScaleStep = 0.1, MinScore = 0.35, MaxOutputs = 4
        };
        var src = StampRotated(screw, tmplW, tmplH, imgW, imgH, 200, 170, 0);
        var hits = VzAiStudio.Core.GeometricMatching.GeometricMatchEngine.Find(src, imgW, imgH, 3, [templ], config);
        Assert.NotEmpty(hits);
        double err = Math.Sqrt((hits[0].X - 200) * (hits[0].X - 200) + (hits[0].Y - 170) * (hits[0].Y - 170));
        Assert.True(err <= 2.0, $"C# 後備中心誤差 {err:F3} px");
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
