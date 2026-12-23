using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>第 10 階段：得分分布圖、非監督分割／分類、四個 EL 輕量模組與 Native ABI v4。</summary>
public sealed class UnsupervisedElPhase10Tests
{
    [Fact]
    public void ScoreDistribution_Range01And02_LiveRecalc_AndSuggestedThreshold()
    {
        var samples = new List<ScoreSample>
        {
            new() { ImageId = "ok1", Score = 0.12, Label = ScoreLabelKind.Ok },
            new() { ImageId = "ok2", Score = 0.21, Label = ScoreLabelKind.Ok },
            new() { ImageId = "ng1", Score = 0.82, Label = ScoreLabelKind.Ng },
            new() { ImageId = "u1", Score = 0.40, Label = ScoreLabelKind.Unlabeled }
        };

        var low = ScoreDistributionEngine.Build(samples, 0.5, 1);
        Assert.Equal(1, low.ScoreMax);
        Assert.Equal(3, low.Metrics.OkCount);
        Assert.Equal(1, low.Metrics.NgCount);
        Assert.Equal(1, low.Metrics.TruePositive);
        Assert.Equal(0, low.Metrics.FalsePositive);
        Assert.Equal(2, low.Metrics.TrueNegative);
        Assert.Equal(0, low.Metrics.FalseNegative);
        Assert.True(low.Metrics.Precision > 0.99);
        Assert.True(low.Metrics.Recall > 0.99);
        Assert.InRange(low.SuggestedOkPercentile, 0.20, 0.22);
        Assert.True(low.SuggestedMaxF1 > 0);

        var moved = ScoreDistributionEngine.Recalculate(samples, 0.15, 1);
        Assert.Equal(1, moved.TruePositive);
        Assert.Equal(1, moved.FalsePositive);
        Assert.Equal(1, moved.TrueNegative);
        Assert.Equal(0, moved.FalseNegative);

        var logic = ScoreDistributionEngine.Build(
        [
            new() { ImageId = "a", Score = 1.4, Label = ScoreLabelKind.Ng },
            new() { ImageId = "b", Score = 0.3, Label = ScoreLabelKind.Ok }
        ], 1.0, ScoreDistributionEngine.LogicDefectScoreMax);
        Assert.Equal(2, logic.ScoreMax);
        Assert.Equal(1, logic.Metrics.TruePositive);
        Assert.Contains("a", ScoreDistributionEngine.ImagesInBin(logic, logic.Bins.FindIndex(b => b.ImageIds.Contains("a"))));
    }

    [Fact]
    public void UnsupervisedSeg_OkOnlyGuard_NoClassStats_AndThresholdRecalcWithoutGpu()
    {
        var ng = UnsupervisedOkGuard.Evaluate(
        [
            new() { ImageId = "ok", Status = UnsupervisedImageStatus.Ok },
            new() { ImageId = "bad", Status = UnsupervisedImageStatus.Ng }
        ]);
        Assert.False(ng.Allowed);
        Assert.Contains("只能使用 OK 圖", ng.Message);

        var ok = UnsupervisedOkGuard.Evaluate([new() { ImageId = "ok", Status = UnsupervisedImageStatus.Ok }]);
        Assert.True(ok.Allowed);

        var scores = new float[16 * 16];
        for (int y = 4; y < 10; y++)
        for (int x = 4; x < 10; x++)
            scores[y * 16 + x] = 0.8f;

        var infer = new UnsupervisedSegInferConfig { PixelThreshold = 0.5, RegionThreshold = 0.5, MinDefectDiameter = 1 };
        var post = UnsupervisedSegPostProcess.Apply(scores, 16, 16, infer);
        Assert.True(post.IsNg);
        Assert.NotEmpty(post.Regions);
        Assert.Null(typeof(UnsupervisedRegion).GetProperty("ClassId"));
        Assert.Null(typeof(UnsupervisedSegStats).GetProperty("ClassName"));

        infer.PixelThreshold = 0.95;
        var tight = UnsupervisedSegPostProcess.Apply(scores, 16, 16, infer);
        Assert.False(tight.IsNg);
        var stats = UnsupervisedSegPostProcess.Summarize([post, tight], [3, 4]);
        Assert.Equal(2, stats.ImageCount);
        Assert.Equal(1, stats.NgImageCount);
        Assert.True(stats.RegionCount >= 1);
    }

