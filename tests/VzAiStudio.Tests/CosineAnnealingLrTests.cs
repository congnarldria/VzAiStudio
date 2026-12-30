using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>
/// 驗證 Cosine Annealing 學習率排程（含線性暖身、最低學習率比例、固定學習率、純 CPU 端到端訓練、存檔重載與斷點續訓）。
/// </summary>
[Collection("NativeSeed")]
public sealed class CosineAnnealingLrTests
{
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

    private static List<SegmentationTrainSample> BuildSyntheticSamples(int count, int w, int h)
    {
        var list = new List<SegmentationTrainSample>(count);
        for (int i = 0; i < count; i++)
        {
            var img = new byte[w * h * 3];
            var lbl = new ushort[w * h];
            var foc = new byte[w * h];
            var ign = new byte[w * h];
            Array.Fill(foc, (byte)1);

            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int p = (y * w + x) * 3;
                    byte bg = (byte)(30 + ((x + y + i * 5) % 12));
                    img[p] = bg;
                    img[p + 1] = bg;
                    img[p + 2] = bg;

                    if (x >= w / 3 && x < w * 2 / 3 && y >= h / 3 && y < h * 2 / 3)
                    {
                        img[p] = 240;
                        img[p + 1] = 225;
                        img[p + 2] = 215;
                        lbl[y * w + x] = 1;
                    }
                }
            }

