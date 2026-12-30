using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>像素指標、空白劃分與訓練後評估報告的回歸測試。</summary>
public sealed class SegmentationPixelMetricAndSplitTests
{
    [Fact]
    public void PixelMetrics_NoForeground_AllForeground_PartialOverlap()
    {
        var noneGt = new ushort[16];
        var nonePred = new ushort[16];
        var noFg = PixelMetricCalculator.ComputeMasks(noneGt, nonePred);
        Assert.False(noFg.RecallAvailable);
        Assert.False(noFg.PrecisionAvailable);
        Assert.Contains("無法計算", "無法計算：" + noFg.RecallUnavailableReason);
        Assert.Contains("沒有前景", noFg.RecallUnavailableReason);
        Assert.Contains("沒有預測", noFg.PrecisionUnavailableReason);

        var all = Enumerable.Repeat((ushort)1, 16).ToArray();
        var allHit = PixelMetricCalculator.ComputeMasks(all, all);
        Assert.True(allHit.PrecisionAvailable);
        Assert.True(allHit.RecallAvailable);
        Assert.Equal(1, allHit.Precision, 6);
        Assert.Equal(1, allHit.Recall, 6);

        var gt = new ushort[16];
        var pred = new ushort[16];
        for (int i = 0; i < 8; i++) gt[i] = 1;
        for (int i = 4; i < 12; i++) pred[i] = 1;
        var partial = PixelMetricCalculator.ComputeMasks(gt, pred);
        Assert.True(partial.PrecisionAvailable);
        Assert.True(partial.RecallAvailable);
        Assert.Equal(4.0 / 8.0, partial.Precision, 6);
        Assert.Equal(4.0 / 8.0, partial.Recall, 6);
        Assert.InRange(partial.Precision, 0.01, 0.99);
        Assert.InRange(partial.Recall, 0.01, 0.99);
    }

    [Fact]
    public void EnsureSplit_FillsEmptyRatioSplit_AndEvaluateReportsUnavailableWhenEmpty()
    {
        var ids = Enumerable.Range(1, 10).Select(i => "img" + i).ToList();
        var empty = new DatasetSplitDocument { NodeId = "n1", Mode = DatasetSplitMode.Ratio, TrainRatio = 0.8 };
        var filled = DatasetSplitService.EnsureSplit(empty, ids, "n1", 0.8);
        Assert.Equal(8, filled.TrainImageIds.Count);
        Assert.Equal(2, filled.TestImageIds.Count);
        Assert.Equal(8, filled.TrainCount);

        var kept = DatasetSplitService.EnsureSplit(filled, ids, "n1", 0.5);
        Assert.Equal(filled.TrainImageIds, kept.TrainImageIds);

        var report = SegmentationEvaluationEngine.Evaluate("n1", [], new Dictionary<byte, string> { [1] = "刮痕" });
        Assert.False(report.Aggregate.TrainPrecisionAvailable);
        Assert.False(report.Aggregate.TrainRecallAvailable);
        Assert.Contains("沒有影像", report.Aggregate.TrainPrecisionUnavailableReason);
        Assert.Empty(report.Aggregate.CorrectImageIds);
    }

    [Fact]
    public void Evaluate_NoForegroundLabels_DoesNotReportRecallOne()
    {
        var images = new List<EvaluationImageSample>
        {
            new()
            {
                ImageId = "ok1",
                FileName = "ok1.png",
                InTrainSet = true,
                InTestSet = true,
                Width = 4,
                Height = 4,
                GroundTruth = new ushort[16],
                Prediction = new ushort[16]
            }
        };
        var report = SegmentationEvaluationEngine.Evaluate("n1", images, new Dictionary<byte, string> { [1] = "缺陷" });
        Assert.Equal(0, report.MoreTable.Single(r => r.SplitName == "測試集").LabeledCount);
        Assert.False(report.MoreTable.Single(r => r.SplitName == "測試集").PixelRecallAvailable);
        Assert.False(report.MoreTable.Single(r => r.SplitName == "測試集").RegionRecallAvailable);
        Assert.NotEqual(1, report.Aggregate.TestRecall);
        Assert.False(report.Aggregate.TestRecallAvailable);
        Assert.Contains("沒有前景", report.Aggregate.TestRecallUnavailableReason);
        Assert.Equal(1, report.Aggregate.ImageCorrect);

        var detailed = SegmentationEvaluationEngine.EvaluateDetailed(
        [
            new EvaluationImageSample
            {
                ImageId = "ok1",
                Width = 4,
                Height = 4,
                GroundTruth = new ushort[16],
                Prediction = new ushort[16],
                Probability = new ProbabilityMap { Width = 4, Height = 4, NumClasses = 2, Scores = new float[32] }
            }
        ], new SegmentationInferConfig());
        Assert.True(detailed.HasData);
        Assert.False(detailed.PixelLevel.RecallAvailable);
        Assert.False(detailed.PixelLevel.DiceAvailable);
        Assert.False(detailed.ImageLevel.RecallAvailable);
        Assert.Equal(1, detailed.ImageLevel.TrueNegative);
    }

