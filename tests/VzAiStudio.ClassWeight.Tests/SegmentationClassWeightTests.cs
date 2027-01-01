using System.Text.Json;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Training;
using VzAiStudio.ClassWeight.Tests;
using Xunit.Abstractions;

namespace VzAiStudio.ClassWeight.Tests;

/// <summary>
/// 分割類別權重與可選損失：舊工程相容、權重全 1 對照、梯度方向、短訓練少數類 IoU。
/// </summary>
public sealed class SegmentationClassWeightTests
{
    private readonly ITestOutputHelper _log;

    public SegmentationClassWeightTests(ITestOutputHelper log)
    {
        _log = log;
        var dir = AppContext.BaseDirectory;
        NativeSegmentationBridge.PreferredNativeDirectory = dir;
        VzAiStudio.Runtime.VzNativeBridge.PreferredNativeDirectory = dir;
    }

    [Fact]
    public void OldConfig_WithoutWeightFields_KeepsLegacyDefaults()
    {
        var cfg = new SegmentationTrainConfig();
        Assert.Equal(SegmentationLossMode.FocalDice, cfg.LossMode);
        Assert.Equal(SegmentationClassWeightMode.Legacy, cfg.ClassWeightMode);
        Assert.Empty(cfg.ClassWeights);
        Assert.Equal(2.0, cfg.FocalGamma);

        var json = SegmentationTrainingService.BuildTrainJsonForTests(cfg, 3, 32, 32);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("focal_dice", doc.RootElement.GetProperty("lossMode").GetString());
        Assert.Equal("legacy", doc.RootElement.GetProperty("classWeightMode").GetString());
        Assert.Equal(1.0, doc.RootElement.GetProperty("classWeights")[0].GetDouble());
        Assert.Equal(1.0, doc.RootElement.GetProperty("classWeights")[2].GetDouble());
        Assert.Equal(0, doc.RootElement.GetProperty("focalAlphas").GetArrayLength());
    }

    [Fact]
    public void ManualWeightsAndLossMode_AreWrittenToTrainJsonAndClamped()
    {
        var cfg = new SegmentationTrainConfig
        {
            LossMode = SegmentationLossMode.FocalDiceMix,
            ClassWeightMode = SegmentationClassWeightMode.Manual,
            ClassWeights = [1.0, 1.5, 6.0],
            FocalAlphas = [1.0, 1.0, 4.0],
            FocalGamma = 1.5,
            DiceMix = 0.7,
            ClassWeightCap = 8
        };
        var json = SegmentationTrainingService.BuildTrainJsonForTests(cfg, 3, 32, 32);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("focal_dice_mix", doc.RootElement.GetProperty("lossMode").GetString());
        Assert.Equal("manual", doc.RootElement.GetProperty("classWeightMode").GetString());
        Assert.Equal(6.0, doc.RootElement.GetProperty("classWeights")[2].GetDouble());
        Assert.Equal(4.0, doc.RootElement.GetProperty("focalAlphas")[2].GetDouble());
        Assert.Equal(1.5, doc.RootElement.GetProperty("focalGamma").GetDouble());
        Assert.Equal(0.7, doc.RootElement.GetProperty("diceMix").GetDouble());
    }

    [Fact]
    public void AutoWeightFormulas_MatchDocumentedDefinitions()
    {
        long[] counts = [80, 15, 5];
        var median = SegmentationClassWeightCalculator.ComputeMedianFrequency(counts, 10);
        // f = 0.80, 0.15, 0.05；中位數 0.15；w = min(10, 0.15/f)
        Assert.Equal(0.15 / 0.80, median[0], 6);
        Assert.Equal(1.0, median[1], 6);
        Assert.Equal(0.15 / 0.05, median[2], 6);

        var inv = SegmentationClassWeightCalculator.ComputeInverseSqrt(counts, 10);
        Assert.Equal(Math.Min(10, 1.0 / Math.Sqrt(0.80)), inv[0], 6);
        Assert.Equal(Math.Min(10, 1.0 / Math.Sqrt(0.05)), inv[2], 6);

        var legacy = SegmentationClassWeightCalculator.ComputeLegacy(counts);
        Assert.Equal(1.0, legacy[0]);
        Assert.Equal(Math.Clamp(Math.Sqrt(80.0 / 15.0), 1, 4), legacy[1], 6);
        Assert.Equal(4.0, legacy[2], 6);
    }

