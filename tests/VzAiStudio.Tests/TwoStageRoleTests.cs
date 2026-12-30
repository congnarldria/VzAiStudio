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
    private static ProbabilityMap MapOf(byte[] g, int w, int h, byte min)
    {
        var s = new float[2 * w * h];
        PixelBackend.Fill(g, 1, w * h, 1, min, s);
        return new ProbabilityMap { Width = w, Height = h, NumClasses = 2, Scores = s };
    }
    private static RgbImageBuffer Rgb(byte[] g) => new(W, H, g.SelectMany(v => new[] { v, v, v }).ToArray(), true);
    private FlowNodeRecord Node(string id) => FlowGraph.FindNode(_project.Flow, id)!;

    [Fact]
    public void 定位目標_找到個體不算缺陷()
    {
        Add("seg1", "segment", null);
        _tmp.Session.Training.SavePrediction(_project.RootPath, "seg1", "img1", MapOf(Scene(), W, H, 100));
        _tmp.Session.Training.SavePrediction(_project.RootPath, "seg1", "img2", MapOf(new byte[W * H], W, H, 100));
        VzAiStudio.Core.Factory.FactoryImageResult F(string img) => FactoryResultMapper.FromInference(_tmp.Session, _project, Node("seg1"), img, new NativeCallResult { Success = true });
        Assert.False(F("img1").PredictedOk);

        var editor = new FlowEditorState();
        editor.ReplaceDocument(_project.Flow);
        Assert.True(editor.SetNodeRole("seg1", FlowNodeRole.LocateTarget).Success);
        Assert.False(editor.SetNodeRole(_project.Flow.Nodes[0].Id, FlowNodeRole.LocateTarget).Success);
        _project.Flow = FlowGraph.Clone(editor.Document);
        Assert.True(FlowNodeRoles.IsLocateTarget(_project, "seg1"));
        Assert.True(F("img1").PredictedOk);
        Assert.Equal("找到 2 個個體", F("img1").PredictedClass);
        Assert.False(F("img2").PredictedOk);
        Assert.True(JudgmentSampleBuilder.BuildNode(_project, Node("seg1"), "img1", JudgmentImage.Empty(W, H)).IsLocateTarget);

        using var s = Open(new PixelBackend());
        var r = s.Run(Img(Scene()));
        Assert.True(r.IsOk);
        Assert.Equal(2, r.Instances.Count);
        Assert.Empty(r.Defects);
        Assert.False(s.Run(Img(new byte[W * H])).IsOk);
    }

    [Fact]
    public void 角色自動判斷與舊流程檔相容()
    {
        TwoStage();
        Assert.True(FlowNodeRoles.IsLocateTarget(_project, "seg1"));
        Assert.False(FlowNodeRoles.IsLocateTarget(_project, "seg2"));
        Assert.DoesNotContain("\"role\"", System.Text.Json.JsonSerializer.Serialize(_project.Flow, JsonFileStore.Options));
        var doc = _tmp.Session.ViewConverters.PeekOrDefault(_project.RootPath, "vc2");
        doc.DynamicCrop.MinComponentArea = 700;
        _tmp.Session.ViewConverters.Save(_project.RootPath, doc);
        Assert.Equal(1, FlowNodeRoles.CountTargets(_project, "seg1", [(1, 600), (1, 1200)]));
        doc.DynamicCrop.Enabled = true;
        _tmp.Session.ViewConverters.Save(_project.RootPath, doc);
        Node("seg1").Role = FlowNodeRole.Defect;
        using var s = Open(new PixelBackend());
        var r = s.Run(Img(Scene()));
        Assert.Empty(r.Instances);
        Assert.Equal(2, r.Defects.Count(d => d.StageId == "seg1"));
    }

    [Fact]
    public void 舊工程分開使用原圖與裁切圖時不自動改成動態裁切()
    {
        TwoStage();
        _tmp.Session.Training.SaveSplit(_project.RootPath, new DatasetSplitDocument { NodeId = "seg1", TrainImageIds = ["a"] });
        _tmp.Session.Training.SaveSplit(_project.RootPath, new DatasetSplitDocument { NodeId = "seg2", TrainImageIds = ["crop_a"] });
        Assert.Null(DynamicCropResolver.FindActive(_project, "seg2"));
        _tmp.Session.Training.SaveSplit(_project.RootPath, new DatasetSplitDocument { NodeId = "seg2", TrainImageIds = ["a"] });
        Assert.NotNull(DynamicCropResolver.FindActive(_project, "seg2"));
        var doc = _tmp.Session.ViewConverters.PeekOrDefault(_project.RootPath, "vc2");
        doc.Images["a"] = new ImageViewState { ImageId = "a", Views = [new ViewItem { ViewId = "v1", Source = ViewSourceKind.Manual, Cx = 10, Cy = 10, Width = 8, Height = 8 }] };
        Assert.False(DynamicCropResolver.IsActive(_project.RootPath, _project.Flow, "vc2", doc));
    }
}
