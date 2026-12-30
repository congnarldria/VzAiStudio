using System.IO.Compression;
using System.Text.Json.Nodes;
using VzAiStudio.Core.Deployment;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Inference;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Runtime;
using VzAiStudio.Runtime.Pipeline;
using VzAiStudio.Tests.TestSupport;
using Kind = VzAiStudio.Runtime.VzPipelineStageKind;

using VzAiStudio.Core.IO;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Tests;

public sealed partial class FlowModelPipelineTests
{
    /// <summary>寫入第一段與第二段的個體推理結果，回傳裁切結果。</summary>
    private DynamicCropResolution StoreTwoStage(byte[] g, string id = "img1")
    {
        string root = _project.RootPath;
        var svc = _tmp.Session.Training;
        svc.SavePrediction(root, "seg1", id, MapOf(g, W, H, 100));
        var dc = DynamicCropResolver.FindActive(_project, "seg2")!.Value;
        var crop = DynamicCropResolver.ResolveCached(_project, dc.Id, dc.Doc, id, W, H);
        var maps = crop.Views.Select(v => { var (w, h) = ViewImageCropper.GetOutputSize(v); return MapOf(DynamicCropResolver.Extract(g, W, H, 1, v), w, h, 200); }).ToList();
        svc.SavePrediction(root, "seg2", id, MapOf(new byte[W * H], W, H, 200));
        InstancePredictionStore.Save(svc, root, "seg2", new InstancePredictionRecord { ImageId = id, Width = W, Height = H, Instances = crop.Instances }, maps, true);
        return crop;
    }

    [Fact]
    public void 下游分割以原圖加視圖為單位訓練推理評估()
    {
        TwoStage(4);
        var g = Scene();
        var crop = StoreTwoStage(g);
        Assert.Equal(2, DynamicCropResolver.ResolveForEditor(_project, "seg2", "img1", W, H)!.AppliedViews.Count);
        Assert.Null(DynamicCropResolver.ResolveForEditor(_project, "seg1", "img1", W, H));
        Assert.Empty(DynamicCropResolver.ResolveForEditor(_project, "seg2", "none", W, H)!.AppliedViews);

        var labels = new MaskCanvas(W, H);
        for (int i = 0; i < g.Length; i++) if (g[i] == 220) labels.Defect[i] = 1;
        var train = InstanceSampleBuilder.BuildTrain("img1", Rgb(g), labels, crop.Views);
        Assert.Equal(new[] { "img1__dyn_1", "img1__dyn_2" }, train.Select(t => t.ImageId));
        Assert.Equal("img1", InstancePredictionStore.OriginId(train[1].ImageId));

        var svc = _tmp.Session.Training;
        var infer = svc.LoadThresholdsOrDefault(_project.RootPath, "seg2");
        var r = Assert.Single(svc.RecalcFromCache(_project.RootPath, "seg2", "img1", infer).Regions);
        using (var s = Open(new PixelBackend()))
        {
            var d = Assert.Single(s.Run(Img(g)).Defects);
            Assert.Equal(d.Rect, new VzRect(r.MinX, r.MinY, r.MaxX - r.MinX + 1, r.MaxY - r.MinY + 1));
        }
        var each = InstancePredictionStore.TryApplyEach(svc, _project.RootPath, "seg2", "img1", infer)!;
        Assert.Equal(new[] { false, true }, each.Select(e => e.IsNg));

        var dc = DynamicCropResolver.FindActive(_project, "seg2")!.Value;
        var img = new ProjectImageRecord { Id = "img1", FileName = "a.png", Width = W, Height = H };
        var split = new DatasetSplitDocument { TestImageIds = ["img1"] };
        var eval = InstanceSampleBuilder.BuildEval(_project, svc, "seg2", dc, img, (_, _) => labels, split, infer, false);
        Assert.Equal(2, eval.Count);
        Assert.All(eval, e => Assert.True(e.InTestSet));
        Assert.Equal(38, eval[0].Width);
        Assert.Equal(eval[1].GroundTruth, eval[1].Prediction);
        Assert.Equal(48, eval[1].Prediction.Count(v => v != 0));
        var detailed = InstanceSampleBuilder.BuildEval(_project, svc, "seg2", dc, img, (_, _) => labels, split, infer, true);
        Assert.All(detailed, e => Assert.NotNull(e.Probability));
        var report = SegmentationEvaluationEngine.Evaluate("seg2", eval, new Dictionary<byte, string> { [1] = "缺陷" }, new ModelTimingStats());
        Assert.Equal(2, report.Aggregate.ImageCorrect);

        svc.ClearNodePredictionCache(_project.RootPath, "seg2");
        Assert.Null(InstancePredictionStore.TryLoad(svc, _project.RootPath, "seg2", "img1"));
    }
}