    [Fact]
    public void ApplySavedDevice_UsesStoredCpuPreference()
    {
        var previous = HardwareRuntime.Current;
        try
        {
            var saved = HardwareSettingsDocument.CreateDefault();
            saved.Train.DeviceMode = ComputeDeviceMode.Cpu;
            saved.Infer.DeviceMode = ComputeDeviceMode.Cpu;
            saved.Train.CpuThreads = 3;
            HardwareRuntime.Apply(saved);

            var train = new SegmentationTrainConfig();
            var infer = new SegmentationInferConfig();
            Assert.Equal(ComputeDeviceMode.Auto, train.DeviceMode);
            HardwareRuntime.ApplySavedDevice(train, infer);
            Assert.Equal(ComputeDeviceMode.Cpu, train.DeviceMode);
            Assert.Equal(ComputeDeviceMode.Cpu, infer.DeviceMode);
            Assert.Equal(3, train.CpuThreads);

            saved.Train.DeviceMode = ComputeDeviceMode.Auto;
            saved.Train.MaxGpuCount = 0;
            HardwareRuntime.ApplySavedDevice(train, infer, saved);
            Assert.Equal(ComputeDeviceMode.Cpu, train.DeviceMode);
        }
        finally
        {
            HardwareRuntime.Apply(previous);
        }
    }

    [Fact]
    public void Train_CpuSynthetic_WritesRealSplitCurvesAndEval()
    {
        var svc = new SegmentationTrainingService();
        if (!svc.Native.Probe().HasLibTorch)
            return;

        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("合成訓練指標");
        var flow = new FlowEditorState(project.Flow);
        Assert.True(flow.AddNode("segment", flow.Document.Nodes[0].Id).Success);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var nodeId = project.Flow.Nodes.First(n => n.TypeId == "segment").Id;

        const int W = 64, H = 48;
        var train = new List<SegmentationTrainSample>();
        var val = new List<SegmentationTrainSample>();
        for (int i = 0; i < 8; i++)
            train.Add(MakeSample($"tr{i}", W, H, 20 + i, defect: i < 6));
        for (int i = 0; i < 4; i++)
            val.Add(MakeSample($"va{i}", W, H, 80 + i, defect: i < 3));

        var cfg = new SegmentationTrainConfig
        {
            Epochs = 8,
            BatchSize = 2,
            Seed = 11,
            PrecisionMode = PrecisionLevelMode.Manual,
            CustomInputWidth = W,
            CustomInputHeight = H,
            DeviceMode = ComputeDeviceMode.Cpu,
            CpuThreads = 2,
            UseEma = false
        };

        var result = svc.Train(project, nodeId, cfg, train, validationSamples: val);
        Assert.True(result.Success, result.Message);

        var curves = svc.LoadCurvesOrDefault(project.RootPath, nodeId);
        Assert.Equal(8, curves.Points.Count);
        Assert.True(curves.Points[^1].Loss < curves.Points[0].Loss, $"loss 未下降：{curves.Points[0].Loss} → {curves.Points[^1].Loss}");
        Assert.Contains(curves.Points, p =>
            (p.PixelRecallAvailable && p.PixelRecall is > 0.01 and < 0.999) ||
            (p.PixelPrecisionAvailable && p.PixelPrecision is > 0.01 and < 0.999));
        foreach (var p in curves.Points)
        {
            if (!p.PixelRecallAvailable)
                Assert.False(string.IsNullOrWhiteSpace(p.PixelRecallUnavailableReason));
            if (!p.PixelPrecisionAvailable)
                Assert.False(string.IsNullOrWhiteSpace(p.PixelPrecisionUnavailableReason));
            if (p.PixelRecallAvailable)
                Assert.InRange(p.PixelRecall, 0, 1);
            if (p.PixelPrecisionAvailable)
                Assert.InRange(p.PixelPrecision, 0, 1);
        }

        var split = svc.LoadSplitOrDefault(project.RootPath, nodeId);
        Assert.Equal(8, split.TrainImageIds.Count);
        Assert.Equal(4, split.TestImageIds.Count);
        Assert.True(split.TrainCount > 0);

        var eval = svc.TryLoadEval(project.RootPath, nodeId);
        Assert.NotNull(eval);
        Assert.True(eval!.Aggregate.ImageCorrect + eval.Aggregate.ImageWrong > 0);
        Assert.NotEmpty(eval.Aggregate.CorrectImageIds.Concat(eval.Aggregate.WrongImageIds));
        Assert.True(eval.Timing.ImageAvgMs > 0);
        Assert.True(eval.MoreTable.Count >= 2);
    }

    private static SegmentationTrainSample MakeSample(string id, int w, int h, int seed, bool defect)
    {
        var rng = new Random(seed);
        var rgb = new byte[w * h * 3];
        var label = new ushort[w * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int p = (y * w + x) * 3;
                int b = 118 + rng.Next(-10, 11);
                bool d = defect && x >= 18 && x < 40 && y >= 14 && y < 32;
                rgb[p] = (byte)(d ? 205 : b);
                rgb[p + 1] = (byte)(d ? 58 : b);
                rgb[p + 2] = (byte)(d ? 36 : b + 3);
                if (d) label[y * w + x] = 1;
            }
        }

        return new SegmentationTrainSample
        {
            ImageId = id,
            Width = w,
            Height = h,
            Channels = 3,
            Image = rgb,
            Label = label,
            Focus = new byte[w * h],
            Ignore = new byte[w * h]
        };
    }
}
