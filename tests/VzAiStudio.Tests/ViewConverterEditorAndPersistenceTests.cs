using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

public sealed class ViewConverterEditorAndPersistenceTests
{
    [Fact]
    public void GroupParams_AreShared_AndIndependentSplitWorks()
    {
        var editor = CreateEditor(200, 100);
        var image = editor.RequireCurrentImage();
        var first = image.Views[0];
        editor.AddManualView(10, 10, 50, 40);
        var second = editor.RequireCurrentImage().Views.Last();
        second.TransformGroupId = first.TransformGroupId;
        editor.Document.TransformGroups[first.TransformGroupId] = new ViewTransformParams
        {
            Width = first.Width,
            Height = first.Height
        };
        editor.SelectView(first.ViewId, additive: false);
        editor.SelectView(second.ViewId, additive: true);

        var result = editor.ApplyGroupParams(new ViewTransformParams
        {
            Width = 30,
            Height = 20,
            AngleDeg = 15,
            Unit = ViewCoordUnit.Pixel
        });
        Assert.True(result.Success, result.Message);
        Assert.All(editor.RequireCurrentImage().Views.Where(v => v.TransformGroupId == first.TransformGroupId),
            v => Assert.Equal(30, v.Width, 6));

        editor.SelectView(second.ViewId, additive: false);
        var split = editor.MakeIndependentGroup();
        Assert.True(split.Success, split.Message);
        Assert.NotEqual(first.TransformGroupId, editor.RequireCurrentImage().Views.First(v => v.ViewId == second.ViewId).TransformGroupId);
    }

    [Fact]
    public void UndoRedo_RestoresViews()
    {
        var editor = CreateEditor(100, 80);
        Assert.Single(editor.RequireCurrentImage().Views);
        Assert.True(editor.AddManualView(5, 5, 25, 25).Success);
        Assert.Equal(2, editor.RequireCurrentImage().Views.Count);
        Assert.True(editor.Undo().Success);
        Assert.Single(editor.RequireCurrentImage().Views);
        Assert.True(editor.Redo().Success);
        Assert.Equal(2, editor.RequireCurrentImage().Views.Count);
    }

    [Fact]
    public void LargeChange_DetectsIoUAndCount_AndApplyRequiresConfirm()
    {
        var editor = CreateEditor(100, 100);
        Assert.True(editor.Apply(confirmLargeChange: true, downstreamIsClassifyLike: true).Success);

        var view = editor.RequireCurrentImage().Views[0];
        view.Cx += 80;
        view.Width = 20;
        var detect = editor.DetectLargeChange();
        Assert.True(detect.IsLargeChange);
        Assert.Contains("遺失標註", detect.Summary);

        var blocked = editor.Apply(confirmLargeChange: false, downstreamIsClassifyLike: true);
        Assert.False(blocked.Success);
        Assert.Contains(ViewChangeDetector.WarningMessage, blocked.Message);

        Assert.True(editor.Apply(confirmLargeChange: true, downstreamIsClassifyLike: true).Success);
        var small = editor.RequireCurrentImage().Views[0];
        small.Cx += 1;
        var afterSmall = editor.DetectLargeChange();
        Assert.False(afterSmall.IsLargeChange);
    }

