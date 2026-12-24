using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Services;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>
/// 流程畫布拖曳不再把座標夾在 8 以上，節點可以移到負座標；
/// 這裡確認負座標在移動、Undo/Redo 與儲存／重新載入後都能正確保留。
/// </summary>
public sealed class FlowNodeNegativeCoordinateTests
{
    [Fact]
    public void MoveNode_AllowsNegativeCoordinates_AndUndoRedoRestores()
    {
        var editor = new FlowEditorState();
        var input = editor.Document.Nodes[0];
        var originX = input.X;
        var originY = input.Y;

        // 模擬把輸入節點往左上拖到負座標
        Assert.True(editor.MoveNode(input.Id, -48, -12).Success);
        Assert.Equal(-48, input.X);
        Assert.Equal(-12, input.Y);

        // Undo/Redo 會換成還原後的文件複本，需重新取得節點參考
        Assert.True(editor.Undo().Success);
        input = FlowGraph.FindNode(editor.Document, input.Id)!;
        Assert.Equal(originX, input.X);
        Assert.Equal(originY, input.Y);

        Assert.True(editor.Redo().Success);
        input = FlowGraph.FindNode(editor.Document, input.Id)!;
        Assert.Equal(-48, input.X);
        Assert.Equal(-12, input.Y);
    }

    [Fact]
    public void Normalize_KeepsNegativeCoordinates()
    {
        var editor = new FlowEditorState();
        var input = editor.Document.Nodes[0];
        editor.MoveNode(input.Id, -30, -5);

        FlowGraph.Normalize(editor.Document);

        Assert.Equal(-30, input.X);
        Assert.Equal(-5, input.Y);
    }

    [Fact]
    public void SaveAndReload_PreservesNegativeCoordinates()
    {
        using var tmp = new TempWorkspace();
        tmp.CreateWorkspaceFolder();
        var project = tmp.Session.CreateProject("負座標流程");
        var editor = new FlowEditorState(project.Flow);
        var input = editor.Document.Nodes[0];
        Assert.True(editor.MoveNode(input.Id, -64, -20).Success);
        project.Flow = editor.Document;
        tmp.Session.SaveActiveProjectFlow();

        tmp.Session.CloseCurrentProject();
        var reopened = tmp.Session.OpenProject(project.RootPath);
        var reloadedInput = FlowGraph.FindInputNode(reopened.Flow)!;
        Assert.Equal(-64, reloadedInput.X);
        Assert.Equal(-20, reloadedInput.Y);
        // 其他節點與連線不受影響
        Assert.Equal(project.Flow.Edges.Count, reopened.Flow.Edges.Count);
    }
}
