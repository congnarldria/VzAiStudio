using VzAiStudio.Core.Deployment;
using VzAiStudio.Runtime;
using Xunit;
using Xunit.Abstractions;
using RtDefect = VzAiStudio.Runtime.VzDefectRegion;
using RtResult = VzAiStudio.Runtime.VzInspectionResult;

namespace VzAiStudio.HeadlessTests;

/// <summary>多模型壓力測試的統計、指紋、執行緒策略，以及合成模型短跑。</summary>
public sealed class MultiModelStressTests(ITestOutputHelper log)
{
    [Fact]
    public void Summarize_ReportsMeanPercentilesAndThresholds()
    {
        var samples = new double[] { 10, 20, 30, 160, 1200 };
        var elapsed = new double[] { 1, 2, 61, 62, 121 };
        var s = MultiModelStressMath.Summarize("demo", samples, elapsed);
        Assert.Equal(5, s.Count);
        Assert.Equal(284, s.MeanMs);
        Assert.Equal(30, s.P50Ms);
        Assert.Equal(1200, s.MaxMs);
        Assert.Equal(2, s.Over150Count);
        Assert.Equal(1, s.Over1000Count);
        Assert.Equal(3, s.PerMinuteMax.Count);
        Assert.Equal(20, s.PerMinuteMax[0].MaxMs);
        Assert.Equal(160, s.PerMinuteMax[1].MaxMs);
        Assert.Equal(1200, s.PerMinuteMax[2].MaxMs);
    }

    [Fact]
    public void Compare_DetectsDecisionAndBoxMismatch()
    {
        var solo = MultiModelStressMath.Fingerprint("a.bmp", new RtResult
        {
            IsOk = false,
            Instances = [new VzInstanceResult { Rect = new VzRect(1, 2, 4, 5) }],
            Defects = [new RtDefect { X = 3, Y = 3, Width = 1, Height = 1, ClassId = 1 }]
        });
        var same = MultiModelStressMath.Fingerprint("a.bmp", new RtResult
        {
            IsOk = false,
            Instances = [new VzInstanceResult { Rect = new VzRect(1, 2, 4, 5) }],
            Defects = [new RtDefect { X = 3, Y = 3, Width = 1, Height = 1, ClassId = 1 }]
        });
        Assert.True(MultiModelStressMath.Compare("m", solo, same).Match);

        var flipped = MultiModelStressMath.Fingerprint("a.bmp", new RtResult { IsOk = true });
        var row = MultiModelStressMath.Compare("m", solo, flipped);
        Assert.False(row.Match);
        Assert.Contains("OK/NG", row.Note);
    }

    [Fact]
    public void ThreadStrategy_AutoAndCpuShareDifferAcrossProcesses()
    {
        Assert.Equal(0, MultiModelStressMath.ResolveFixedThreads("auto", 8, 2));
        Assert.Equal(0, MultiModelStressMath.ResolveFixedThreads("cpushare", 8, 2));
        Assert.Equal(4, MultiModelStressMath.ResolveFixedThreads("4", 8, 2));
        Assert.Equal(1, MultiModelStressMath.ShareModelCount("auto", "process", 2));
        Assert.Equal(2, MultiModelStressMath.ShareModelCount("auto", "inproc", 2));
        Assert.Equal(2, MultiModelStressMath.ShareModelCount("cpushare", "process", 2));
        Assert.Equal(2, MultiModelStressMath.ShareModelCount("cpushare", "inproc", 2));
    }

    [Fact]
    public void LeakDetector_FlagsSteadyRise()
    {
        Assert.False(MultiModelStressMath.LooksLikeLeak([100, 101, 100, 102, 101, 100]));
        Assert.True(MultiModelStressMath.LooksLikeLeak([100, 120, 140, 160, 180, 210, 240]));
    }

    [Fact]
    public void StressCli_RejectsNonCpuDevice()
    {
        var run = SyntheticFlow.RunCli("stress", "--model", "a.vzmodel", "--images", ".", "--out", Path.GetTempPath(), "--device", "cuda");
        Assert.Equal(2, run.ExitCode);
        Assert.Contains("CPU", run.Output);
    }

    [Fact]
    public void Stress_SyntheticTwoModels_InProcAndProcess_MatchSolo()
    {
        SyntheticFlow.RequireNative();
        string outDir = Path.Combine(Path.GetTempPath(), "VzStress", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outDir);
        try
        {
            var prep = SyntheticFlow.RunCli("stress", "--synthetic", "--out", outDir, "--threads", "auto", "--repeat", "1", "--warmup", "1", "--compare-sample", "4", "--skip-compare");
            log.WriteLine(prep.Output);
            Assert.True(prep.ExitCode == 0, prep.Output);

            string gray = Path.Combine(outDir, "synthetic", "gray.vzmodel");
            string color = Path.Combine(outDir, "synthetic", "color.vzmodel");
            string grayImg = Path.Combine(outDir, "synthetic", "gray-images");
            string colorImg = Path.Combine(outDir, "synthetic", "color-images");
            Assert.True(File.Exists(gray), prep.Output);
            Assert.True(File.Exists(color), prep.Output);

            string inproc = Path.Combine(outDir, "inproc");
            var a = SyntheticFlow.RunCli(
                "stress",
                "--model", gray, "--images", grayImg,
                "--model", color, "--images", colorImg,
                "--out", inproc, "--device", "cpu", "--threads", "cpushare",
                "--isolation", "inproc", "--repeat", "4", "--warmup", "1", "--compare-sample", "4");
            log.WriteLine(a.Output);
            Assert.True(a.ExitCode == 0, a.Output);
            Assert.True(File.Exists(Path.Combine(inproc, "stress.csv")));
            Assert.Contains("P95", a.Output);
            Assert.Contains("超過 1000 ms", a.Output);

            string proc = Path.Combine(outDir, "process");
            var b = SyntheticFlow.RunCli(
                "stress",
                "--model", gray, "--images", grayImg,
                "--model", color, "--images", colorImg,
                "--out", proc, "--device", "cpu", "--threads", "4",
                "--isolation", "process", "--repeat", "4", "--warmup", "1", "--compare-sample", "4");
            log.WriteLine(b.Output);
            Assert.True(b.ExitCode == 0, b.Output);
            Assert.True(File.Exists(Path.Combine(proc, "compare.csv")));
        }
        finally
        {
            try { Directory.Delete(outDir, true); } catch (IOException) { }
        }
    }
}