    [Fact]
    public void ElUnsupervisedSeg_RegistrationError_AllowsNeighborhoodMatch()
    {
        var ok = SolidRgb(32, 32, 40, 40, 40);
        Stamp(ok, 32, 8, 8, 6, 200, 30, 30);
        var shifted = SolidRgb(32, 32, 40, 40, 40);
        Stamp(shifted, 32, 11, 8, 6, 200, 30, 30);

        var model = ElUnsupervisedSegEngine.Build(
            [Sample("ok", ok, 32, 32)],
            new ElUnsupervisedSegConfig { RepresentativeCount = 6, Fineness = 2, RegistrationError = 0 });

        var strict = ElUnsupervisedSegEngine.InferScoreMap(model, Sample("s", shifted, 32, 32), 0);
        var tolerant = ElUnsupervisedSegEngine.InferScoreMap(model, Sample("s", shifted, 32, 32), 4);
        Assert.True(tolerant.Max() <= strict.Max() + 1e-5);
        Assert.True(tolerant.Average(v => v) <= strict.Average(v => v) + 1e-4);

        var post = ElUnsupervisedSegEngine.ApplyThresholds(tolerant, 32, 32, new ElUnsupervisedSegConfig
        {
            PixelScoreThreshold = 0.99,
            RegionScoreThreshold = 0.99
        });
        Assert.False(post.IsNg);
    }

    [Fact]
    public void ElClassification_FewSamples_ThresholdZeroUsesRecommendation()
    {
        var red = SolidRgb(24, 24, 210, 30, 30);
        var blue = SolidRgb(24, 24, 30, 40, 210);
        var model = ElClassificationEngine.Build(
        [
            new() { ImageId = "r1", ClassId = 1, ClassName = "紅", Width = 24, Height = 24, Channels = 3, Image = red },
            new() { ImageId = "b1", ClassId = 2, ClassName = "藍", Width = 24, Height = 24, Channels = 3, Image = blue }
        ], rotationAugment: true);

        Assert.Equal(1, model.SampleCounts[1]);
        Assert.Equal(1, model.SampleCounts[2]);
        Assert.InRange(model.RecommendedThreshold, 0.35, 0.9);

        var hit = ElClassificationEngine.Infer(model, Sample("r2", red, 24, 24), 0);
        Assert.Equal(1, hit.ClassId);
        Assert.True(hit.Accepted);
        Assert.True(hit.Score > 0.5);
    }

    [Fact]
    public void ElUnsupervisedCls_OkNg_AndSuggestedThreshold()
    {
        var ok = SolidRgb(24, 24, 80, 90, 70);
        var ng = SolidRgb(24, 24, 220, 20, 20);
        var model = ElUnsupervisedClsEngine.Build([Sample("ok1", ok, 24, 24), Sample("ok2", ok, 24, 24)]);
        Assert.InRange(model.RecommendedNgThreshold, 0.15, 0.95);

        var okHit = ElUnsupervisedClsEngine.Infer(model, Sample("ok3", ok, 24, 24), 0);
        var ngHit = ElUnsupervisedClsEngine.Infer(model, Sample("ng1", ng, 24, 24), model.RecommendedNgThreshold);
        Assert.Equal("OK", okHit.Judgment);
        Assert.Equal("NG", ngHit.Judgment);
        Assert.True(ngHit.Score > okHit.Score);
    }

    [Fact]
    public void ElAnomalyCls_DetectsLocalPartSwap_AndOutputsNormalScore()
    {
        var ok = SplitRgb(32, 32, leftR: 200, leftG: 30, leftB: 30, rightR: 30, rightG: 40, rightB: 200);
        var swapped = SplitRgb(32, 32, leftR: 30, leftG: 40, leftB: 200, rightR: 200, rightG: 30, rightB: 30);
        var model = ElAnomalyClsEngine.Build([Sample("ok1", ok, 32, 32), Sample("ok2", ok, 32, 32)]);
        var okHit = ElAnomalyClsEngine.Infer(model, Sample("ok3", ok, 32, 32), 0);
        var ngHit = ElAnomalyClsEngine.Infer(model, Sample("swap", swapped, 32, 32), model.RecommendedThreshold);

        Assert.Equal("OK", okHit.Judgment);
        Assert.InRange(okHit.NormalScore, 0, 1);
        Assert.True(ngHit.Score > okHit.Score);
        Assert.Equal("NG", ngHit.Judgment);
        Assert.True(ngHit.NormalScore < okHit.NormalScore);
        Assert.InRange(ngHit.NormalScore, 0, 1);
    }

