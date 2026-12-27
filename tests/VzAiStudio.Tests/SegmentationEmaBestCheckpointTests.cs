using System.Text.Json;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// P0-5 監督分割 EMA 權重平滑與驗證集最佳檢查點回歸測試（全程 CPU-only、小圖少輪數）。
/// 覆蓋：同種子可重現性、最佳驗證損失不差於最後一輪、中斷續訓保留 EMA 與不覆蓋較佳檢查點、無驗證集／關 EMA 與舊 JSON 相容。
/// </summary>
[Collection("NativeSeed")]
public sealed class SegmentationEmaBestCheckpointTests
{
    private const int W = 32;
    private const int H = 32;

    private static byte[] MakeImage(int seed, bool defect, bool inverted = false)
    {
        var rng = new Random(seed);
        var rgb = new byte[W * H * 3];
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                int p = (y * W + x) * 3;
                int b = 95 + rng.Next(-6, 7);
                bool d = defect && x >= 11 && x < 21 && y >= 11 && y < 21;
                if (inverted) d = !d;
                rgb[p] = (byte)(d ? 210 : b);
                rgb[p + 1] = (byte)(d ? 65 : b);
                rgb[p + 2] = (byte)(d ? 35 : b + 4);
            }
        }
        return rgb;
    }

    private static SegmentationTrainSample MakeSample(string id, int seed, bool defect, bool invertedLabel = false)
    {
        var label = new ushort[W * H];
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                bool d = defect && x >= 11 && x < 21 && y >= 11 && y < 21;
                if (invertedLabel) d = !d;
                if (d) label[y * W + x] = 1;
            }
        }
        return new SegmentationTrainSample
        {
            ImageId = id,
            Width = W,
            Height = H,
            Channels = 3,
            Image = MakeImage(seed, defect),
            Label = label,
            Focus = new byte[W * H],
            Ignore = new byte[W * H]
        };
    }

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

    private static SegmentationTrainConfig MakeCpuConfig(int epochs, int seed, bool useEma = true, double emaDecay = 0.99, bool keepBest = true)
    {
        return new SegmentationTrainConfig
        {
            Architecture = SegmentationArchitecture.SmallDefect,
            ChannelMode = ChannelMode.Color,
            Epochs = epochs,
            BatchSize = 2,
            Seed = seed,
            PrecisionMode = PrecisionLevelMode.Manual,
            CustomInputWidth = W,
            CustomInputHeight = H,
            DeviceMode = ComputeDeviceMode.Cpu,
            CpuThreads = 2,
            UseEma = useEma,
            EmaDecay = emaDecay,
            KeepBestValidationCheckpoint = keepBest
        };
    }

    private static float[] InferProbe(SegmentationTrainingService svc, OpenProjectState project, string nodeId, byte[] rgb, string imageId = "probe")
    {
        var infer = svc.InferImage(project, nodeId, imageId, rgb, W, H, 3, new SegmentationInferConfig
        {
            DeviceMode = ComputeDeviceMode.Cpu,
            CpuThreads = 2,
            InferMode = InferMode.FastStart
        }, writeProbCache: false);
        Assert.True(infer.Success, infer.Message);
        var map = svc.TryLoadPrediction(project.RootPath, nodeId, imageId);
        Assert.NotNull(map);
        return map!.Scores.ToArray();
    }

    [Fact]
    public void EmaAndBestCheckpoint_SameSeed_IsDeterministic_CpuOnly()
    {
        var svc = new SegmentationTrainingService();
        if (!svc.Native.Probe().HasLibTorch) return;

        (TrainingCurveDocument Curves, ModelMetaDocument Meta, float[] Scores) RunOnce()
        {
            using var tmp = new TempWorkspace();
            var (project, nodeId) = CreateSegProject(tmp, "EMA同種子");
            var trainSamples = new List<SegmentationTrainSample>
            {
                MakeSample("tr_ng1", 10, true),
                MakeSample("tr_ng2", 11, true),
                MakeSample("tr_ok1", 12, false),
                MakeSample("tr_ok2", 13, false)
            };
            var valSamples = new List<SegmentationTrainSample>
            {
                MakeSample("val_ng1", 20, true),
                MakeSample("val_ok1", 21, false)
            };
            var res = svc.Train(project, nodeId, MakeCpuConfig(epochs: 5, seed: 4321, useEma: true, emaDecay: 0.99, keepBest: true), trainSamples, validationSamples: valSamples);
            Assert.True(res.Success, res.Message);
            var curves = svc.LoadCurvesOrDefault(project.RootPath, nodeId);
            var meta = svc.TryLoadMeta(project.RootPath, nodeId);
            Assert.NotNull(meta);
            var scores = InferProbe(svc, project, nodeId, MakeImage(99, true));
            return (curves, meta!, scores);
        }

        var a = RunOnce();
        var b = RunOnce();

        Assert.Equal(5, a.Curves.Points.Count);
        Assert.Equal(a.Curves.Points.Count, b.Curves.Points.Count);
        for (int i = 0; i < a.Curves.Points.Count; i++)
        {
            Assert.True(Math.Abs(a.Curves.Points[i].Loss - b.Curves.Points[i].Loss) <= 1e-6,
                $"第 {i + 1} 輪訓練 loss 不一致：{a.Curves.Points[i].Loss:R} vs {b.Curves.Points[i].Loss:R}");
            Assert.True(a.Curves.Points[i].ValLoss.HasValue && b.Curves.Points[i].ValLoss.HasValue);
            Assert.True(Math.Abs(a.Curves.Points[i].ValLoss!.Value - b.Curves.Points[i].ValLoss!.Value) <= 1e-6,
                $"第 {i + 1} 輪驗證 loss 不一致：{a.Curves.Points[i].ValLoss:R} vs {b.Curves.Points[i].ValLoss:R}");
        }

        Assert.Equal(a.Meta.BestEpoch, b.Meta.BestEpoch);
        Assert.Equal(a.Meta.BestWeightSource, b.Meta.BestWeightSource);
        Assert.True(Math.Abs(a.Meta.BestValLoss!.Value - b.Meta.BestValLoss!.Value) <= 1e-6);
        Assert.Equal(a.Scores.Length, b.Scores.Length);
        for (int i = 0; i < a.Scores.Length; i++)
            Assert.True(Math.Abs(a.Scores[i] - b.Scores[i]) <= 1e-5);
    }

    [Fact]
    public void BestValidationCheckpoint_HasValLossLessOrEqualLastEpoch_AndRecordsMeta_CpuOnly()
    {
        var svc = new SegmentationTrainingService();
        if (!svc.Native.Probe().HasLibTorch) return;

        using var tmp = new TempWorkspace();
        var (project, nodeId) = CreateSegProject(tmp, "最佳驗證檢查點");
        var trainSamples = new List<SegmentationTrainSample>
        {
            MakeSample("tr_ng1", 1, true),
            MakeSample("tr_ng2", 2, true),
            MakeSample("tr_ok1", 3, false),
            MakeSample("tr_ok2", 4, false)
        };
        var valSamples = new List<SegmentationTrainSample>
        {
            MakeSample("val_ng1", 5, true),
            MakeSample("val_ok1", 6, false)
        };

        var res = svc.Train(project, nodeId, MakeCpuConfig(epochs: 6, seed: 777, useEma: true, emaDecay: 0.995, keepBest: true), trainSamples, validationSamples: valSamples);
        Assert.True(res.Success, res.Message);

        var meta = svc.TryLoadMeta(project.RootPath, nodeId);
        var curves = svc.LoadCurvesOrDefault(project.RootPath, nodeId);
        Assert.NotNull(meta);
        Assert.Equal(6, curves.Points.Count);
        Assert.All(curves.Points, p =>
        {
            Assert.True(p.ValLoss.HasValue && double.IsFinite(p.ValLoss.Value));
            Assert.True(p.ValDice.HasValue && p.ValDice.Value >= 0.0 && p.ValDice.Value <= 1.0);
        });

        double minValLoss = curves.Points.Min(p => p.ValLoss!.Value);
        double lastValLoss = curves.Points[^1].ValLoss!.Value;
        Assert.True(meta!.UseEma);
        Assert.True(meta.KeepBestValidationCheckpoint);
        Assert.InRange(meta.BestEpoch, 1, 6);
        Assert.True(meta.BestValLoss.HasValue);
        Assert.True(meta.BestValDice.HasValue);
        Assert.True(meta.BestWeightSource is "ema" or "raw", $"非預期來源：{meta.BestWeightSource}");
        Assert.Equal(2, meta.ValidationSampleCount);
        Assert.True(meta.BestValLoss!.Value <= lastValLoss + 1e-9,
            $"最佳驗證損失 {meta.BestValLoss.Value:R} 應 <= 最後一輪 {lastValLoss:R}");
        Assert.True(Math.Abs(meta.BestValLoss.Value - minValLoss) <= 1e-6,
            $"最佳驗證損失 {meta.BestValLoss.Value:R} 應等於歷輪最低 {minValLoss:R}");

        var nodeDir = SegmentationTrainingService.NodeDir(project.RootPath, nodeId);
        Assert.True(File.Exists(Path.Combine(nodeDir, StudioFormat.ModelWeightsFileName)));
        Assert.True(File.Exists(Path.Combine(nodeDir, StudioFormat.ModelEmaWeightsFileName)));
        Assert.True(File.Exists(Path.Combine(nodeDir, StudioFormat.ModelBestWeightsFileName)));
        Assert.True(File.Exists(Path.Combine(nodeDir, StudioFormat.ModelLastWeightsFileName)));

        var scores = InferProbe(svc, project, nodeId, MakeImage(77, true));
        Assert.Equal(2 * W * H, scores.Length);
    }

    [Fact]
    public void Resume_PreservesEmaState_AndDoesNotOverwriteBetterBestCheckpoint_CpuOnly()
    {
        var svc = new SegmentationTrainingService();
        if (!svc.Native.Probe().HasLibTorch) return;

        using var tmp = new TempWorkspace();
        var (project, nodeId) = CreateSegProject(tmp, "續訓EMA與最佳保留");
        var trainSamples = new List<SegmentationTrainSample>
        {
            MakeSample("tr_ng1", 31, true),
            MakeSample("tr_ng2", 32, true),
            MakeSample("tr_ok1", 33, false),
            MakeSample("tr_ok2", 34, false)
        };
        var goodVal = new List<SegmentationTrainSample>
        {
            MakeSample("val_ng1", 41, true),
            MakeSample("val_ok1", 42, false)
        };

        // 第一階段：訓練 4 輪並建立 EMA 與最佳驗證檢查點
        var cfg1 = MakeCpuConfig(epochs: 4, seed: 2026, useEma: true, emaDecay: 0.99, keepBest: true);
        var r1 = svc.Train(project, nodeId, cfg1, trainSamples, validationSamples: goodVal);
        Assert.True(r1.Success, r1.Message);
        Assert.True(svc.CanResume(project.RootPath, nodeId));

        var meta1 = svc.TryLoadMeta(project.RootPath, nodeId)!;
        var resume1 = svc.TryLoadResumeMeta(project.RootPath, nodeId)!;
        Assert.True(resume1.EmaSteps > 0);
        Assert.True(meta1.BestValLoss.HasValue);
        var probeRgb = MakeImage(88, true);
        var scoresBeforeResume = InferProbe(svc, project, nodeId, probeRgb, "probe1");

        // 第二階段：續訓 2 輪，但故意用「標籤反轉」驗證集讓新輪次驗證損失遠大於先前最佳，
        // 確認續訓載入 EMA 步數繼續累積，且不會用較差的新輪次覆蓋掉先前的最佳權重。
        var degradedVal = new List<SegmentationTrainSample>
        {
            MakeSample("val_bad1", 41, true, invertedLabel: true),
            MakeSample("val_bad2", 42, false, invertedLabel: true)
        };
        var cfg2 = MakeCpuConfig(epochs: 4, seed: 2026, useEma: true, emaDecay: 0.99, keepBest: true);
        cfg2.TrainMode = TrainMode.Resume;
        cfg2.ExtraEpochs = 2;
        var r2 = svc.Train(project, nodeId, cfg2, trainSamples, validationSamples: degradedVal);
        Assert.True(r2.Success, r2.Message);

        var meta2 = svc.TryLoadMeta(project.RootPath, nodeId)!;
        var resume2 = svc.TryLoadResumeMeta(project.RootPath, nodeId)!;
        Assert.Equal(6, meta2.EpochsFinished);
        Assert.True(resume2.EmaSteps > resume1.EmaSteps, $"續訓後 EMA 步數應持續增加：{resume1.EmaSteps} -> {resume2.EmaSteps}");
        Assert.Equal(meta1.BestEpoch, meta2.BestEpoch);
        Assert.True(Math.Abs(meta2.BestValLoss!.Value - meta1.BestValLoss!.Value) <= 1e-6,
            $"新輪次未超越時應保留先前最佳驗證損失：{meta1.BestValLoss.Value:R} vs {meta2.BestValLoss.Value:R}");

        var scoresAfterResume = InferProbe(svc, project, nodeId, probeRgb, "probe2");
        for (int i = 0; i < scoresBeforeResume.Length; i++)
            Assert.True(Math.Abs(scoresBeforeResume[i] - scoresAfterResume[i]) <= 1e-5,
                "續訓未超越先前最佳時，最終輸出模型權重不得退化覆蓋。");
    }

    [Fact]
    public void EmptyValidationSet_AndDisabledEma_TrainCleanly_CpuOnly()
    {
        var svc = new SegmentationTrainingService();
        if (!svc.Native.Probe().HasLibTorch) return;

        var trainSamples = new List<SegmentationTrainSample>
        {
            MakeSample("tr_ng1", 51, true),
            MakeSample("tr_ok1", 52, false)
        };

        // 情境 A：無驗證集 + 關閉 EMA
        using (var tmp = new TempWorkspace())
        {
            var (project, nodeId) = CreateSegProject(tmp, "無驗證集關EMA");
            var res = svc.Train(project, nodeId, MakeCpuConfig(epochs: 3, seed: 101, useEma: false, keepBest: true), trainSamples, validationSamples: null);
            Assert.True(res.Success, res.Message);
            var meta = svc.TryLoadMeta(project.RootPath, nodeId)!;
            Assert.False(meta.UseEma);
            Assert.Null(meta.BestValLoss);
            Assert.Equal("raw", meta.BestWeightSource);
            Assert.Equal(3, meta.BestEpoch);
            Assert.Equal(0, meta.ValidationSampleCount);
            Assert.Equal(2 * W * H, InferProbe(svc, project, nodeId, MakeImage(55, true)).Length);
        }

        // 情境 B：無驗證集 + 開啟 EMA（自動退回最後一輪 EMA 權重）
        using (var tmp = new TempWorkspace())
        {
            var (project, nodeId) = CreateSegProject(tmp, "無驗證集開EMA");
            var res = svc.Train(project, nodeId, MakeCpuConfig(epochs: 3, seed: 101, useEma: true, keepBest: true), trainSamples, validationSamples: []);
            Assert.True(res.Success, res.Message);
            var meta = svc.TryLoadMeta(project.RootPath, nodeId)!;
            Assert.True(meta.UseEma);
            Assert.Null(meta.BestValLoss);
            Assert.Equal("ema", meta.BestWeightSource);
            Assert.Equal(3, meta.BestEpoch);
            Assert.Equal(2 * W * H, InferProbe(svc, project, nodeId, MakeImage(55, true)).Length);
        }
    }

    [Fact]
    public void LegacyJson_WithoutEmaFields_DeserializesSafely_AndClampsDecay()
    {
        const string oldTrainJson = """{"Epochs":15,"BatchSize":4,"Seed":7}""";
        var cfg = JsonSerializer.Deserialize<SegmentationTrainConfig>(oldTrainJson);
        Assert.NotNull(cfg);
        Assert.True(cfg!.UseEma);
        Assert.Equal(0.995, cfg.EmaDecay, 6);
        Assert.True(cfg.KeepBestValidationCheckpoint);

        cfg.EmaDecay = double.NaN;
        cfg.Clamp();
        Assert.Equal(0.995, cfg.EmaDecay, 6);

        cfg.EmaDecay = 1.5;
        cfg.Clamp();
        Assert.Equal(0.9999, cfg.EmaDecay, 6);

        cfg.EmaDecay = 0.1;
        cfg.Clamp();
        Assert.Equal(0.5, cfg.EmaDecay, 6);

        const string oldMetaJson = """{"NodeId":"seg1","Architecture":"SmallDefect","NumClasses":2,"EpochsFinished":10}""";
        var meta = JsonSerializer.Deserialize<ModelMetaDocument>(oldMetaJson);
        Assert.NotNull(meta);
        Assert.Null(meta!.BestValLoss);
        Assert.Equal(0, meta.BestEpoch);
        Assert.Equal("", meta.BestWeightSource);
    }
}