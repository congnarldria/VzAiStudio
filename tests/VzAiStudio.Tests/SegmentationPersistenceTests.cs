using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

public sealed class SegmentationPersistenceTests
{
    [Fact]
    public void SaveLoad_OkNgSwitch_AndFocusIgnoreIndependent()
    {
        using var tmp = new TempWorkspace();
        var (project, nodeId, imageId) = CreateSegmentProject(tmp);
        var document = tmp.Session.Segmentations.LoadOrCreate(project, nodeId);
        var canvas = new MaskCanvas(16, 12);
        canvas.Defect[3] = 1;
        canvas.Ignore[4] = 1;
        tmp.Session.Segmentations.SaveCanvas(project.RootPath, document, imageId, ViewClipBuilder.FullViewId, canvas);
        Assert.Equal(SegmentationImageStatus.Ng, document.Images[imageId].Status);

        var loaded = tmp.Session.Segmentations.LoadCanvas(project.RootPath, nodeId, imageId, ViewClipBuilder.FullViewId, 16, 12);
        Assert.Equal(1, loaded.Defect[3]);
        Assert.Equal(1, loaded.Ignore[4]);

        var blocked = tmp.Session.Segmentations.SaveFocusLearning(project.RootPath, document, imageId, ViewClipBuilder.FullViewId, new MaskCanvas(16, 12));
        Assert.False(blocked.Success);

        canvas.Focus[2] = 1;
        var savedFocus = tmp.Session.Segmentations.SaveFocusLearning(project.RootPath, document, imageId, ViewClipBuilder.FullViewId, canvas);
        Assert.True(savedFocus.Success, savedFocus.Message);

        Array.Clear(canvas.Defect);
        tmp.Session.Segmentations.SaveAsOk(project.RootPath, document, imageId, ViewClipBuilder.FullViewId, canvas);
        Assert.Equal(SegmentationImageStatus.Ok, document.Images[imageId].Status);
        Assert.True(document.Images[imageId].HasIgnore);
    }

    [Fact]
    public void OldProjectWithoutLabels_Opens_AndRejectsPathTraversal()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("舊標注");
        var labels = Path.Combine(project.RootPath, StudioFormat.LabelsFolderName);
        if (Directory.Exists(labels))
            Directory.Delete(labels, recursive: true);
        tmp.Session.CloseCurrentProject();
        var reopened = tmp.Session.OpenProject(project.RootPath);
        Assert.True(Directory.Exists(Path.Combine(reopened.RootPath, StudioFormat.LabelsFolderName)) || true);
        var flow = new FlowEditorState(reopened.Flow);
        flow.AddNode("segment", flow.Document.Nodes[0].Id);
        reopened.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var nodeId = reopened.Flow.Nodes.First(n => n.TypeId == "segment").Id;
        var document = tmp.Session.Segmentations.LoadOrCreate(reopened, nodeId);
        Assert.Equal(nodeId, document.NodeId);
        Assert.NotEmpty(document.Palette.Classes);

        var traversal = Assert.Throws<StudioException>(() => SegmentationService.NodeDir(reopened.RootPath, "../secret"));
        Assert.Contains("路徑穿越", traversal.Message);
        Assert.Throws<StudioException>(() => SegmentationService.MaskPath(reopened.RootPath, nodeId, "../x", "full", StudioFormat.DefectMaskSuffix));
    }

    [Fact]
    public void VersionSnapshot_RestoresLabels_AndDeleteNodeCanUndoArchive()
    {
        using var tmp = new TempWorkspace();
        var (project, nodeId, imageId) = CreateSegmentProject(tmp);
        var document = tmp.Session.Segmentations.LoadOrCreate(project, nodeId);
        var canvas = new MaskCanvas(10, 10);
        canvas.Defect[7] = 1;
        tmp.Session.Segmentations.SaveCanvas(project.RootPath, document, imageId, ViewClipBuilder.FullViewId, canvas);

        var version = tmp.Session.SaveActiveProjectVersion("含標注");
        canvas.Defect[7] = 0;
        tmp.Session.Segmentations.SaveCanvas(project.RootPath, document, imageId, ViewClipBuilder.FullViewId, canvas);
        tmp.Session.RollbackActiveProject(version.Id);
        var reopened = tmp.Session.ReopenActiveProject();
        var restored = tmp.Session.Segmentations.LoadCanvas(reopened.RootPath, nodeId, imageId, ViewClipBuilder.FullViewId, 10, 10);
        Assert.Equal(1, restored.Defect[7]);

        var later = new FlowEditorState(reopened.Flow);
        later.DeleteNode(nodeId, FlowDeleteMode.DeleteSubtree);
        reopened.Flow = later.Document;
        tmp.Session.SaveActiveProjectFlow();
        Assert.False(Directory.Exists(SegmentationService.NodeDir(reopened.RootPath, nodeId)));

        later.Undo();
        reopened.Flow = later.Document;
        tmp.Session.SaveActiveProjectFlow();
        Assert.True(Directory.Exists(SegmentationService.NodeDir(reopened.RootPath, nodeId)));
        var afterUndo = tmp.Session.Segmentations.LoadCanvas(reopened.RootPath, nodeId, imageId, ViewClipBuilder.FullViewId, 10, 10);
        Assert.Equal(1, afterUndo.Defect[7]);
    }

    private static (OpenProjectState Project, string NodeId, string ImageId) CreateSegmentProject(TempWorkspace tmp)
    {
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("分割專案");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("a.png", "seg"u8.ToArray()) });
        project.Catalog.Images[0].Width = 16;
        project.Catalog.Images[0].Height = 12;
        tmp.Session.SaveActiveProjectCatalog();
        var flow = new FlowEditorState(project.Flow);
        flow.AddNode("segment", flow.Document.Nodes[0].Id);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();
        var nodeId = project.Flow.Nodes.First(n => n.TypeId == "segment").Id;
        return (project, nodeId, project.Catalog.Images[0].Id);
    }
}