    [Fact]
    public void ResumeCheckpoint_UnsuperSegAndCls_RequireWeightsOptimizerAndMeta()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vz-p10-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Assert.False(ResumeCheckpointStore.CanResume(dir, StudioFormat.UnsuperSegWeightsFileName, StudioFormat.UnsuperSegOptimizerFileName));
            File.WriteAllBytes(Path.Combine(dir, StudioFormat.UnsuperSegWeightsFileName), [1, 2]);
            File.WriteAllBytes(Path.Combine(dir, StudioFormat.UnsuperSegOptimizerFileName), [3, 4]);
            ResumeCheckpointStore.Save(dir, new ResumeMetaDocument
            {
                NodeId = "u1", Module = "unsuper-segment", CompletedEpochs = 6, TargetEpochs = 20,
                WeightsFile = StudioFormat.UnsuperSegWeightsFileName, OptimizerFile = StudioFormat.UnsuperSegOptimizerFileName
            });
            Assert.True(ResumeCheckpointStore.CanResume(dir, StudioFormat.UnsuperSegWeightsFileName, StudioFormat.UnsuperSegOptimizerFileName));
            Assert.Equal(6, ResumeCheckpointStore.Load(dir).CompletedEpochs);

            File.WriteAllBytes(Path.Combine(dir, StudioFormat.UnsuperClsWeightsFileName), [5]);
            File.WriteAllBytes(Path.Combine(dir, StudioFormat.UnsuperClsOptimizerFileName), [6]);
            ResumeCheckpointStore.Save(dir, new ResumeMetaDocument
            {
                NodeId = "u2", Module = "unsuper-classify", CompletedEpochs = 3, TargetEpochs = 9,
                WeightsFile = StudioFormat.UnsuperClsWeightsFileName, OptimizerFile = StudioFormat.UnsuperClsOptimizerFileName
            });
            Assert.True(ResumeCheckpointStore.CanResume(dir, StudioFormat.UnsuperClsWeightsFileName, StudioFormat.UnsuperClsOptimizerFileName));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Phase10Labels_VersionRollback_DeletedNodeArchive_AndOkGuardOnTrain()
    {
        using var tmp = new TempWorkspace();
        var (project, nodeId, imageId) = CreateNodeProject(tmp, "unsuper-segment", "非監督分割專案");
        var doc = tmp.Session.UnsuperSegs.LoadOrCreate(project, nodeId);
        tmp.Session.UnsuperSegs.Mark(project.RootPath, doc, imageId, UnsupervisedImageStatus.Ok);
        var version = tmp.Session.SaveActiveProjectVersion("非監督基準");

        tmp.Session.UnsuperSegs.Mark(project.RootPath, doc, imageId, UnsupervisedImageStatus.Ng);
        Assert.Equal(UnsupervisedImageStatus.Ng, tmp.Session.UnsuperSegs.LoadOrCreate(project, nodeId).Images[imageId].Status);

        tmp.Session.RollbackActiveProject(version.Id);
        tmp.Session.CloseCurrentProject();
        var reopened = tmp.Session.OpenProject(project.RootPath);
        Assert.Equal(UnsupervisedImageStatus.Ok, tmp.Session.UnsuperSegs.LoadOrCreate(reopened, nodeId).Images[imageId].Status);

        var train = tmp.Session.UnsuperSegTraining.Train(
            reopened, nodeId, new UnsupervisedSegTrainConfig { Epochs = 1, BatchSize = 1 },
            [new UnsupervisedTrainSample { ImageId = imageId, Width = 8, Height = 8, Channels = 3, Image = new byte[8 * 8 * 3], Status = UnsupervisedImageStatus.Ng }]);
        Assert.False(train.Success);
        Assert.Contains("只能使用 OK 圖", train.Message);

        var flow = new FlowEditorState(reopened.Flow);
        flow.DeleteNode(nodeId, FlowDeleteMode.DeleteSubtree);
        reopened.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        Assert.False(Directory.Exists(Path.Combine(reopened.RootPath, "labels", nodeId)));
        Assert.True(Directory.Exists(Path.Combine(reopened.RootPath, "temp", StudioFormat.DeletedLabelsFolderName, nodeId)));
    }

