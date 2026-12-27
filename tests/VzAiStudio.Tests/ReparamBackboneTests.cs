using System.Diagnostics;
using System.Text.Json;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;
using Xunit;
using Xunit.Abstractions;

namespace VzAiStudio.Tests;

/// <summary>
/// P2-6：RepVGG 式可重參數化骨幹（含完整前後對照，全程純 CPU FP32）。
/// 1. 數學等價對照：同一訓練完成的 RepVGG 監督分割模型，未融合三分支（VZ_DISABLE_REPARAM_FUSION=1）
///    與重參數化單卷積（預設）推論同一批影像，機率圖最大絕對誤差 &lt; 1e-5、二值遮罩 IoU = 1.0000。
/// 2. 純 CPU 推論速度前後對照：實測 128×128 與 256×256 下 RepVGG 未融合 vs RepVGG 融合單卷積 vs 標準 UNet（含 Conv+BN 融合）。
/// 3. 訓練精度、存檔重載與續訓對照：相同資料集與隨機種子下比較標準 UNet 與 RepVGG 的驗證集像素 F1／IoU／圖級 F1 與耗時，
///    驗證存檔重載一致、斷點續訓正常且未指定骨幹時預設維持標準 UNet。
/// </summary>
[Collection("NativeSeed")]
public sealed class ReparamBackboneTests
{
    private const string ReparamEnvName = "VZ_DISABLE_REPARAM_FUSION";
    private const int SW = 64;
    private const int SH = 64;
    private readonly ITestOutputHelper _output;

    public ReparamBackboneTests(ITestOutputHelper output) => _output = output;

    /// <summary>暫時切換 RepVGG 重參數化環境變數，Dispose 時還原。</summary>
    private sealed class ReparamSwitch : IDisposable
    {
        private readonly string? _previous = Environment.GetEnvironmentVariable(ReparamEnvName);

        public ReparamSwitch(bool disableReparam)
        {
            Environment.SetEnvironmentVariable(ReparamEnvName, disableReparam ? "1" : null);
        }

        public void Dispose() => Environment.SetEnvironmentVariable(ReparamEnvName, _previous);
    }

