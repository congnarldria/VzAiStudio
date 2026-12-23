using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Services;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

public sealed class FlowPersistenceAndVersionTests
{
    [Fact]
    public void NewProject_WritesDefaultFlowFile()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("流程專案");
        var path = Path.Combine(project.RootPath, StudioFormat.FlowFileName);
        Assert.True(File.Exists(path));
        Assert.Single(project.Flow.Nodes);
        Assert.Equal(ToolRegistry.InputTypeId, project.Flow.Nodes[0].TypeId);
    }

    [Fact]
    public void OldProjectWithoutFlowFile_OpensAndCreatesDefaultInputFlow()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("舊專案");
        var flowPath = Path.Combine(project.RootPath, StudioFormat.FlowFileName);
        File.Delete(flowPath);
        Assert.False(File.Exists(flowPath));

        tmp.Session.CloseCurrentProject();
        var reopened = tmp.Session.OpenProject(project.RootPath);
        Assert.True(File.Exists(flowPath));
        Assert.Single(reopened.Flow.Nodes);
        Assert.Equal("輸入", reopened.Flow.Nodes[0].DisplayName);
        Assert.Empty(reopened.Catalog.Images);
    }

    [Fact]
    public void SaveAndReload_PreservesNodesEdgesAndCoordinates()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("持久化");
        var editor = new FlowEditorState(project.Flow);
        var input = editor.Document.Nodes[0];
        var added = editor.AddNode("ocr", input.Id);
        Assert.True(added.Success, added.Message);
        editor.MoveNode(added.NodeId!, 420, 160);
        editor.RenameNode(added.NodeId!, "序號字元");
        project.Flow = editor.Document;
        tmp.Session.SaveActiveProjectFlow();

        tmp.Session.CloseCurrentProject();
        var reopened = tmp.Session.OpenProject(project.RootPath);
        Assert.Contains(reopened.Flow.Nodes, n => n.DisplayName == "序號字元" && Math.Abs(n.X - 420) < 0.01);
        Assert.Contains(reopened.Flow.Nodes, n => n.TypeId == ToolRegistry.ViewConverterTypeId);
        Assert.True(reopened.Flow.Edges.Count >= 2);
    }

    [Fact]
    public void VersionSnapshotAndRollback_PreserveFlowGraph()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("流程版本");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("a.png", "a"u8.ToArray()) });

        var editor = new FlowEditorState(project.Flow);
        var added = editor.AddNode("segment", editor.Document.Nodes[0].Id);
        Assert.True(added.Success, added.Message);
        project.Flow = editor.Document;
        tmp.Session.SaveActiveProjectFlow();

        var version = tmp.Session.SaveActiveProjectVersion("含分割節點");
        Assert.True(File.Exists(Path.Combine(project.RootPath, StudioFormat.VersionsFolderName, version.Id, StudioFormat.VersionFlowFileName)));

        var later = new FlowEditorState(project.Flow);
        later.AddNode("classify", later.Document.Nodes.First(n => n.TypeId == ToolRegistry.ViewConverterTypeId).Id);
        project.Flow = later.Document;
        tmp.Session.SaveActiveProjectFlow();
        Assert.Contains(project.Flow.Nodes, n => n.TypeId == "classify");

        tmp.Session.RollbackActiveProject(version.Id);
        Assert.Contains(tmp.Session.ActiveProject!.Flow.Nodes, n => n.TypeId == "classify");

        var reopened = tmp.Session.ReopenActiveProject();
        Assert.Contains(reopened.Flow.Nodes, n => n.TypeId == "segment");
        Assert.DoesNotContain(reopened.Flow.Nodes, n => n.TypeId == "classify");
    }

    [Fact]
    public void OldVersionWithoutFlowSnapshot_RestoresDefaultFlowOnReopen()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("舊版本流程");
        tmp.Session.ImportImages(new[] { tmp.WriteDummyImage("b.png", "b"u8.ToArray()) });
        var version = tmp.Session.SaveActiveProjectVersion("舊快照");

        var versionFlow = Path.Combine(project.RootPath, StudioFormat.VersionsFolderName, version.Id, StudioFormat.VersionFlowFileName);
        File.Delete(versionFlow);

        var editor = new FlowEditorState(project.Flow);
        editor.AddNode("detection", editor.Document.Nodes[0].Id);
        project.Flow = editor.Document;
        tmp.Session.SaveActiveProjectFlow();

        tmp.Session.RollbackActiveProject(version.Id);
        var reopened = tmp.Session.ReopenActiveProject();
        Assert.Single(reopened.Flow.Nodes);
        Assert.Equal(ToolRegistry.InputTypeId, reopened.Flow.Nodes[0].TypeId);
    }
}
