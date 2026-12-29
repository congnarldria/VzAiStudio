using System.Diagnostics;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Training;
using VzAiStudio.Runtime;
using Xunit;
using Xunit.Abstractions;

namespace VzAiStudio.HeadlessTests;

/// <summary>每張尺寸不同的尾部量測、分桶差異，以及寬度非 4 倍數的 compare。</summary>
public sealed class LatencySizeAndCompareTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 寬度不是4倍數的灰階與RGB_工作站與SDK一致(bool color)
    {
        if (SyntheticFlow.NativeDir is null) return;
        using var f = SyntheticFlow.Create(color, FlowShape.TwoStage);
        f.WriteImage("w123.bmp", 123, 90, 3, color);
        f.WriteImage("w125.bmp", 125, 91, 5, color);
        var export = f.ExportCli();
        Assert.True(export.ExitCode == 0, export.Output);
        var compare = f.CompareCli();
        log.WriteLine(compare.Output);
        Assert.True(compare.ExitCode == 0, compare.Output);
    }

    [Fact]
    public void Bench_每張不同尺寸會寫出逐次CSV且摘要含尾部分位數()
    {
        if (SyntheticFlow.NativeDir is null) return;
        using var f = SyntheticFlow.Create(false, FlowShape.TwoStage);
        // 每張圖尺寸都不同，避免同一張重複跑掩蓋新尺寸成本。
        f.WriteImage("a.bmp", 123, 90, 1);
        f.WriteImage("b.bmp", 140, 101, 2);
        f.WriteImage("c.bmp", 157, 111, 3);
        Assert.True(f.ExportCli().ExitCode == 0);
        var bench = SyntheticFlow.RunCli("bench", "--model", f.ModelPath, "--images", f.ImageDir, "--out", f.OutDir, "--device", "cpu", "--repeat", "2", "--threshold-ms", "1000");
        log.WriteLine(bench.Output);
        Assert.True(bench.ExitCode == 0, bench.Output);
        string csv = File.ReadAllText(Path.Combine(f.OutDir, "bench.csv"));
        Assert.Contains("seq,model,device,image,image_w,image_h,crop_sizes", csv);
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.True(lines.Length >= 7, "應有表頭加上 3 張 × 2 次。");
        var sizes = lines.Skip(1).Select(l => l.Split(',')[4] + "x" + l.Split(',')[5]).Distinct().ToList();
        Assert.True(sizes.Count >= 3, "CSV 必須留下每張不同的影像尺寸。");
        Assert.Contains("P99", bench.Output);
        Assert.Contains("第一次", bench.Output);
    }

    [Fact]
    public void Cpu_新尺寸第一次與穩態_以及分桶補邊差異()
    {
        if (SyntheticFlow.NativeDir is null) return;
        using var f = SyntheticFlow.Create(false, FlowShape.TwoStage);
        // 兩段流程：每張原圖尺寸都不同，第一段 ROI／第二段裁切也會跟著變。
        int[] widths = [123, 131, 140, 149, 157, 166, 174, 183];
        var images = new List<(string Name, VzCameraImage Image, int W, int H)>();
        for (int i = 0; i < widths.Length; i++)
        {
            int w = widths[i], h = 90 + i * 5;
            string name = $"n{i}_{w}x{h}.bmp";
            f.WriteImage(name, w, h, i + 1);
            images.Add((name, LoadCamera(Path.Combine(f.ImageDir, name)), w, h));
        }
        Assert.True(f.ExportCli().ExitCode == 0);

        var a = MeasureFlow(f.ModelPath, images, padMultiple: 0);
        var b = MeasureFlow(f.ModelPath, images, padMultiple: 32);
        Assert.True(a.CropSignatures.Count >= 4, "不補邊時裁切尺寸應幾乎每張不同，實際 " + a.CropSignatures.Count);
        Assert.True(a.FirstNew.Average() < 1000, "CPU 上 (a) 新尺寸第一次不應接近 1 秒。");
        Assert.True(b.FirstNew.Average() < 1000, "CPU 上 (b) 新尺寸第一次不應接近 1 秒。");

        var padDiff = MeasurePadProbabilityDiff(f);
        string report =
            $"(a) 不補邊：新尺寸第一次平均 {a.FirstNew.Average():F2} ms，最大 {a.FirstNew.Max():F2} ms；" +
            $"同尺寸第二次平均 {a.Steady.Average():F2} ms，最大 {a.Steady.Max():F2} ms；" +
            $"差 {a.FirstNew.Average() - a.Steady.Average():F2} ms；不同裁切組合 {a.CropSignatures.Count}。" + Environment.NewLine +
            $"(b) 分桶 32：新尺寸第一次平均 {b.FirstNew.Average():F2} ms，最大 {b.FirstNew.Max():F2} ms；" +
            $"同尺寸第二次平均 {b.Steady.Average():F2} ms，最大 {b.Steady.Max():F2} ms；" +
            $"差 {b.FirstNew.Average() - b.Steady.Average():F2} ms；不同裁切組合 {b.CropSignatures.Count}。" + Environment.NewLine +
            $"分桶 32 補邊後裁回與不補邊的機率平均絕對差 {padDiff.MeanAbs:F4}，最大絕對差 {padDiff.MaxAbs:F4}。" + Environment.NewLine +
            "建議預設：(a)。原生推論會先把裁切圖縮放到訓練尺寸，補邊若發生在縮放前會改變內容比例。";
        log.WriteLine(report);
        File.WriteAllText(Path.Combine(f.Root, "cpu-size-measure.txt"), report);
        WriteArtifact("cpu-size-measure.txt", report + Environment.NewLine +
            "a_firstNew=" + Join(a.FirstNew) + Environment.NewLine +
            "a_steady=" + Join(a.Steady) + Environment.NewLine +
            "a_crops=" + string.Join(";", a.CropSignatures) + Environment.NewLine +
            "b_firstNew=" + Join(b.FirstNew) + Environment.NewLine +
            "b_steady=" + Join(b.Steady) + Environment.NewLine +
            "b_crops=" + string.Join(";", b.CropSignatures) + Environment.NewLine +
            $"pad_meanAbs={padDiff.MeanAbs:F6}" + Environment.NewLine +
            $"pad_maxAbs={padDiff.MaxAbs:F6}");
    }

    private static (List<double> FirstNew, List<double> Steady, HashSet<string> CropSignatures) MeasureFlow(
        string modelPath,
        List<(string Name, VzCameraImage Image, int W, int H)> images,
        int padMultiple)
    {
        using var session = VzModelSession.Open(modelPath, new VzModelOpenOptions
        {
            DeviceMode = VzDeviceMode.Cpu,
            EnableFp16 = false,
            CpuIntraThreads = 1,
            NativeDllDirectory = SyntheticFlow.NativeDir,
            LibTorchDirectory = Environment.GetEnvironmentVariable("VZ_LIBTORCH_DIR")
        });
        if (padMultiple > 0)
        {
            session.UpdateRuntimeConfig(c => c.CropPadMultiple = padMultiple);
            session.Warmup();
        }

        var firstNew = new List<double>();
        var steady = new List<double>();
        var crops = new HashSet<string>(StringComparer.Ordinal);
        foreach (var img in images)
        {
            var r1 = session.Run(img.Image);
            firstNew.Add(r1.TotalElapsedMs);
            foreach (var inst in r1.Instances)
                crops.Add(inst.CropRect.Width + "x" + inst.CropRect.Height);
            var r2 = session.Run(img.Image);
            steady.Add(r2.TotalElapsedMs);
        }
        return (firstNew, steady, crops);
    }

    private static (double MeanAbs, double MaxAbs) MeasurePadProbabilityDiff(SyntheticFlow f)
    {
        var infer = f.Session.Training.LoadThresholdsOrDefault(f.Project.RootPath, "seg2");
        infer.DeviceMode = ComputeDeviceMode.Cpu;
        int ow = 123, oh = 90;
        var raw = new byte[ow * oh];
        for (int i = 0; i < raw.Length; i++) raw[i] = (byte)(i * 13);
        Assert.True(f.Session.Training.InferImage(f.Project, "seg2", "plain", raw, ow, oh, 1, infer, writeProbCache: false).Success);
        var plain = f.Session.Training.TryLoadPrediction(f.Project.RootPath, "seg2", "plain")!;
        VzCropBucket.PadSize(ow, oh, 32, out int pw, out int ph);
        var padded = VzCropBucket.Pad(raw, ow, oh, 1, pw, ph);
        Assert.True(f.Session.Training.InferImage(f.Project, "seg2", "pad", padded, pw, ph, 1, infer, writeProbCache: false).Success);
        var padMap = f.Session.Training.TryLoadPrediction(f.Project.RootPath, "seg2", "pad")!;
        var cropped = VzCropBucket.CropScores(padMap.Scores, padMap.NumClasses, padMap.Width, padMap.Height, ow, oh);
        double maxAbs = 0, sumAbs = 0;
        int n = Math.Min(plain.Scores.Length, cropped.Length);
        for (int i = 0; i < n; i++)
        {
            double d = Math.Abs(plain.Scores[i] - cropped[i]);
            if (d > maxAbs) maxAbs = d;
            sumAbs += d;
        }
        return (n == 0 ? 0 : sumAbs / n, maxAbs);
    }

    private static VzCameraImage LoadCamera(string path)
    {
        var decoded = StudioImageCodec.DecodeFile(path);
        if (decoded.IsGrayscale)
            return new VzCameraImage(decoded.Width, decoded.Height, 1, decoded.Buffer.ToGrayscaleBytes());
        return new VzCameraImage(decoded.Width, decoded.Height, 3, decoded.Rgb);
    }

    private static string Join(IEnumerable<double> values) =>
        string.Join(",", values.Select(v => v.ToString("F2")));

    private static void WriteArtifact(string name, string text)
    {
        try
        {
            const string dir = "/opt/cursor/artifacts";
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, name), text);
        }
        catch (Exception)
        {
            // 本機沒有產物目錄時，測試輸出已寫在暫存工程裡。
        }
    }
}