            list.Add(new SegmentationTrainSample
            {
                ImageId = $"lr_syn_{i}",
                Width = w,
                Height = h,
                Channels = 3,
                Image = img,
                Label = lbl,
                Focus = foc,
                Ignore = ign
            });
        }
        return list;
    }

    [Fact]
    public void CosineAnnealingSchedule_FollowsWarmupCosineDecayAndMinLrClamp()
    {
        const double baseLr = 0.01;
        const double minRatio = 0.01;
        const double expectedMinLr = baseLr * minRatio;

        // 1. 無暖身（warmup = 0）：第 1 輪為 baseLr，後續嚴格餘弦遞減，最後一輪到達 minLr，超過總輪數維持 minLr。
        var noWarmup = Enumerable.Range(1, 10)
            .Select(ep => LrScheduleHelper.ComputeEpochLearningRate(ep, 10, baseLr, LrScheduleMode.CosineAnnealing, 0, minRatio))
            .ToArray();
        Assert.Equal(baseLr, noWarmup[0], 12);
        Assert.Equal(expectedMinLr, noWarmup[^1], 12);
        for (int i = 1; i < noWarmup.Length; i++)
            Assert.True(noWarmup[i] < noWarmup[i - 1], $"第 {i + 1} 輪學習率應嚴格小於前一輪");
        double beyond = LrScheduleHelper.ComputeEpochLearningRate(15, 10, baseLr, LrScheduleMode.CosineAnnealing, 0, minRatio);
        Assert.Equal(expectedMinLr, beyond, 12);

        // 2. 含線性暖身（warmup = 3, total = 10）：第 1..3 輪嚴格上升，第 4 輪達峰值 baseLr，第 5..10 輪嚴格餘弦下降至 minLr。
        var withWarmup = Enumerable.Range(1, 10)
            .Select(ep => LrScheduleHelper.ComputeEpochLearningRate(ep, 10, baseLr, LrScheduleMode.CosineAnnealing, 3, minRatio))
            .ToArray();
        Assert.True(withWarmup[0] > expectedMinLr && withWarmup[0] < baseLr);
        Assert.True(withWarmup[1] > withWarmup[0]);
        Assert.True(withWarmup[2] > withWarmup[1]);
        Assert.Equal(baseLr, withWarmup[3], 12);
        for (int i = 4; i < withWarmup.Length; i++)
            Assert.True(withWarmup[i] < withWarmup[i - 1], $"暖身後第 {i + 1} 輪應嚴格遞減");
        Assert.Equal(expectedMinLr, withWarmup[^1], 12);

        // 3. warmupEpochs 超過總輪數時自動夾限，不產生 NaN 或溢位。
        double clampedPeak = LrScheduleHelper.ComputeEpochLearningRate(4, 4, baseLr, LrScheduleMode.CosineAnnealing, 99, minRatio);
        Assert.True(double.IsFinite(clampedPeak));
        Assert.Equal(baseLr, clampedPeak, 12);

        // 4. Constant 模式全程固定於 baseLr。
        for (int ep = 1; ep <= 10; ep++)
        {
            double lr = LrScheduleHelper.ComputeEpochLearningRate(ep, 10, baseLr, LrScheduleMode.Constant, 3, minRatio);
            Assert.Equal(baseLr, lr, 12);
        }
    }

    [Fact]
    public void NativeCpu_CosineAnnealing_RecordsExpectedLrCurve_AndSupportsResumeAndReload()
    {
        var native = new NativeSegmentationBridge();
        var probe = native.Probe();
        if (!probe.HasLibTorch)
            return;

        using var tmp = new TempWorkspace();
        var (project, nodeId) = CreateSegProject(tmp, "cosine_cpu_e2e");
        var svc = new SegmentationTrainingService(native);
        var samples = BuildSyntheticSamples(2, 64, 64);

        const double baseLr = 0.01;
        const int totalEpochs = 6;
        const int warmupEpochs = 2;
        const double minLrRatio = 0.05;

        // 階段一：設定總輪數 6，於第 3 輪完成後中斷，模擬斷點續訓。
        int stoppedAfterEpoch = 0;
        var trainCfg = new SegmentationTrainConfig
        {
            DeviceMode = ComputeDeviceMode.Cpu,
            Backbone = SegmentationBackbone.RepVggNarrow,
            Epochs = totalEpochs,
            BatchSize = 2,
            CustomInputWidth = 64,
            CustomInputHeight = 64,
            Seed = 1234,
            LearningRate = baseLr,
            LrScheduleMode = LrScheduleMode.CosineAnnealing,
            WarmupEpochs = warmupEpochs,
            MinLrRatio = minLrRatio,
            UseEma = false
        };

        var part1 = svc.Train(
            project,
            nodeId,
            trainCfg,
            samples,
            shouldStop: () => stoppedAfterEpoch >= 3,
            progress: (ep, _, _, _, _, _) => stoppedAfterEpoch = ep);

        Assert.True(part1.Success, part1.Message);
        var curvesPart1 = svc.LoadCurvesOrDefault(project.RootPath, nodeId);
        Assert.Equal(3, curvesPart1.Points.Count);
        for (int i = 0; i < curvesPart1.Points.Count; i++)
        {
            var pt = curvesPart1.Points[i];
            Assert.True(pt.LearningRate.HasValue, "每輪曲線應記錄實際套用的學習率");
            double expected = LrScheduleHelper.ComputeEpochLearningRate(
                pt.Epoch, totalEpochs, baseLr, LrScheduleMode.CosineAnnealing, warmupEpochs, minLrRatio);
            Assert.Equal(expected, pt.LearningRate!.Value, 6);
        }

        // 驗證模型中繼資料已寫入學習率排程設定
        var meta1 = svc.TryLoadMeta(project.RootPath, nodeId);
        Assert.NotNull(meta1);
        Assert.Equal("cosine_annealing", meta1!.LrScheduleMode);
        Assert.Equal(warmupEpochs, meta1.WarmupEpochs);
        Assert.Equal(minLrRatio, meta1.MinLrRatio, 9);
        Assert.Equal(baseLr, meta1.LearningRate, 9);

        // 階段二：斷點續訓剩下 3 輪（epoch 4..6），應無縫延續原本 6 輪的 Cosine 曲線。
        var resumeCfg = new SegmentationTrainConfig
        {
            DeviceMode = ComputeDeviceMode.Cpu,
            Backbone = SegmentationBackbone.RepVggNarrow,
            TrainMode = TrainMode.Resume,
            Epochs = totalEpochs,
            ExtraEpochs = 3,
            BatchSize = 2,
            CustomInputWidth = 64,
            CustomInputHeight = 64,
            Seed = 1234,
            LearningRate = baseLr,
            LrScheduleMode = LrScheduleMode.CosineAnnealing,
            WarmupEpochs = warmupEpochs,
            MinLrRatio = minLrRatio,
            UseEma = false
        };

        var part2 = svc.Train(project, nodeId, resumeCfg, samples);
        Assert.True(part2.Success, part2.Message);

        var curvesFull = svc.LoadCurvesOrDefault(project.RootPath, nodeId);
        Assert.Equal(6, curvesFull.Points.Count);
        for (int i = 0; i < curvesFull.Points.Count; i++)
        {
            var pt = curvesFull.Points[i];
            Assert.Equal(i + 1, pt.Epoch);
            Assert.True(pt.LearningRate.HasValue);
            double expected = LrScheduleHelper.ComputeEpochLearningRate(
                pt.Epoch, totalEpochs, baseLr, LrScheduleMode.CosineAnnealing, warmupEpochs, minLrRatio);
            Assert.Equal(expected, pt.LearningRate!.Value, 6);
        }
        // 驗證暖身後確實呈現嚴格下降至最低學習率
        Assert.True(curvesFull.Points[0].LearningRate < curvesFull.Points[1].LearningRate);
        Assert.True(curvesFull.Points[1].LearningRate < curvesFull.Points[2].LearningRate);
        Assert.True(curvesFull.Points[2].LearningRate > curvesFull.Points[3].LearningRate);
        Assert.True(curvesFull.Points[3].LearningRate > curvesFull.Points[4].LearningRate);
        Assert.True(curvesFull.Points[4].LearningRate > curvesFull.Points[5].LearningRate);
        Assert.Equal(baseLr * minLrRatio, curvesFull.Points[5].LearningRate!.Value, 6);

        // 驗證存檔重載與純 CPU 推論正常
        var inferCfg = new SegmentationInferConfig
        {
            DeviceMode = ComputeDeviceMode.Cpu,
            PrecisionMode = InferencePrecisionMode.Fp32
        };
        var inferRes = svc.InferImage(project, nodeId, samples[0].ImageId, samples[0].Image, 64, 64, 3, inferCfg, resumeCfg);
        Assert.True(inferRes.Success, inferRes.Message);
    }

    [Fact]
    public void NativeCpu_ConstantLrMode_KeepsFixedLearningRate_AndBackwardCompatibleMeta()
    {
        // 1. 驗證舊模型 JSON 缺少學習率排程欄位時向下相容
        const string legacyJson = """
            {
              "format": "vzmodel",
              "formatVersion": 1,
              "nodeId": "seg_legacy",
              "architecture": "SmallDefect",
              "backbone": "unet",
              "numClasses": 2,
              "inputWidth": 64,
              "inputHeight": 64
            }
            """;
        var legacyMeta = JsonSerializer.Deserialize<ModelMetaDocument>(
            legacyJson,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(legacyMeta);
        Assert.Equal("cosine_annealing", legacyMeta!.LrScheduleMode);
        Assert.Equal(0, legacyMeta.WarmupEpochs);
        Assert.Equal(0.05, legacyMeta.MinLrRatio, 9);
        Assert.Equal(0.001, legacyMeta.LearningRate, 9);

        // 2. 驗證 Constant 模式於純 CPU 訓練全程維持固定學習率
        var native = new NativeSegmentationBridge();
        var probe = native.Probe();
        if (!probe.HasLibTorch)
            return;

        using var tmp = new TempWorkspace();
        var (project, nodeId) = CreateSegProject(tmp, "constant_lr_cpu");
        var svc = new SegmentationTrainingService(native);
        var samples = BuildSyntheticSamples(2, 64, 64);

        const double fixedLr = 0.0025;
        var trainCfg = new SegmentationTrainConfig
        {
            DeviceMode = ComputeDeviceMode.Cpu,
            Backbone = SegmentationBackbone.StandardUNet,
            Epochs = 4,
            BatchSize = 2,
            CustomInputWidth = 64,
            CustomInputHeight = 64,
            Seed = 42,
            LearningRate = fixedLr,
            LrScheduleMode = LrScheduleMode.Constant,
            WarmupEpochs = 2,
            MinLrRatio = 0.01,
            UseEma = false
        };

        var res = svc.Train(project, nodeId, trainCfg, samples);
        Assert.True(res.Success, res.Message);

        var curves = svc.LoadCurvesOrDefault(project.RootPath, nodeId);
        Assert.Equal(4, curves.Points.Count);
        foreach (var pt in curves.Points)
        {
            Assert.True(pt.LearningRate.HasValue);
            Assert.Equal(fixedLr, pt.LearningRate!.Value, 9);
        }

        var meta = svc.TryLoadMeta(project.RootPath, nodeId);
        Assert.NotNull(meta);
        Assert.Equal("constant", meta!.LrScheduleMode);
    }
}