    [Fact]
    public void ViewTags_AssignToggleAndDeleteDefinitionCleansReferences()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("視圖Tag");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("a.png", "a"u8.ToArray()) });
        var editorFlow = new FlowEditorState(project.Flow);
        var added = editorFlow.AddNode(ToolRegistry.ViewConverterTypeId, editorFlow.Document.Nodes[0].Id);
        Assert.True(added.Success, added.Message);
        project.Flow = editorFlow.Document;
        tmp.Session.SaveActiveProjectFlow();

        var nodeId = project.Flow.Nodes.First(n => n.TypeId == ToolRegistry.ViewConverterTypeId).Id;
        var document = tmp.Session.ViewConverters.LoadOrCreate(project, nodeId);
        var state = new ViewConverterEditorState(document);
        var imageId = project.Catalog.Images[0].Id;
        state.SetImageSize(imageId, 64, 48);
        state.EnsureImage(imageId);
        state.CurrentImageId = imageId;
        var viewId = state.RequireCurrentImage().Views[0].ViewId;
        var tag = tmp.Session.Tags.Add(project, TagKind.View, "刮痕視圖");

        Assert.True(state.ApplyViewTags([viewId], [tag.Id], project.Tags).Success);
        Assert.Contains(tag.Id, state.RequireCurrentImage().Views[0].ViewTagIds);
        Assert.True(state.ToggleViewTag([viewId], tag.Id, project.Tags).Success);
        Assert.DoesNotContain(tag.Id, state.RequireCurrentImage().Views[0].ViewTagIds);
        Assert.True(state.ApplyViewTags([viewId], [tag.Id], project.Tags).Success);
        tmp.Session.ViewConverters.Save(project.RootPath, state.Document);

        var deleted = tmp.Session.Tags.Delete(project, tag.Id);
        Assert.True(deleted.AffectedViewCount >= 1);
        var reloaded = tmp.Session.ViewConverters.PeekOrDefault(project.RootPath, nodeId);
        Assert.DoesNotContain(tag.Id, reloaded.Images[imageId].Views[0].ViewTagIds);
    }

    [Fact]
    public void Persistence_OldProjectWithoutViews_CreatesDefault_AndRejectsPathTraversal()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("舊視圖");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("a.png", "a"u8.ToArray()) });
        var flow = new FlowEditorState(project.Flow);
        flow.AddNode(ToolRegistry.ViewConverterTypeId, flow.Document.Nodes[0].Id);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();

        var viewsDir = Path.Combine(project.RootPath, StudioFormat.ViewsFolderName);
        if (Directory.Exists(viewsDir))
            Directory.Delete(viewsDir, recursive: true);

        tmp.Session.CloseCurrentProject();
        var reopened = tmp.Session.OpenProject(project.RootPath);
        var nodeId = reopened.Flow.Nodes.First(n => n.TypeId == ToolRegistry.ViewConverterTypeId).Id;
        var document = tmp.Session.ViewConverters.LoadOrCreate(reopened, nodeId);
        Assert.True(File.Exists(Path.Combine(reopened.RootPath, StudioFormat.ViewsFolderName, nodeId + StudioFormat.ViewFileSuffix)));
        Assert.NotEmpty(document.Images);
        Assert.All(document.Images.Values, s => Assert.NotEmpty(s.Views));

        var traversal = Assert.Throws<StudioException>(() =>
            ViewConverterService.DocumentPath(reopened.RootPath, "../secret"));
        Assert.Contains("路徑穿越", traversal.Message);
    }

    [Fact]
    public void VersionSnapshot_SavesAndRestoresViews_AndDeleteNodeCanUndoArchive()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("視圖版本");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("a.png", "a"u8.ToArray()) });
        var flow = new FlowEditorState(project.Flow);
        var added = flow.AddNode(ToolRegistry.ViewConverterTypeId, flow.Document.Nodes[0].Id);
        project.Flow = flow.Document;
        tmp.Session.SaveActiveProjectFlow();

        var nodeId = added.NodeId!;
        var document = tmp.Session.ViewConverters.LoadOrCreate(project, nodeId);
        var state = new ViewConverterEditorState(document);
        var imageId = project.Catalog.Images[0].Id;
        state.SetImageSize(imageId, 32, 24);
        state.EnsureImage(imageId);
        state.CurrentImageId = imageId;
        state.AddManualView(1, 1, 10, 10);
        tmp.Session.ViewConverters.Save(project.RootPath, state.Document);

        var version = tmp.Session.SaveActiveProjectVersion("含視圖");
        var snapshot = Path.Combine(project.RootPath, StudioFormat.VersionsFolderName, version.Id, StudioFormat.ViewsFolderName, nodeId + StudioFormat.ViewFileSuffix);
        Assert.True(File.Exists(snapshot));

        state.DeleteAllViews();
        tmp.Session.ViewConverters.Save(project.RootPath, state.Document);
        tmp.Session.RollbackActiveProject(version.Id);
        var reopened = tmp.Session.ReopenActiveProject();
        var restored = tmp.Session.ViewConverters.PeekOrDefault(reopened.RootPath, nodeId);
        Assert.True(restored.Images[imageId].Views.Count >= 2);

        var later = new FlowEditorState(reopened.Flow);
        later.DeleteNode(nodeId, FlowDeleteMode.DeleteSubtree);
        reopened.Flow = later.Document;
        tmp.Session.SaveActiveProjectFlow();
        Assert.False(File.Exists(Path.Combine(reopened.RootPath, StudioFormat.ViewsFolderName, nodeId + StudioFormat.ViewFileSuffix)));

        later.Undo();
        reopened.Flow = later.Document;
        tmp.Session.SaveActiveProjectFlow();
        Assert.True(File.Exists(Path.Combine(reopened.RootPath, StudioFormat.ViewsFolderName, nodeId + StudioFormat.ViewFileSuffix)));
    }

    private static ViewConverterEditorState CreateEditor(double width, double height)
    {
        var document = ViewConverterService.CreateEmpty("node1");
        var editor = new ViewConverterEditorState(document);
        editor.SetImageSize("img", width, height);
        editor.EnsureImage("img");
        editor.CurrentImageId = "img";
        return editor;
    }
}
