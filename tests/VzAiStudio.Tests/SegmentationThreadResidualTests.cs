using System.Diagnostics;
using System.Text.Json;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;
using Xunit.Abstractions;

namespace VzAiStudio.Tests;

/// <summary>
/// P1-4 螺牙週期紋理抑制前處理（ThreadPeriodicResidual）回歸測試（全程 CPU-only）。
/// </summary>
[Collection("NativeSeed")]
public sealed class SegmentationThreadResidualTests
{
    private readonly ITestOutputHelper _output;

    public SegmentationThreadResidualTests(ITestOutputHelper output) => _output = output;

    private const int TW = 320;
    private const int TH = 240;

    /// <summary>
    /// 合成螺牙圖：外圈純黑背景，中間為螺絲本體；螺牙為沿指定方向的餘弦週期條紋。
    /// verticalThreads = true 表示牙紋為垂直條紋（週期沿 X）；false 表示水平條紋（週期沿 Y）。
    /// 崩牙：在本體中央把一段牙紋改成暗色缺口。
    /// </summary>
    private static (byte[] Rgb, ushort[] Label, bool[] Normal, bool[] Defect, bool[] Black, bool[] EdgeTeeth) MakeThread(
        int seed, int pitch, bool verticalThreads, bool withDefect, int w = TW, int h = TH, (int X, int Y)? defectCenter = null)
    {
        var rng = new Random(seed);
        var rgb = new byte[w * h * 3];
        var label = new ushort[w * h];
        var normal = new bool[w * h];
        var defect = new bool[w * h];
        var black = new bool[w * h];
        var edge = new bool[w * h];
        int marginX = Math.Max(24, w / 10);
        int marginY = Math.Max(20, h / 10);
        int dcx = defectCenter?.X ?? w / 2 + rng.Next(-12, 13);
        int dcy = defectCenter?.Y ?? h / 2 + rng.Next(-10, 11);
        // 崩牙缺口：跨越約一牙寬。
        double drx = verticalThreads ? pitch * 0.45 : pitch * 1.2;
        double dry = verticalThreads ? pitch * 1.2 : pitch * 0.45;
        int bodyStart = verticalThreads ? marginX : marginY;
        int bodyEnd = verticalThreads ? w - marginX : h - marginY;

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                bool isBlack = x < marginX || y < marginY || x >= w - marginX || y >= h - marginY;
                if (isBlack)
                {
                    black[i] = true;
                    continue;
                }

                int axis = verticalThreads ? x : y;
                double v = 135 + 60 * Math.Cos(2 * Math.PI * axis / pitch) + rng.Next(-2, 3);
                // 沿螺絲軸向的輕微亮度漸層。
                v += verticalThreads ? (y - h / 2.0) * 0.05 : (x - w / 2.0) * 0.05;
                int g = (int)Math.Round(Math.Clamp(v, 20, 250));

                bool isDefect = false;
                if (withDefect)
                {
                    double dx = (x - dcx) / drx, dy = (y - dcy) / dry;
                    if (dx * dx + dy * dy <= 1.0)
                        isDefect = true;
                }

                if (isDefect)
                {
                    // 崩牙缺口：暗色且不再跟隨週期。
                    g = Math.Clamp(55 + rng.Next(-3, 4), 0, 255);
                    defect[i] = true;
                    label[i] = 1;
                }
                else
                {
                    // 最邊端一牙：本體起點後第一個節距內，或終點前最後一個節距內。
                    int pos = verticalThreads ? x : y;
                    if (pos < bodyStart + pitch || pos >= bodyEnd - pitch)
                        edge[i] = true;
                    else
                        normal[i] = true;
                }

                rgb[i * 3] = (byte)g;
                rgb[i * 3 + 1] = (byte)g;
                rgb[i * 3 + 2] = (byte)g;
            }
        }

        return (rgb, label, normal, defect, black, edge);
    }

    private static double MeanChannel(byte[] img, bool[] mask, int channel)
    {
        double sum = 0;
        int n = 0;
        for (int i = 0; i < mask.Length; i++)
        {
            if (!mask[i]) continue;
            sum += img[i * 3 + channel];
            n++;
        }

        return n == 0 ? 0 : sum / n;
    }

    private static int MaxChannel(byte[] img, bool[] mask, int channel)
    {
        int max = 0;
        for (int i = 0; i < mask.Length; i++)
        {
            if (mask[i]) max = Math.Max(max, img[i * 3 + channel]);
        }

        return max;
    }

    [Theory]
    [InlineData(16, true)]
    [InlineData(22, true)]
    [InlineData(16, false)]
    [InlineData(22, false)]
    public void EstimateThreadPeriod_FindsAxisAndPitch(int pitch, bool verticalThreads)
    {
        var (rgb, _, _, _, _, _) = MakeThread(3, pitch, verticalThreads, withDefect: true);
        var est = SegmentationColorPreprocess.EstimateThreadPeriod(rgb, TW, TH, 3);
        _output.WriteLine($"P={pitch}，垂直條紋={verticalThreads}：估測主軸 {est.Axis}，節距 {est.Pitch}，峰值 {est.Peak:F3}（X {est.PeakX:F3}／Y {est.PeakY:F3}）");
        Assert.Equal(verticalThreads ? SegmentationColorPreprocess.ThreadPeriodAxis.AlongX : SegmentationColorPreprocess.ThreadPeriodAxis.AlongY, est.Axis);
        Assert.True(Math.Abs(est.Pitch - pitch) <= 1, $"節距估測誤差過大：{est.Pitch} vs {pitch}");
    }

    [Theory]
    [InlineData(16, true)]
    [InlineData(22, false)]
    public void ThreadResidual_SuppressesNormalThreads_AndHighlightsBrokenTooth(int pitch, bool verticalThreads)
    {
        var (rgb, _, normal, defect, black, edge) = MakeThread(5, pitch, verticalThreads, withDefect: true);
        var output = SegmentationColorPreprocess.Apply(rgb, TW, TH, 3, SegmentationColorPreprocessMode.ThreadPeriodicResidual);
        Assert.Equal(TW * TH * 3, output.Length);

        double normalRes = MeanChannel(output, normal, 1);
        double defectRes = MeanChannel(output, defect, 1);
        double edgeRes = MeanChannel(output, edge, 1);
        int edgeMax = MaxChannel(output, edge, 1);
        int blackMax = 0;
        for (int c = 0; c < 3; c++)
            blackMax = Math.Max(blackMax, MaxChannel(output, black, c));
        double ratio = defectRes / Math.Max(normalRes, 0.5);
        _output.WriteLine($"P={pitch}，垂直條紋={verticalThreads}：正常牙殘差均值 {normalRes:F2}，崩牙殘差均值 {defectRes:F2}，抑制比 {ratio:F1} 倍；邊端牙殘差均值 {edgeRes:F2}、最大 {edgeMax}；黑底三通道最大 {blackMax}");

        Assert.True(normalRes < 20, $"正常牙紋殘差未被有效抑制：{normalRes:F2}");
        Assert.True(defectRes > normalRes * 4 && defectRes > 60, $"崩牙殘差對比不足：崩牙 {defectRes:F2}，正常 {normalRes:F2}");
        Assert.True(edgeRes < defectRes * 0.5, $"螺牙最邊端牙產生假高訊號：{edgeRes:F2}");
        Assert.Equal(0, blackMax);

        // 通道 0 保留原灰階結構。
        double grayMean = MeanChannel(output, normal, 0);
        Assert.True(grayMean > 60, $"通道 0 未保留原灰階：{grayMean:F2}");
    }

    [Fact]
    public void ThreadResidual_ExtremeInputs_DoNotCrash_AndProduceNoNaN()
    {
        // 全黑
        var black = new byte[64 * 48 * 3];
        var o1 = SegmentationColorPreprocess.ApplyThreadPeriodicResidual(black, 64, 48, 3);
        Assert.All(o1, v => Assert.Equal(0, v));

        // 純色
        var flat = Enumerable.Repeat((byte)150, 64 * 48 * 3).ToArray();
        var o2 = SegmentationColorPreprocess.ApplyThreadPeriodicResidual(flat, 64, 48, 3);
        Assert.Equal(64 * 48 * 3, o2.Length);
        for (int i = 0; i < 64 * 48; i++)
        {
            Assert.Equal(150, o2[i * 3]);
            Assert.Equal(0, o2[i * 3 + 1]);
        }

        var estFlat = SegmentationColorPreprocess.EstimateThreadPeriod(flat, 64, 48, 3);
        Assert.False(estFlat.HasPeriod);
        Assert.True(double.IsFinite(estFlat.Peak));

        // 極小圖與單通道
        foreach (var (w, h, c) in new[] { (1, 1, 3), (3, 2, 1), (8, 8, 3), (5, 40, 1) })
        {
            var img = new byte[w * h * c];
            for (int i = 0; i < img.Length; i++) img[i] = (byte)(30 + (i * 37) % 200);
            var o = SegmentationColorPreprocess.ApplyThreadPeriodicResidual(img, w, h, c);
            Assert.Equal(w * h * 3, o.Length);
            var e = SegmentationColorPreprocess.EstimateThreadPeriod(img, w, h, c);
            Assert.True(double.IsFinite(e.Peak));
        }

        // 舊專案與銹水模式不受影響
        Assert.Equal(SegmentationColorPreprocessMode.StandardRgb, SegmentationColorPreprocess.Normalize((SegmentationColorPreprocessMode)99));
        Assert.Equal(SegmentationColorPreprocessMode.ThreadPeriodicResidual, SegmentationColorPreprocess.Normalize(SegmentationColorPreprocessMode.ThreadPeriodicResidual));
        var (rgb, _, _, _, _) = (MakeThread(1, 16, true, true).Rgb, 0, 0, 0, 0);
        Assert.Same(rgb, SegmentationColorPreprocess.Apply(rgb, TW, TH, 3, SegmentationColorPreprocessMode.StandardRgb));
        Assert.Equal("螺牙週期紋理抑制（去正常牙紋）", SegmentationColorPreprocess.DisplayName(SegmentationColorPreprocessMode.ThreadPeriodicResidual));
    }

    [Fact]
    public void ThreadResidual_Performance_Release_Cpu_Under10Ms()
    {
        foreach (var (w, h) in new[] { (640, 480), (782, 582) })
        {
            var (rgb, _, _, _, _, _) = MakeThread(7, 16, true, true, w, h);
            for (int i = 0; i < 5; i++)
                SegmentationColorPreprocess.ApplyThreadPeriodicResidual(rgb, w, h, 3);
            var times = new List<double>();
            for (int i = 0; i < 30; i++)
            {
                var sw = Stopwatch.StartNew();
                var o = SegmentationColorPreprocess.ApplyThreadPeriodicResidual(rgb, w, h, 3);
                sw.Stop();
                Assert.Equal(w * h * 3, o.Length);
                times.Add(sw.Elapsed.TotalMilliseconds);
            }

            times.Sort();
            double median = times[times.Count / 2];
#if DEBUG
            const double limit = 60.0; // Debug 未最佳化，僅作防退化上限；正式門檻以 Release 實測為準。
#else
            const double limit = 10.0;
#endif
            _output.WriteLine($"{w}×{h} ThreadPeriodicResidual 純 CPU 耗時：中位數 {median:F2} ms，最小 {times[0]:F2} ms，最大 {times[^1]:F2} ms（上限 {limit} ms）");
            Assert.True(median < limit, $"{w}×{h} 前處理耗時 {median:F2} ms 超過 {limit} ms");
        }
    }

    // ===== 端到端 =====

    private static (OpenProjectState Project, string NodeId) CreateSegProject(TempWorkspace tmp, string name)
    {
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject(name);
        var flow = new FlowEditorState(project.Flow);
        Assert.True(flow.AddNode("segment", flow.Document.Nodes[0].Id).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var nodeId = project.Flow.Nodes.First(n => n.TypeId == "segment").Id;
        return (project, nodeId);
    }

    private static SegmentationTrainSample ThreadSample(string id, int seed, int pitch, bool vertical, bool ng)
    {
        var (rgb, label, _, _, _, _) = MakeThread(seed, pitch, vertical, ng);
        return new SegmentationTrainSample { ImageId = id, Width = TW, Height = TH, Channels = 3, Image = rgb, Label = label, Focus = new byte[TW * TH], Ignore = new byte[TW * TH] };
    }

    private static SegmentationInferConfig CpuInfer() => new()
    {
        DeviceMode = ComputeDeviceMode.Cpu,
        CpuThreads = 4,
        InferMode = InferMode.FastStart,
        PixelThreshold = 0.5
    };

    private static (double Recall, int Fp, int BlackFp) Score(SegmentationTrainingService svc, OpenProjectState project, string nodeId, string id, ushort[] label, bool[] black)
    {
        var applied = svc.RecalcFromCache(project.RootPath, nodeId, id, CpuInfer());
        int defect = 0, hit = 0, fp = 0, blackFp = 0;
        for (int i = 0; i < label.Length; i++)
        {
            bool pred = applied.Mask[i] != 0;
            if (label[i] != 0) { defect++; if (pred) hit++; }
            else if (pred) { fp++; if (black[i]) blackFp++; }
        }

        return (defect == 0 ? 0 : hit / (double)defect, fp, blackFp);
    }

    [Fact]
    public void EndToEnd_ThreadPeriodicResidual_TrainsAndDetectsBrokenTooth_CpuOnly()
    {
        var svc = new SegmentationTrainingService();
        if (!svc.Native.Probe().HasLibTorch) return;
        using var tmp = new TempWorkspace();
        var (project, nodeId) = CreateSegProject(tmp, "螺牙週期殘差端到端");
        var train = new List<SegmentationTrainSample>
        {
            ThreadSample("ng1", 11, 16, true, true),
            ThreadSample("ng2", 12, 16, true, true),
            ThreadSample("ng3", 17, 16, true, true),
            ThreadSample("ok1", 13, 16, true, false),
            ThreadSample("ok2", 14, 16, true, false),
            ThreadSample("ok3", 18, 16, true, false)
        };
        var val = new List<SegmentationTrainSample> { ThreadSample("vng", 15, 16, true, true), ThreadSample("vok", 16, 16, true, false) };
        var cfg = new SegmentationTrainConfig
        {
            Architecture = SegmentationArchitecture.SmallDefect,
            ChannelMode = ChannelMode.Color,
            Epochs = 40,
            BatchSize = 4,
            Seed = 2026,
            PrecisionMode = PrecisionLevelMode.Manual,
            CustomInputWidth = TW,
            CustomInputHeight = TH,
            DeviceMode = ComputeDeviceMode.Cpu,
            CpuThreads = 4,
            ColorPreprocessMode = SegmentationColorPreprocessMode.ThreadPeriodicResidual
        };
        var sw = Stopwatch.StartNew();
        var res = svc.Train(project, nodeId, cfg, train, validationSamples: val);
        sw.Stop();
        Assert.True(res.Success, res.Message);

        var meta = svc.TryLoadMeta(project.RootPath, nodeId);
        Assert.NotNull(meta);
        Assert.Equal(SegmentationColorPreprocessMode.ThreadPeriodicResidual, meta!.ColorPreprocessMode);
        var nodeDir = SegmentationTrainingService.NodeDir(project.RootPath, nodeId);
        var saved = SegmentationColorPreprocess.TryLoadProjectSettings(nodeDir);
        Assert.NotNull(saved);
        Assert.Equal(SegmentationColorPreprocessMode.ThreadPeriodicResidual, saved!.ColorPreprocessMode);
        var metaJson = File.ReadAllText(SegmentationTrainingService.MetaPath(project.RootPath, nodeId));
        Assert.Contains("\"colorPreprocessMode\": \"ThreadPeriodicResidual\"", metaJson);

        var probe = MakeThread(99, 16, true, true, defectCenter: (190, 110));
        var infer = svc.InferImage(project, nodeId, "probe", probe.Rgb, TW, TH, 3, CpuInfer(), writeProbCache: false);
        Assert.True(infer.Success, infer.Message);
        var (recall, fp, blackFp) = Score(svc, project, nodeId, "probe", probe.Label, probe.Black);
        _output.WriteLine($"螺牙週期殘差端到端：訓練 {sw.Elapsed.TotalMilliseconds:F0} ms，崩牙像素召回 {recall:P1}，背景誤報 {fp}，黑底誤報 {blackFp}");
        Assert.True(recall >= 0.5, $"崩牙召回不足：{recall:P1}");
        Assert.True(fp < TW * TH * 0.05, $"背景誤報過多：{fp}");
        Assert.Equal(0, blackFp);

        var ok = MakeThread(123, 16, true, false);
        Assert.True(svc.InferImage(project, nodeId, "okprobe", ok.Rgb, TW, TH, 3, CpuInfer(), writeProbCache: false).Success);
        var okScore = Score(svc, project, nodeId, "okprobe", ok.Label, ok.Black);
        _output.WriteLine($"OK 正常螺牙誤報像素 {okScore.Fp}（黑底 {okScore.BlackFp}）");
        Assert.Equal(0, okScore.Fp);

        // .vzmodel 匯出保留模式。
        var exportDir = Path.Combine(tmp.Root, "export-vzmodel");
        new VzAiStudio.Core.Services.ModelExportService().Export(project, nodeId, "segment", "分割", exportDir);
        var exportedMeta = JsonFileStore.Read<ModelMetaDocument>(Path.Combine(exportDir, "model-meta.json"), "匯出模型中繼資料");
        Assert.Equal(SegmentationColorPreprocessMode.ThreadPeriodicResidual, exportedMeta.ColorPreprocessMode);
    }

    [Fact]
    public void EndToEnd_ThreadPeriodicResidual_CombinedWithTiling_AppliesPreprocessToTiles()
    {
        var svc = new SegmentationTrainingService();
        if (!svc.Native.Probe().HasLibTorch) return;
        using var tmp = new TempWorkspace();
        var (project, nodeId) = CreateSegProject(tmp, "螺牙切片組合");
        var train = new List<SegmentationTrainSample>
        {
            ThreadSample("ng1", 21, 16, true, true),
            ThreadSample("ng2", 22, 16, true, true),
            ThreadSample("ok1", 23, 16, true, false)
        };
        var cfg = new SegmentationTrainConfig
        {
            Epochs = 4,
            BatchSize = 4,
            Seed = 7,
            DeviceMode = ComputeDeviceMode.Cpu,
            CpuThreads = 4,
            ColorPreprocessMode = SegmentationColorPreprocessMode.ThreadPeriodicResidual,
            EnableTiling = true,
            TileWidth = 160,
            TileHeight = 120,
            TileOverlap = 32
        };
        var res = svc.Train(project, nodeId, cfg, train);
        Assert.True(res.Success, res.Message);
        var meta = svc.TryLoadMeta(project.RootPath, nodeId)!;
        Assert.True(meta.EnableTiling);
        Assert.Equal(SegmentationColorPreprocessMode.ThreadPeriodicResidual, meta.ColorPreprocessMode);
        var probe = MakeThread(55, 16, true, true);
        Assert.True(svc.InferImage(project, nodeId, "probe", probe.Rgb, TW, TH, 3, CpuInfer(), writeProbCache: false).Success);
        var map = svc.TryLoadPrediction(project.RootPath, nodeId, "probe")!;
        Assert.Equal(TW, map.Width);
        Assert.Equal(TH, map.Height);
    }
}
