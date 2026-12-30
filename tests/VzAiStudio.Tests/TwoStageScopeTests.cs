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

    [Fact]
    public void 節點影像範圍會往下游繼承並可保存()
    {
        TwoStage();
        _project.Catalog.Images.Add(new ProjectImageRecord { Id = "a", FileName = "a.png", TagIds = ["t1"] });
        _project.Catalog.Images.Add(new ProjectImageRecord { Id = "b", FileName = "crop_a.png" });
        Assert.Same(_project.Catalog.Images, FlowNodeImageScopes.ImagesFor(_project, "seg1"));

        var ed = new FlowEditorState(_project.Flow);
        Assert.True(ed.SetNodeImageScope("seg1", new FlowNodeImageScope { FileNamePrefix = "CROP_", ExcludePrefix = true }).Success);
        _project.Flow = FlowGraph.Clone(ed.Document);
        JsonFileStore.Write(Path.Combine(_tmp.Root, "f.json"), _project.Flow);
        _project.Flow = JsonFileStore.Read<FlowDocument>(Path.Combine(_tmp.Root, "f.json"), "流程");
        Assert.Equal("a", Assert.Single(FlowNodeImageScopes.ImagesFor(_project, "seg2")).Id);
        Assert.Equal("a", Assert.Single(BatchInferenceService.PlanAll(_project, "seg2").Targets).Id);
        Assert.Equal(new[] { "a" }, FlowNodeImageScopes.Filter(_project, "seg2", ["a", "b"]));
        Assert.Equal(2, FlowNodeImageScopes.ImagesFor(_project, "vc1").Count);

        var n2 = FlowGraph.FindNode(_project.Flow, "seg2")!;
        n2.ImageScope = new FlowNodeImageScope { FileNamePrefix = "crop_" };
        Assert.True(FlowNodeImageScopes.Includes(_project, "seg2", "b"));
        Assert.Null(DynamicCropResolver.FindActive(_project, "seg2"));
        n2.ImageScope = new FlowNodeImageScope { TagId = "t1" };
        Assert.Equal("a", Assert.Single(FlowNodeImageScopes.ImagesFor(_project, "seg2")).Id);
        n2.ImageScope = new FlowNodeImageScope();
        Assert.Equal(2, FlowNodeImageScopes.ImagesFor(_project, "seg2").Count);
        Assert.True(ed.Undo().Success);
        Assert.Null(FlowGraph.FindNode(ed.Document, "seg1")!.ImageScope);
    }

    [Fact]
    public void 舊式兩段工程可轉為動態裁切且保留備份()
    {
        TwoStage();
        _project.Catalog.Images.Add(new ProjectImageRecord { Id = "a", FileName = "a.png" });
        _project.Catalog.Images.Add(new ProjectImageRecord { Id = "b", FileName = "b.png" });
        _project.Catalog.Images.Add(new ProjectImageRecord { Id = "c", FileName = "crop_a.png" });
        var svc = _tmp.Session.Training;
        svc.SaveSplit(_project.RootPath, new DatasetSplitDocument { NodeId = "seg1", TrainImageIds = ["a"], TestImageIds = ["b"] });
        svc.SaveSplit(_project.RootPath, new DatasetSplitDocument { NodeId = "seg2", TrainImageIds = ["c"] });
        var doc = _tmp.Session.ViewConverters.LoadOrCreate(_project, "vc2");
        doc.Images["a"].Views = [new ViewItem { ViewId = "v1", Source = ViewSourceKind.Manual, Cx = 10, Cy = 10, Width = 8, Height = 8 }];
        Assert.Null(DynamicCropResolver.FindActive(_project, "seg2"));

        LegacyTwoStageConverter.Convert(_project, "vc2", doc);
        _tmp.Session.ViewConverters.Save(_project.RootPath, doc);
        Assert.NotNull(DynamicCropResolver.FindActive(_project, "seg2"));
        Assert.True(FlowNodeRoles.IsLocateTarget(_project, "seg1"));
        Assert.Equal(new[] { "a", "b" }, FlowNodeImageScopes.ImagesFor(_project, "seg2").Select(i => i.Id));
        Assert.Equal(new[] { "b" }, svc.LoadSplitOrDefault(_project.RootPath, "seg2").TestImageIds);
        var backup = JsonFileStore.Read<DatasetSplitDocument>(SegmentationTrainingService.SplitPath(_project.RootPath, "seg2") + LegacyTwoStageConverter.BackupSuffix, "備份");
        Assert.Equal(new[] { "c" }, backup.TrainImageIds);
        Assert.Equal(3, _project.Catalog.Images.Count);
        Assert.False(LegacyTwoStageConverter.CanConvert(_project, "vc2"));
    }
}
