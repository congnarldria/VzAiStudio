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

    private JudgmentEvaluationResult EvalApp(string id = "img1") =>
        _tmp.Session.Judgments.Evaluate(_project, _tmp.Session.Judgments.LoadOrCreate(_project, "judge"), id, new JudgmentImage { Width = W, Height = H, GrayPixels = new byte[W * H] });

    [Fact]
    public void 綜合判定_任一個體有缺陷即NG且工作站與SDK一致()
    {
        TwoStage(4);
        Judge(JudgmentLogic.And);
        var g = Scene();
        StoreTwoStage(g);
        var app = EvalApp();
        Assert.Equal("NG", app.FinalClass);
        Assert.Equal(new[] { true, false }, app.Instances.Select(i => i.IsOk));
        Assert.Equal(10, app.Instances[0].X);
        Assert.Equal(66, app.Instances[1].CropX);
        Assert.Equal(80, Assert.Single(app.Instances[1].Defects).X);

        var clean = Scene();
        Paint(clean, 80, 60, 8, 6, 120);
        StoreTwoStage(clean, "img2");
        Assert.Equal("OK", EvalApp("img2").FinalClass);
        StoreTwoStage(new byte[W * H], "img3");
        Assert.Equal("NG", EvalApp("img3").FinalClass);

        using var s = Open(new PixelBackend());
        var r = s.Run(Img(g));
        Assert.Equal("Judgment", r.StageTimings[^1].StageKind);
        Assert.False(r.IsOk);
        Assert.Equal("NG", r.DecisionClass);
        Assert.Equal(new[] { "OK", "NG" }, r.Instances.Select(i => i.DecisionClass));
        Assert.True(s.Run(Img(clean)).IsOk);
        Assert.False(s.Run(Img(new byte[W * H])).IsOk);
        s.UpdateRuntimeConfig(c => c.NgWhenNoInstance = false);
        Assert.True(s.Run(Img(new byte[W * H])).IsOk);
    }

    [Fact]
    public void 綜合判定_逐一個體套用條件()
    {
        TwoStage(4);
        // 兩個個體各一個缺陷：整張圖共 2 個會成立，逐一個體則都不成立。
        Judge(JudgmentLogic.And, new JudgmentCondition { ModuleNodeId = "seg2", Count = new JudgmentNumericRange { Enabled = true, Op = JudgmentCompareOp.GreaterOrEqual, Min = 2 } });
        var g = Scene();
        Paint(g, 15, 12, 6, 6, 220);
        StoreTwoStage(g);
        Assert.Equal("NG", EvalApp().FinalClass);
        var doc = _tmp.Session.Judgments.LoadOrCreate(_project, "judge");
        doc.Aggregation = JudgmentAggregation.PerInstanceRules;
        _tmp.Session.Judgments.Save(_project.RootPath, doc);
        var app = EvalApp();
        Assert.Equal("OK", app.FinalClass);
        Assert.All(app.Instances, i => { Assert.True(i.IsOk); Assert.Equal(1, i.DefectCount); });
        using (var s = Open(new PixelBackend()))
        {
            var r = s.Run(Img(g));
            Assert.True(r.IsOk);
            Assert.All(r.Instances, i => Assert.True(i.IsOk));
        }
        Paint(g, 95, 70, 5, 5, 220);
        StoreTwoStage(g);
        app = EvalApp();
        Assert.Equal("NG", app.FinalClass);
        Assert.Equal(new[] { "OK", "NG" }, app.Instances.Select(i => i.FinalClass));
        using var s2 = Open(new PixelBackend());
        Assert.Equal(new[] { "OK", "NG" }, s2.Run(Img(g)).Instances.Select(i => i.DecisionClass));
    }

    [Fact]
    public void 沒有綜合判定時SDK也回報個體判定()
    {
        TwoStage(4);
        using var s = Open(new PixelBackend());
        Assert.Equal(new[] { true, false }, s.Run(Img(Scene())).Instances.Select(i => i.IsOk));
    }
}