    private static byte[] MakeMetalImage(int w, int h, int seed, (int X, int Y, int Size)? spot)
    {
        var rng = new Random(seed);
        var rgb = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int p = (y * w + x) * 3;
                int baseV = 122 + rng.Next(-10, 11) + (x % 6 == 0 ? 14 : 0);
                rgb[p] = (byte)baseV;
                rgb[p + 1] = (byte)baseV;
                rgb[p + 2] = (byte)(baseV + 4);
            }
        }
        if (spot is { } s)
        {
            for (int y = s.Y; y < Math.Min(h, s.Y + s.Size); y++)
            {
                for (int x = s.X; x < Math.Min(w, s.X + s.Size); x++)
                {
                    int p = (y * w + x) * 3;
                    rgb[p] = 195;
                    rgb[p + 1] = 65;
                    rgb[p + 2] = 28;
                }
            }
        }
        return rgb;
    }

    private static SegmentationTrainSample MakeSample(string id, int seed, (int X, int Y, int Size)? spot)
    {
        var label = new ushort[SW * SH];
        if (spot is { } s)
        {
            for (int y = s.Y; y < Math.Min(SH, s.Y + s.Size); y++)
                for (int x = s.X; x < Math.Min(SW, s.X + s.Size); x++)
                    label[y * SW + x] = 1;
        }
        return new SegmentationTrainSample
        {
            ImageId = id,
            Width = SW,
            Height = SH,
            Channels = 3,
            Image = MakeMetalImage(SW, SH, seed, spot),
            Label = label,
            Focus = new byte[SW * SH],
            Ignore = new byte[SW * SH]
        };
    }

    private static List<SegmentationTrainSample> BuildTrainSet()
    {
        (int X, int Y, int Size)[] spots =
        {
            (8, 10, 10), (38, 12, 10), (20, 36, 11),
            (44, 42, 10), (26, 18, 9), (10, 44, 10)
        };
        var list = new List<SegmentationTrainSample>();
        for (int i = 0; i < spots.Length; i++)
            list.Add(MakeSample($"tr_ng_{i}", 100 + i, spots[i]));
        list.Add(MakeSample("tr_ok_0", 300, null));
        list.Add(MakeSample("tr_ok_1", 301, null));
        return list;
    }

    private static List<SegmentationTrainSample> BuildValidationSet()
    {
        (int X, int Y, int Size)[] spots =
        {
            (14, 16, 10), (36, 30, 10), (24, 44, 9), (42, 14, 10)
        };
        var list = new List<SegmentationTrainSample>();
        for (int i = 0; i < spots.Length; i++)
            list.Add(MakeSample($"val_ng_{i}", 500 + i, spots[i]));
        list.Add(MakeSample("val_ok_0", 700, null));
        list.Add(MakeSample("val_ok_1", 701, null));
        return list;
    }

    private static (OpenProjectState Project, string NodeId) CreateSegProject(TempWorkspace tmp, string name)
    {
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject(name);
        var flow = new FlowEditorState(project.Flow);
        Assert.True(flow.AddNode("segment", flow.Document.Nodes[0].Id).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        return (project, project.Flow.Nodes.First(n => n.TypeId == "segment").Id);
    }

    private static SegmentationTrainConfig MakeCpuTrainConfig(SegmentationBackbone backbone, int epochs, int seed = 2026) => new()
    {
        Architecture = SegmentationArchitecture.SmallDefect,
        Backbone = backbone,
        ChannelMode = ChannelMode.Color,
        PrecisionMode = PrecisionLevelMode.Manual,
        CustomInputWidth = SW,
        CustomInputHeight = SH,
        Epochs = epochs,
        BatchSize = 2,
        Seed = seed,
        LearningRate = 0.002,
        DeviceMode = ComputeDeviceMode.Cpu,
        PreferCuda = false,
        UseEma = true,
        KeepBestValidationCheckpoint = true
    };

    private static SegmentationInferConfig MakeCpuInferConfig() => new()
    {
        DeviceMode = ComputeDeviceMode.Cpu,
        PreferCuda = false,
        InferMode = InferMode.FastStart,
        PixelThreshold = 0.5,
        RegionThreshold = 0.5
    };

    /// <summary>執行推論並回傳前景（class 1）機率圖（長度 Width * Height）。</summary>
    private static float[] InferDefectProb(
        SegmentationTrainingService svc,
        OpenProjectState project,
        string nodeId,
        string imageId,
        byte[] img,
        int w,
        int h,
        int channels,
        SegmentationInferConfig inferCfg)
    {
        var res = svc.InferImage(project, nodeId, imageId, img, w, h, channels, inferCfg, writeProbCache: false);
        Assert.True(res.Success, res.Message);
        var map = svc.TryLoadPrediction(project.RootPath, nodeId, imageId);
        Assert.NotNull(map);
        int n = map!.Width * map.Height;
        Assert.True(map.NumClasses >= 2);
        var fg = new float[n];
        Array.Copy(map.Scores, n, fg, 0, n);
        return fg;
    }

    private static (double PixelF1, double PixelIoU, double ImageF1) EvaluateValidation(
        SegmentationTrainingService svc,
        OpenProjectState project,
        string nodeId,
        IReadOnlyList<SegmentationTrainSample> valSet,
        string tag,
        float threshold = 0.5f)
    {
        long tp = 0, fp = 0, fn = 0;
        int imgTp = 0, imgFp = 0, imgFn = 0;
        var inferCfg = MakeCpuInferConfig();

        foreach (var s in valSet)
        {
            var prob = InferDefectProb(svc, project, nodeId, $"{tag}_{s.ImageId}", s.Image, s.Width, s.Height, s.Channels, inferCfg);
            Assert.Equal(s.Width * s.Height, prob.Length);

            bool gtHasDefect = false;
            bool predHasDefect = false;
            for (int i = 0; i < prob.Length; i++)
            {
                bool gt = s.Label[i] > 0;
                bool pred = prob[i] >= threshold;
                if (gt) gtHasDefect = true;
                if (pred) predHasDefect = true;
                if (gt && pred) tp++;
                else if (!gt && pred) fp++;
                else if (gt && !pred) fn++;
            }

            if (gtHasDefect && predHasDefect) imgTp++;
            else if (!gtHasDefect && predHasDefect) imgFp++;
            else if (gtHasDefect && !predHasDefect) imgFn++;
        }

        double pixelF1 = (2.0 * tp + fp + fn) > 0 ? (2.0 * tp) / (2.0 * tp + fp + fn) : 0.0;
        double pixelIou = (tp + fp + fn) > 0 ? (double)tp / (tp + fp + fn) : 0.0;
        double imageF1 = (2 * imgTp + imgFp + imgFn) > 0 ? (2.0 * imgTp) / (2 * imgTp + imgFp + imgFn) : 0.0;
        return (pixelF1, pixelIou, imageF1);
    }

    [Fact]
    public void RepVgg_DeploySwitch_IsMathematicallyEquivalentToMultiBranch()
    {
        using var tmp = new TempWorkspace();
        var (project, nodeId) = CreateSegProject(tmp, "reparam_equiv");
        var svc = tmp.Session.Training;
        var trainSet = BuildTrainSet();
        var valSet = BuildValidationSet();

        var trainRes = svc.Train(project, nodeId, MakeCpuTrainConfig(SegmentationBackbone.RepVgg, epochs: 6), trainSet, validationSamples: valSet);
        Assert.True(trainRes.Success, trainRes.Message);

        var meta = svc.TryLoadMeta(project.RootPath, nodeId);
        Assert.NotNull(meta);
        Assert.Equal("repvgg", meta!.Backbone);

        var inferCfg = MakeCpuInferConfig();
        var multiBranchProbs = new List<float[]>();
        using (new ReparamSwitch(disableReparam: true))
        {
            foreach (var s in valSet)
            {
                multiBranchProbs.Add(InferDefectProb(svc, project, nodeId, "unfused_" + s.ImageId, s.Image, s.Width, s.Height, s.Channels, inferCfg));
            }
        }

        var deployedProbs = new List<float[]>();
        using (new ReparamSwitch(disableReparam: false))
        {
            foreach (var s in valSet)
            {
                deployedProbs.Add(InferDefectProb(svc, project, nodeId, "fused_" + s.ImageId, s.Image, s.Width, s.Height, s.Channels, inferCfg));
            }
        }

        double maxAbsDiff = 0.0;
        long inter = 0, union = 0;
        int totalPixels = 0;
        int identicalBinary = 0;

        for (int k = 0; k < valSet.Count; k++)
        {
            var p0 = multiBranchProbs[k];
            var p1 = deployedProbs[k];
            Assert.Equal(p0.Length, p1.Length);
            for (int i = 0; i < p0.Length; i++)
            {
                Assert.True(float.IsFinite(p0[i]) && float.IsFinite(p1[i]), "推論機率包含非有限值");
                double diff = Math.Abs(p0[i] - p1[i]);
                if (diff > maxAbsDiff) maxAbsDiff = diff;
                bool b0 = p0[i] >= 0.5f;
                bool b1 = p1[i] >= 0.5f;
                if (b0 == b1) identicalBinary++;
                if (b0 && b1) inter++;
                if (b0 || b1) union++;
                totalPixels++;
            }
        }

        double binaryIoU = union > 0 ? (double)inter / union : 1.0;
        _output.WriteLine($"[數學等價對照] 驗證影像 {valSet.Count} 張（共 {totalPixels} 像素）");
        _output.WriteLine($"[數學等價對照] 未融合三分支 vs 重參數化單卷積 機率圖最大絕對誤差 = {maxAbsDiff:E4}");
        _output.WriteLine($"[數學等價對照] 二值遮罩一致率 = {identicalBinary}/{totalPixels} ({(double)identicalBinary / totalPixels:P4})，遮罩 IoU = {binaryIoU:F6}");

        Assert.True(maxAbsDiff < 1e-5, $"重參數化前後機率圖最大絕對誤差過大：{maxAbsDiff:E4}");
        Assert.Equal(totalPixels, identicalBinary);
        Assert.Equal(1.0, binaryIoU, 6);
    }

    [Fact]
    public void RepVgg_CpuInferenceSpeed_BeforeAndAfterReparam_AndVsStandardUNet()
    {
        var estimator = new InferenceSpeedEstimatorService();

        foreach (int size in new[] { 128, 256 })
        {
            var repCfg = new SegmentationTrainConfig
            {
                Architecture = SegmentationArchitecture.SmallDefect,
                Backbone = SegmentationBackbone.RepVgg,
                ChannelMode = ChannelMode.Color,
                PrecisionMode = PrecisionLevelMode.Manual,
                CustomInputWidth = size,
                CustomInputHeight = size,
                DeviceMode = ComputeDeviceMode.Cpu,
                PreferCuda = false
            };
            var unetCfg = new SegmentationTrainConfig
            {
                Architecture = SegmentationArchitecture.SmallDefect,
                Backbone = SegmentationBackbone.StandardUNet,
                ChannelMode = ChannelMode.Color,
                PrecisionMode = PrecisionLevelMode.Manual,
                CustomInputWidth = size,
                CustomInputHeight = size,
                DeviceMode = ComputeDeviceMode.Cpu,
                PreferCuda = false
            };

            InferenceSpeedEstimateResult repUnfused;
            using (new ReparamSwitch(disableReparam: true))
            {
                repUnfused = estimator.EstimateSegmentation(repCfg, size, size, numClasses: 2, warmupRuns: 3, runs: 9);
            }

            InferenceSpeedEstimateResult repFused;
            using (new ReparamSwitch(disableReparam: false))
            {
                repFused = estimator.EstimateSegmentation(repCfg, size, size, numClasses: 2, warmupRuns: 3, runs: 9);
            }

            var unetFused = estimator.EstimateSegmentation(unetCfg, size, size, numClasses: 2, warmupRuns: 3, runs: 9);

            Assert.True(repUnfused.Success, repUnfused.ErrorMessage);
            Assert.True(repFused.Success, repFused.ErrorMessage);
            Assert.True(unetFused.Success, unetFused.ErrorMessage);

            Assert.Equal("repvgg", repUnfused.Backbone);
            Assert.False(repUnfused.ReparamFused);
            Assert.Equal("repvgg", repFused.Backbone);
            Assert.True(repFused.ReparamFused);
            Assert.Equal("unet", unetFused.Backbone);
            Assert.False(unetFused.ReparamFused);
            Assert.True(unetFused.ConvBnFused);

            // 重參數化後釋放了 1×1 與 BN 分支，部署參數量應低於訓練期多分支參數量
            Assert.True(repFused.ParamCount < repUnfused.ParamCount,
                $"融合後參數量 ({repFused.ParamCount}) 應小於未融合多分支參數量 ({repUnfused.ParamCount})");
            double speedup = repUnfused.MedianMs / Math.Max(repFused.MedianMs, 1e-6);

            _output.WriteLine($"[純 CPU 速度對照 {size}×{size}]");
            _output.WriteLine($"  RepVGG 未融合三分支 : 中位數 {repUnfused.MedianMs:F2} ms | P90 {repUnfused.P90Ms:F2} ms | {repUnfused.Fps:F2} FPS | 參數 {repUnfused.ParamCount:N0}");
            _output.WriteLine($"  RepVGG 重參數化融合 : 中位數 {repFused.MedianMs:F2} ms | P90 {repFused.P90Ms:F2} ms | {repFused.Fps:F2} FPS | 參數 {repFused.ParamCount:N0} | 加速比 {speedup:F2}x");
            _output.WriteLine($"  標準 UNet (Conv+BN) : 中位數 {unetFused.MedianMs:F2} ms | P90 {unetFused.P90Ms:F2} ms | {unetFused.Fps:F2} FPS | 參數 {unetFused.ParamCount:N0}");
            _output.WriteLine($"  摘要：{repFused.SummaryText.Replace("\n", " / ")}");

            Assert.Contains("可重參數化 RepVGG", repFused.SummaryText);
            Assert.Contains("重參數化單卷積融合", repFused.SummaryText);
            Assert.True(repFused.MedianMs < repUnfused.MedianMs,
                $"{size}×{size} 重參數化後 ({repFused.MedianMs:F2} ms) 應快於未融合三分支 ({repUnfused.MedianMs:F2} ms)");
        }
    }

    [Fact]
    public void RepVgg_VsStandardUNet_TrainingAccuracy_Reload_Resume_AndDefaultBackbone()
    {
        // 1. 驗證預設骨幹與舊版 JSON 向後相容
        var defaultCfg = new SegmentationTrainConfig();
        Assert.Equal(SegmentationBackbone.StandardUNet, defaultCfg.Backbone);
        var deserializedLegacy = JsonSerializer.Deserialize<SegmentationTrainConfig>("{\"Epochs\":5}");
        Assert.NotNull(deserializedLegacy);
        Assert.Equal(SegmentationBackbone.StandardUNet, deserializedLegacy!.Backbone);
        var legacyMeta = JsonSerializer.Deserialize<ModelMetaDocument>("{\"Architecture\":\"SmallDefect\"}");
        Assert.NotNull(legacyMeta);
        Assert.Equal("unet", legacyMeta!.Backbone);

        var trainSet = BuildTrainSet();
        var valSet = BuildValidationSet();

        // 2. 同資料集、同隨機種子（2026）比較 StandardUNet 與 RepVgg
        using var tmpUnet = new TempWorkspace();
        var (projUnet, nodeUnet) = CreateSegProject(tmpUnet, "cmp_unet");
        var swUnet = Stopwatch.StartNew();
        var resUnet = tmpUnet.Session.Training.Train(
            projUnet, nodeUnet,
            MakeCpuTrainConfig(SegmentationBackbone.StandardUNet, epochs: 16, seed: 2026),
            trainSet,
            validationSamples: valSet);
        swUnet.Stop();
        Assert.True(resUnet.Success, resUnet.Message);
        var metricsUnet = EvaluateValidation(tmpUnet.Session.Training, projUnet, nodeUnet, valSet, "unet");

        using var tmpRep = new TempWorkspace();
        var (projRep, nodeRep) = CreateSegProject(tmpRep, "cmp_repvgg");
        var swRep = Stopwatch.StartNew();
        var resRep = tmpRep.Session.Training.Train(
            projRep, nodeRep,
            MakeCpuTrainConfig(SegmentationBackbone.RepVgg, epochs: 16, seed: 2026),
            trainSet,
            validationSamples: valSet);
        swRep.Stop();
        Assert.True(resRep.Success, resRep.Message);
        var metricsRep = EvaluateValidation(tmpRep.Session.Training, projRep, nodeRep, valSet, "rep");

        _output.WriteLine($"[訓練與驗證精度對照 (Seed=2026, Epochs=16, CPU FP32)]");
        _output.WriteLine($"  標準 UNet : 像素 F1={metricsUnet.PixelF1:P2} | IoU={metricsUnet.PixelIoU:P2} | 圖級 F1={metricsUnet.ImageF1:P2} | 訓練耗時={swUnet.Elapsed.TotalSeconds:F2}s");
        _output.WriteLine($"  RepVGG    : 像素 F1={metricsRep.PixelF1:P2} | IoU={metricsRep.PixelIoU:P2} | 圖級 F1={metricsRep.ImageF1:P2} | 訓練耗時={swRep.Elapsed.TotalSeconds:F2}s");

        Assert.True(metricsUnet.PixelF1 > 0.5, $"標準 UNet 驗證像素 F1 過低：{metricsUnet.PixelF1:P2}");
        Assert.True(metricsRep.PixelF1 > 0.5, $"RepVGG 驗證像素 F1 過低：{metricsRep.PixelF1:P2}");

        // 3. 驗證 RepVGG 存檔重載推論完全一致
        var inferCfg = MakeCpuInferConfig();
        var beforeReload = InferDefectProb(
            tmpRep.Session.Training, projRep, nodeRep, "reload_before",
            valSet[0].Image, valSet[0].Width, valSet[0].Height, valSet[0].Channels, inferCfg);

        var freshSvc = new SegmentationTrainingService();
        using (new ReparamSwitch(disableReparam: true))
        {
            _ = InferDefectProb(
                freshSvc, projRep, nodeRep, "reload_evict",
                valSet[0].Image, valSet[0].Width, valSet[0].Height, valSet[0].Channels, inferCfg);
        }
        var afterReload = InferDefectProb(
            freshSvc, projRep, nodeRep, "reload_after",
            valSet[0].Image, valSet[0].Width, valSet[0].Height, valSet[0].Channels, inferCfg);

        double reloadMaxDiff = 0.0;
        for (int i = 0; i < beforeReload.Length; i++)
            reloadMaxDiff = Math.Max(reloadMaxDiff, Math.Abs(beforeReload[i] - afterReload[i]));
        _output.WriteLine($"[存檔重載驗證] RepVGG 重載後推論最大誤差 = {reloadMaxDiff:E4}");
        Assert.True(reloadMaxDiff < 1e-6, $"RepVGG 存檔重載後推論不一致：{reloadMaxDiff:E4}");

        // 4. 驗證 RepVGG 斷點續訓可正常接續（再加 2 輪 -> 共 10 輪）
        var resumeCfg = MakeCpuTrainConfig(SegmentationBackbone.RepVgg, epochs: 16, seed: 2026);
        resumeCfg.TrainMode = TrainMode.Resume;
        resumeCfg.ExtraEpochs = 2;
        var resumeRes = tmpRep.Session.Training.Train(
            projRep, nodeRep, resumeCfg, trainSet, validationSamples: valSet);
        Assert.True(resumeRes.Success, resumeRes.Message);

        var metaAfterResume = tmpRep.Session.Training.TryLoadMeta(projRep.RootPath, nodeRep);
        Assert.NotNull(metaAfterResume);
        Assert.Equal("repvgg", metaAfterResume!.Backbone);
        Assert.Equal(18, metaAfterResume.EpochsFinished);

        var metricsAfterResume = EvaluateValidation(tmpRep.Session.Training, projRep, nodeRep, valSet, "resume");
        _output.WriteLine($"[斷點續訓驗證] RepVGG 續訓至 {metaAfterResume.EpochsFinished} 輪：像素 F1={metricsAfterResume.PixelF1:P2} | IoU={metricsAfterResume.PixelIoU:P2} | 圖級 F1={metricsAfterResume.ImageF1:P2}");
        Assert.True(metricsAfterResume.PixelF1 > 0.5, $"RepVGG 續訓後驗證像素 F1 異常：{metricsAfterResume.PixelF1:P2}");
    }
}