    [Fact]
    public void NativeAbi_Version4_UnsuperTrainHonestWithoutLibTorch()
    {
        var bridge = new NativeSegmentationBridge();
        var probe = bridge.Probe();
        int api = bridge.GetApiVersion();
        if (probe.DllLoaded)
            Assert.Equal(4, api);
        else
            Assert.Equal(0, api);

        var seg = bridge.TrainUnsuperSeg("{}", "{\"samples\":[]}", Path.GetTempPath(), null, null);
        Assert.False(seg.Success);
        Assert.False(string.IsNullOrWhiteSpace(seg.Message));
        var cls = bridge.TrainUnsuperCls("{}", "{\"samples\":[]}", Path.GetTempPath(), null, null);
        Assert.False(cls.Success);

        if (!probe.HasLibTorch)
        {
            var selfSeg = bridge.RunUnsuperSegSelfTest(Path.GetTempPath(), "cpu");
            Assert.False(selfSeg.Success);
            var selfCls = bridge.RunUnsuperClsSelfTest(Path.GetTempPath(), "cuda");
            Assert.False(selfCls.Success);
        }
        else
        {
            var work = Path.Combine(Path.GetTempPath(), "vz-p10-self-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                var selfSeg = bridge.RunUnsuperSegSelfTest(work, "cpu");
                Assert.True(selfSeg.Success, selfSeg.Message);
                Assert.Contains("cpuReloadOk", selfSeg.Json ?? "");
                var selfCls = bridge.RunUnsuperClsSelfTest(work, "cpu");
                Assert.True(selfCls.Success, selfCls.Message);
                Assert.Contains("cpuReloadOk", selfCls.Json ?? "");
            }
            finally
            {
                Directory.Delete(work, true);
            }
        }
    }

    private static (OpenProjectState Project, string NodeId, string ImageId) CreateNodeProject(TempWorkspace tmp, string typeId, string name)
    {
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject(name);
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage(typeId + ".png", typeId.Select(c => (byte)c).ToArray()) });
        project.Catalog.Images[0].Width = 16;
        project.Catalog.Images[0].Height = 12;
        tmp.Session.SaveActiveProjectCatalog();
        var flow = new FlowEditorState(project.Flow);
        flow.AddNode(typeId, flow.Document.Nodes[0].Id);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var nodeId = project.Flow.Nodes.First(n => n.TypeId == typeId).Id;
        return (project, nodeId, project.Catalog.Images[0].Id);
    }

    private static ElImageSample Sample(string id, byte[] rgb, int w, int h) =>
        new() { ImageId = id, Width = w, Height = h, Channels = 3, Image = rgb };

    private static byte[] SolidRgb(int w, int h, byte r, byte g, byte b)
    {
        var img = new byte[w * h * 3];
        for (int i = 0; i < w * h; i++)
        {
            img[i * 3] = r;
            img[i * 3 + 1] = g;
            img[i * 3 + 2] = b;
        }

        return img;
    }

    private static void Stamp(byte[] img, int w, int x0, int y0, int size, byte r, byte g, byte b)
    {
        for (int y = y0; y < y0 + size; y++)
        for (int x = x0; x < x0 + size; x++)
        {
            int i = (y * w + x) * 3;
            img[i] = r;
            img[i + 1] = g;
            img[i + 2] = b;
        }
    }

    private static byte[] SplitRgb(int w, int h, byte leftR, byte leftG, byte leftB, byte rightR, byte rightG, byte rightB)
    {
        var img = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int i = (y * w + x) * 3;
            bool left = x < w / 2;
            img[i] = left ? leftR : rightR;
            img[i + 1] = left ? leftG : rightG;
            img[i + 2] = left ? leftB : rightB;
        }

        return img;
    }
}