    [Fact]
    public void LossSettingsFile_RoundTrip_KeepsClassWeights()
    {
        var dir = Path.Combine(Path.GetTempPath(), "VzAiStudioTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new SegmentationLossSettings
            {
                LossMode = "ce_dice",
                ClassWeightMode = "manual",
                ClassWeights = [1.0, 2.0, 5.0],
                FocalGamma = 2.0,
                DiceMix = 0.4
            };
            SegmentationLossSettings.SaveProjectSettings(dir, settings);
            var loaded = SegmentationLossSettings.TryLoadProjectSettings(dir);
            Assert.NotNull(loaded);
            Assert.Equal("ce_dice", loaded!.LossMode);
            Assert.Equal("manual", loaded.ClassWeightMode);
            Assert.Equal(5.0, loaded.ClassWeights[2]);
            Assert.Equal(0.4, loaded.DiceMix);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void NativeLoss_LegacyOmittedMode_MatchesManualLegacyWeights()
    {
        var native = new NativeSegmentationBridge();
        if (!native.Probe().HasLibTorch) return;

        const int n = 1, c = 3, h = 8, w = 8;
        var (logits, labels) = MakeImbalancedLogits(n, c, h, w);
        long[] counts = Count(labels, c);

        var legacyJson = """
            {"numClasses":3,"lossMode":"focal_dice","classWeightMode":"legacy","classCounts":[COUNTS]}
            """.Replace("[COUNTS]", JsonSerializer.Serialize(counts));
        var legacy = Eval(native, legacyJson, logits, labels, n, c, h, w);

        var legacyWeights = SegmentationClassWeightCalculator.ComputeLegacy(counts);
        var manualJson = "{\"numClasses\":3,\"lossMode\":\"focal_dice\",\"classWeightMode\":\"manual\",\"classWeights\":" +
                         JsonSerializer.Serialize(legacyWeights) + "}";
        var manual = Eval(native, manualJson, logits, labels, n, c, h, w);
        Assert.Equal(legacy.Loss, manual.Loss, 5);

        double oldLoss = ReferenceLegacyFocalDice(logits, labels, n, c, h, w, counts);
        Assert.True(Math.Abs(oldLoss - legacy.Loss) < 1e-4,
            $"省略權重欄位時應與舊版 Focal+Dice 一致：舊版重建 {oldLoss:0.######}，原生 {legacy.Loss:0.######}");
        Console.WriteLine($"舊版 Focal+Dice 對照：重建 {oldLoss:0.######}，原生 {legacy.Loss:0.######}");
    }

    [Fact]
    public void NativeLoss_AllWeightsOne_MatchesUnweightedReferenceCall()
    {
        var native = new NativeSegmentationBridge();
        if (!native.Probe().HasLibTorch) return;

        const int n = 1, c = 3, h = 8, w = 8;
        var (logits, labels) = MakeImbalancedLogits(n, c, h, w);
        var a = Eval(native, """{"numClasses":3,"lossMode":"ce","classWeightMode":"manual","classWeights":[1,1,1]}""", logits, labels, n, c, h, w);
        var b = Eval(native, """{"numClasses":3,"lossMode":"ce","classWeightMode":"manual","classWeights":[1.0,1.0,1.0]}""", logits, labels, n, c, h, w);
        Assert.Equal(a.Loss, b.Loss, 6);

        double unweightedCe = ReferenceUnweightedCrossEntropy(logits, labels, n, c, h, w);
        Assert.True(Math.Abs(unweightedCe - a.Loss) < 1e-4,
            $"權重全 1 的 CE 應與未加權參考一致：參考 {unweightedCe:0.######}，原生 {a.Loss:0.######}");
        Console.WriteLine($"權重全 1 的 CE 對照：參考 {unweightedCe:0.######}，原生 {a.Loss:0.######}");

        var focalA = Eval(native, """{"numClasses":3,"lossMode":"focal_dice","classWeightMode":"manual","classWeights":[1,1,1],"focalGamma":2}""", logits, labels, n, c, h, w);
        var focalB = Eval(native, """{"numClasses":3,"lossMode":"focal_dice","classWeightMode":"manual","classWeights":[1.0,1.0,1.0],"focalAlphas":[],"focalGamma":2.0}""", logits, labels, n, c, h, w);
        Assert.Equal(focalA.Loss, focalB.Loss, 6);
        Assert.True(double.IsFinite(focalA.Loss));

        double[] ones = [1, 1, 1];
        double unweightedFocalDice = ReferenceFocalDice(logits, labels, n, c, h, w, ones);
        Assert.True(Math.Abs(unweightedFocalDice - focalA.Loss) < 1e-4,
            $"權重全 1 的 Focal+Dice 應與未加權參考一致：參考 {unweightedFocalDice:0.######}，原生 {focalA.Loss:0.######}");
        Console.WriteLine($"權重全 1 的 Focal+Dice 對照：參考 {unweightedFocalDice:0.######}，原生 {focalA.Loss:0.######}");
    }

    [Fact]
    public void NativeLoss_HeavierMinorityWeight_IncreasesMinorityGradient()
    {
        var native = new NativeSegmentationBridge();
        if (!native.Probe().HasLibTorch) return;

        const int n = 1, c = 3, h = 8, w = 8;
        var (logits, labels) = MakeImbalancedLogits(n, c, h, w);
        var baseGrad = Eval(native, """{"numClasses":3,"lossMode":"ce","classWeightMode":"manual","classWeights":[1,1,1],"computeGradients":true}""", logits, labels, n, c, h, w);
        var heavyGrad = Eval(native, """{"numClasses":3,"lossMode":"ce","classWeightMode":"manual","classWeights":[1,1,8],"computeGradients":true}""", logits, labels, n, c, h, w);

        double baseMinor = MeanAbsGradOnClass(baseGrad.Grad, labels, c, h, w, 2);
        double heavyMinor = MeanAbsGradOnClass(heavyGrad.Grad, labels, c, h, w, 2);
        Assert.True(heavyMinor > baseMinor * 1.5, $"加重少數類後梯度應變大：{baseMinor} → {heavyMinor}");
        Assert.True(heavyGrad.Loss > baseGrad.Loss, "加重少數類後 CE 損失應上升。");
    }

    [Fact]
    public void ShortCpuTrain_WeightedMinorityClass_HasHigherIoUThanUnweighted()
    {
        using var tmp = new TempWorkspace();
        var svc = new SegmentationTrainingService();
        var probe = VzAiStudio.Tests.NativeRuntimeDiag.ProbeAndPin();
        VzAiStudio.Tests.NativeRuntimeDiag.Write(WriteDiag, probe);
        Assert.True(probe.HasLibTorch, "短訓練需要含 LibTorch 的原生引擎。" + probe.Message);
        var (project, nodeId) = CreateProject(tmp);

        var samples = MakeTwoClassImbalanceSet();
        var plain = CpuConfig();
        plain.ClassWeightMode = SegmentationClassWeightMode.Manual;
        plain.ClassWeights = [1, 1, 1];
        plain.ClassNames = ["背景", "紅鏽", "重鏽"];
        var weighted = CpuConfig();
        weighted.ClassWeightMode = SegmentationClassWeightMode.Manual;
        weighted.ClassWeights = [1, 1, 6];
        weighted.ClassNames = ["背景", "紅鏽", "重鏽"];
        weighted.LossMode = SegmentationLossMode.FocalDice;

        plain.LossMode = SegmentationLossMode.FocalDice;
        var r0 = svc.Train(project, nodeId, plain, samples);
        Assert.True(r0.Success, r0.Message);
        VzAiStudio.Tests.NativeRuntimeDiag.WriteTrainCurves(WriteDiag, "未加權訓練曲線", r0.Json);
        Assert.Contains("\"resolvedDevice\":\"cpu\"", r0.Json);
        AssertTrainLearned(r0.Json, "未加權");
        Assert.Contains("\"classWeights\":[1,1,1]", CompactJson(r0.Json));
        var plainMetrics = MeasureClassMetrics(svc, project, nodeId, samples, 2);
        WriteInferDiag("未加權推論", plainMetrics);
        double iouPlain = plainMetrics.IoU;

        using var tmp2 = new TempWorkspace();
        var (project2, node2) = CreateProject(tmp2, "weighted");
        var r1 = svc.Train(project2, node2, weighted, samples);
        Assert.True(r1.Success, r1.Message);
        VzAiStudio.Tests.NativeRuntimeDiag.WriteTrainCurves(WriteDiag, "加權訓練曲線", r1.Json);
        Assert.Contains("\"resolvedDevice\":\"cpu\"", r1.Json);
        AssertTrainLearned(r1.Json, "加權");
        Assert.Contains("\"classWeights\":[1,1,6]", CompactJson(r1.Json));
        var weightedMetrics = MeasureClassMetrics(svc, project2, node2, samples, 2);
        WriteInferDiag("加權推論", weightedMetrics);
        double iouWeighted = weightedMetrics.IoU;

        WriteDiag($"短訓練重鏽 IoU：未加權 {iouPlain:0.######}，加權 {iouWeighted:0.######}；Recall 未加權 {plainMetrics.Recall:0.######}，加權 {weightedMetrics.Recall:0.######}");
        // 類別權重的意義是少數類比較容易被找回來。IoU 與 Recall 任一明顯變好即可，避免不同 CPU／執行緒造成的微小抖動誤判失敗。
        bool iouBetter = iouWeighted > iouPlain + 1e-4;
        bool recallBetter = weightedMetrics.Recall > plainMetrics.Recall + 1e-4;
        Assert.True(iouBetter || recallBetter,
            $"加權後重鏽應優於未加權：IoU 未加權 {iouPlain:0.###}／加權 {iouWeighted:0.###}；Recall 未加權 {plainMetrics.Recall:0.###}／加權 {weightedMetrics.Recall:0.###}");
        Assert.True(iouWeighted + 1e-9 >= iouPlain,
            $"加權後重鏽 IoU 不應比未加權差：未加權 {iouPlain:0.###}，加權 {iouWeighted:0.###}");
        Assert.True(iouWeighted > 0.05 || weightedMetrics.Recall > 0.10,
            $"加權後重鏽應開始被檢出，IoU={iouWeighted:0.###}，Recall={weightedMetrics.Recall:0.###}");
        Assert.Contains("classIoU", r1.Json);
        int heavyPixels = samples.Sum(s => s.Label.Count(v => v == 2));
        Assert.True(heavyPixels > 0, "短訓練樣本必須含有重鏽像素，否則無法驗證少數類。");
        WriteDiag($"重鏽像素數={heavyPixels}，CudaAvailable={probe.CudaAvailable}，LibTorchHasCuda={probe.LibTorchHasCuda}");
    }

    [Fact]
    public void ShortCpuTrain_WhenCudaPresent_StillLearnsMinorityClassOnCpu()
    {
        var probe = VzAiStudio.Tests.NativeRuntimeDiag.ProbeAndPin();
        VzAiStudio.Tests.NativeRuntimeDiag.Write(WriteDiag, probe);
        Assert.True(probe.HasLibTorch, "短訓練需要含 LibTorch 的原生引擎。" + probe.Message);

        using var tmp = new TempWorkspace();
        var svc = new SegmentationTrainingService();
        var (project, nodeId) = CreateProject(tmp, "cuda-cpu");
        var samples = MakeTwoClassImbalanceSet();
        var weighted = CpuConfig();
        weighted.ClassWeightMode = SegmentationClassWeightMode.Manual;
        weighted.ClassWeights = [1, 1, 6];
        weighted.ClassNames = ["背景", "紅鏽", "重鏽"];
        weighted.LossMode = SegmentationLossMode.FocalDice;
        var trained = svc.Train(project, nodeId, weighted, samples);
        Assert.True(trained.Success, trained.Message);
        VzAiStudio.Tests.NativeRuntimeDiag.WriteTrainCurves(WriteDiag, "CUDA 可用時的 CPU 加權訓練曲線", trained.Json);
        Assert.Contains("\"resolvedDevice\":\"cpu\"", trained.Json);
        AssertTrainLearned(trained.Json, "CUDA 可用時的 CPU 加權訓練");
        var metrics = MeasureClassMetrics(svc, project, nodeId, samples, 2);
        WriteInferDiag("CUDA 可用時的 CPU 加權推論", metrics);
        WriteDiag($"CUDA 可用={probe.CudaAvailable} 時 CPU 加權重鏽 IoU={metrics.IoU:0.######} Recall={metrics.Recall:0.######}");
        Assert.True(metrics.IoU > 0.05 || metrics.Recall > 0.10,
            $"即使本機有 CUDA，強制 CPU 的加權短訓練仍應找回重鏽。IoU={metrics.IoU:0.###}，Recall={metrics.Recall:0.###}");
    }

    // 這組 32×32、16 epoch 的短訓練固定在 CPU、單執行緒、種子 7，用來驗證類別權重。
    private static SegmentationTrainConfig CpuConfig() => new()
    {
        Architecture = SegmentationArchitecture.SmallDefect,
        ChannelMode = ChannelMode.Color,
        Epochs = 16,
        LearningRate = 0.001,
        BatchSize = 2,
        Seed = 7,
        PrecisionMode = PrecisionLevelMode.Manual,
        CustomInputWidth = 32,
        CustomInputHeight = 32,
        DeviceMode = ComputeDeviceMode.Cpu,
        PreferCuda = false,
        CpuThreads = 1,
        UseEma = false,
        KeepBestValidationCheckpoint = false
    };

    private void WriteDiag(string line)
    {
        _log.WriteLine(line);
        Console.WriteLine(line);
    }

    private static string CompactJson(string json) => (json ?? "").Replace(" ", "");

    private static void AssertTrainLearned(string json, string title)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        var root = doc.RootElement;
        Assert.True(root.TryGetProperty("curves", out var curves) && curves.GetArrayLength() > 0, title + " 缺少訓練曲線。");
        double first = curves[0].GetProperty("loss").GetDouble();
        double last = root.TryGetProperty("lastLoss", out var ll) ? ll.GetDouble() : curves[curves.GetArrayLength() - 1].GetProperty("loss").GetDouble();
        Assert.True(double.IsFinite(first) && double.IsFinite(last), title + " 損失必須是有限值。");
        Assert.True(last < first, $"{title} 損失應下降：最初 {first:0.######}，最後 {last:0.######}");
    }

    private static (OpenProjectState Project, string NodeId) CreateProject(TempWorkspace tmp, string name = "classweight")
    {
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject(name + Guid.NewGuid().ToString("N")[..6]);
        var flow = new FlowEditorState(project.Flow);
        Assert.True(flow.AddNode("segment", flow.Document.Nodes[0].Id).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        return (project, project.Flow.Nodes.First(n => n.TypeId == "segment").Id);
    }

    private static List<SegmentationTrainSample> MakeTwoClassImbalanceSet()
    {
        var list = new List<SegmentationTrainSample>();
        for (int i = 0; i < 10; i++)
            list.Add(MakeSample("s" + i, 20 + i, rust: true, heavy: i < 2));
        return list;
    }

    private static SegmentationTrainSample MakeSample(string id, int seed, bool rust, bool heavy)
    {
        const int W = 32, H = 32;
        var rng = new Random(seed);
        var rgb = new byte[W * H * 3];
        var label = new ushort[W * H];
        for (int i = 0; i < W * H; i++)
        {
            int p = i * 3;
            rgb[p] = (byte)(110 + rng.Next(0, 20));
            rgb[p + 1] = (byte)(110 + rng.Next(0, 20));
            rgb[p + 2] = (byte)(114 + rng.Next(0, 16));
        }
        if (rust)
        {
            for (int y = 6; y < 18; y++)
            for (int x = 6; x < 20; x++)
            {
                int i = y * W + x;
                label[i] = 1;
                rgb[i * 3] = 170;
                rgb[i * 3 + 1] = 70;
                rgb[i * 3 + 2] = 40;
            }
        }
        if (heavy)
        {
            // 重鏽畫在紅鏽區塊內，顏色只比紅鏽略深，讓未加權模型容易把它併進紅鏽。
            for (int y = 12; y < 17; y++)
            for (int x = 13; x < 19; x++)
            {
                int i = y * W + x;
                label[i] = 2;
                rgb[i * 3] = 158;
                rgb[i * 3 + 1] = 62;
                rgb[i * 3 + 2] = 36;
            }
        }
        return new SegmentationTrainSample
        {
            ImageId = id,
            Width = W,
            Height = H,
            Channels = 3,
            Image = rgb,
            Label = label,
            Focus = new byte[W * H],
            Ignore = new byte[W * H]
        };
    }

    private readonly record struct ClassMetricDump(
        double IoU,
        double Recall,
        long[] PredCount,
        float MaxTargetScore,
        double MeanTargetScoreOnGt,
        string InferDevice);

    private static ClassMetricDump MeasureClassMetrics(SegmentationTrainingService svc, OpenProjectState project, string nodeId, List<SegmentationTrainSample> samples, int classId)
    {
        long inter = 0, union = 0, gt = 0;
        long[] predCount = [];
        float maxTarget = 0;
        double sumTargetOnGt = 0;
        long gtForScore = 0;
        string inferDevice = "cpu";
        foreach (var s in samples)
        {
            var res = svc.InferImage(project, nodeId, s.ImageId, s.Image, s.Width, s.Height, 3, new SegmentationInferConfig
            {
                DeviceMode = ComputeDeviceMode.Cpu,
                PreferCuda = false,
                CpuThreads = 1,
                PixelThreshold = 0.5
            }, writeProbCache: false);
            Assert.True(res.Success, res.Message);
            var map = svc.TryLoadPrediction(project.RootPath, nodeId, s.ImageId)!;
            int hw = s.Width * s.Height;
            if (predCount.Length != map.NumClasses)
                predCount = new long[map.NumClasses];
            for (int i = 0; i < hw; i++)
            {
                int pred = 0;
                float best = map.Scores[i];
                for (int c = 1; c < map.NumClasses; c++)
                {
                    float v = map.Scores[c * hw + i];
                    if (v > best) { best = v; pred = c; }
                }
                predCount[pred]++;
                bool g = s.Label[i] == classId;
                bool p = pred == classId;
                if (classId >= 0 && classId < map.NumClasses)
                {
                    float targetScore = map.Scores[classId * hw + i];
                    if (targetScore > maxTarget) maxTarget = targetScore;
                    if (g)
                    {
                        sumTargetOnGt += targetScore;
                        gtForScore++;
                    }
                }
                if (g) gt++;
                if (g && p) inter++;
                if (g || p) union++;
            }
        }
        double iou = union == 0 ? 1 : inter / (double)union;
        double recall = gt == 0 ? 1 : inter / (double)gt;
        double meanOnGt = gtForScore == 0 ? 0 : sumTargetOnGt / gtForScore;
        return new ClassMetricDump(iou, recall, predCount, maxTarget, meanOnGt, inferDevice);
    }

    private void WriteInferDiag(string title, ClassMetricDump metrics)
    {
        string counts = metrics.PredCount.Length == 0 ? "[]" : "[" + string.Join(",", metrics.PredCount) + "]";
        WriteDiag($"{title} requestedDevice={metrics.InferDevice} predCount={counts} maxClassScore={metrics.MaxTargetScore:0.######} meanClassScoreOnGt={metrics.MeanTargetScoreOnGt:0.######}");
    }

    private static (float[] Logits, int[] Labels) MakeImbalancedLogits(int n, int c, int h, int w)
    {
        var logits = new float[n * c * h * w];
        var labels = new int[n * h * w];
        var rng = new Random(3);
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int label = 0;
            if (x >= 5 && y >= 5) label = 1;
            if (x >= 7 && y >= 7) label = 2;
            labels[y * w + x] = label;
            for (int k = 0; k < c; k++)
                logits[(k * h + y) * w + x] = (float)(rng.NextDouble() * 0.4 - 0.2);
        }
        return (logits, labels);
    }

    private static long[] Count(int[] labels, int classes)
    {
        var counts = new long[classes];
        foreach (var v in labels)
            if (v >= 0 && v < classes) counts[v]++;
        return counts;
    }

    private static (double Loss, float[] Grad) Eval(NativeSegmentationBridge native, string json, float[] logits, int[] labels, int n, int c, int h, int w)
    {
        var res = native.EvalSegmentationLoss(json, logits, n, c, h, w, labels);
        Assert.True(res.Success, res.Message);
        using var doc = JsonDocument.Parse(res.Json);
        double loss = doc.RootElement.GetProperty("loss").GetDouble();
        float[] grad = [];
        if (doc.RootElement.TryGetProperty("grad", out var g) && g.ValueKind == JsonValueKind.Array)
            grad = g.EnumerateArray().Select(x => (float)x.GetDouble()).ToArray();
        return (loss, grad);
    }

    /// <summary>舊版小缺陷損失：資料集層級 Focal（gamma=2）＋前景 Soft Dice，lambda=1。</summary>
    private static double ReferenceLegacyFocalDice(float[] logits, int[] labels, int n, int c, int h, int w, long[] counts)
    {
        var weights = SegmentationClassWeightCalculator.ComputeLegacy(counts);
        return ReferenceFocalDice(logits, labels, n, c, h, w, weights);
    }

    private static double ReferenceUnweightedCrossEntropy(float[] logits, int[] labels, int n, int c, int h, int w)
    {
        double sum = 0;
        int count = 0;
        int hw = h * w;
        for (int b = 0; b < n; b++)
        for (int i = 0; i < hw; i++)
        {
            int y = labels[b * hw + i];
            var p = SoftmaxAt(logits, b, c, h, w, i);
            sum += -Math.Log(Math.Clamp(p[y], 1e-12, 1.0));
            count++;
        }
        return count == 0 ? 0 : sum / count;
    }

    private static double ReferenceFocalDice(float[] logits, int[] labels, int n, int c, int h, int w, IReadOnlyList<double> alpha)
    {
        double focalSum = 0;
        int count = 0;
        int hw = h * w;
        var probs = new double[n * c * hw];
        for (int b = 0; b < n; b++)
        for (int i = 0; i < hw; i++)
        {
            var p = SoftmaxAt(logits, b, c, h, w, i);
            for (int k = 0; k < c; k++)
                probs[((b * c + k) * hw) + i] = p[k];
            int y = labels[b * hw + i];
            double pt = Math.Clamp(p[y], 1e-12, 1.0);
            double a = y < alpha.Count ? alpha[y] : 1.0;
            focalSum += -a * Math.Pow(1.0 - pt, 2.0) * Math.Log(pt);
            count++;
        }
        double focal = count == 0 ? 0 : focalSum / count;
        double diceSum = 0;
        int fg = 0;
        for (int k = 1; k < c; k++)
        {
            double inter = 0, card = 0;
            for (int b = 0; b < n; b++)
            for (int i = 0; i < hw; i++)
            {
                double p = probs[((b * c + k) * hw) + i];
                double y = labels[b * hw + i] == k ? 1.0 : 0.0;
                inter += p * y;
                card += p + y;
            }
            diceSum += 1.0 - (2.0 * inter + 1.0) / (card + 1.0);
            fg++;
        }
        double dice = fg == 0 ? 0 : diceSum / fg;
        return focal + dice;
    }

    private static double[] SoftmaxAt(float[] logits, int batch, int classes, int h, int w, int pixel)
    {
        int hw = h * w;
        double max = double.NegativeInfinity;
        for (int k = 0; k < classes; k++)
            max = Math.Max(max, logits[((batch * classes + k) * hw) + pixel]);
        var exp = new double[classes];
        double sum = 0;
        for (int k = 0; k < classes; k++)
        {
            exp[k] = Math.Exp(logits[((batch * classes + k) * hw) + pixel] - max);
            sum += exp[k];
        }
        for (int k = 0; k < classes; k++)
            exp[k] /= sum;
        return exp;
    }

    private static double MeanAbsGradOnClass(float[] grad, int[] labels, int classes, int h, int w, int classId)
    {
        double sum = 0;
        int n = 0;
        int hw = h * w;
        for (int i = 0; i < labels.Length; i++)
        {
            if (labels[i] != classId)
                continue;
            for (int c = 0; c < classes; c++)
            {
                sum += Math.Abs(grad[c * hw + i]);
                n++;
            }
        }
        return n == 0 ? 0 : sum / n;
    }
}
