using Xunit;
using VzAiStudio.Core.Flow;

namespace VzAiStudio.SharedFlowTests;

/// <summary>流程卡單擊選取與拖曳、雙擊開啟內嵌工作區的共用測試。</summary>
public sealed class FlowCardInteractionTests
{
    [Theory]
    [InlineData("input")]
    [InlineData("view-converter")]
    [InlineData("segment")]
    [InlineData("paired-view")]
    [InlineData("paired-segment")]
    [InlineData("paired-detection")]
    public void SingleClick_SelectsAndDrags_WithoutOpeningWorkspace(string kind)
    {
        var (editor, id) = Create(kind);
        var gesture = new FlowCardInteraction();
        var pair = FlowPairing.FindPairForNode(editor.Document, id);
        var before = Snapshot(editor);
        var center = Center(editor, id);

        Assert.Equal(FlowCardPressAction.Selected, gesture.Press(editor, center.X, center.Y, 1));
        Assert.Equal(id, editor.SelectedNodeId);
        Assert.True(gesture.IsDragPending);
        Assert.False(gesture.IsDragging);

        // 微小移動不應讓卡片跳動。
        Assert.False(gesture.Move(editor, center.X + 1, center.Y + 1, true));
        Assert.Equal(before, Snapshot(editor));
        Assert.False(gesture.Move(editor, center.X + 40, center.Y + 30, false));
        Assert.Equal(before, Snapshot(editor));

        Assert.True(gesture.Move(editor, center.X + 40, center.Y + 30, true));
        Assert.True(gesture.IsDragging);
        var released = gesture.Release(editor);
        Assert.True(released.Handled);
        Assert.True(released.Edited);
        Assert.False(gesture.IsDragPending);
        Assert.False(gesture.IsDragging);

        foreach (var node in editor.Document.Nodes)
        {
            var old = before.Single(b => b.Id == node.Id);
            if (pair is not null && (node.Id == pair.ViewConverter.Id || node.Id == pair.Module.Id))
            {
                var vc = before.Single(b => b.Id == pair.ViewConverter.Id);
                var offset = node.Id == pair.Module.Id ? FlowLayoutMetrics.NodeWidth : 0;
                Assert.Equal(vc.X + offset + 40, node.X);
                Assert.Equal(vc.Y + 30, node.Y);
            }
            else if (node.Id == id)
            {
                Assert.Equal(old.X + 40, node.X);
                Assert.Equal(old.Y + 30, node.Y);
            }
            else
            {
                Assert.Equal(old.X, node.X);
                Assert.Equal(old.Y, node.Y);
            }
        }

        Assert.True(editor.Undo().Success);
        Assert.Equal(before, Snapshot(editor));
    }

    [Theory]
    [InlineData("input")]
    [InlineData("view-converter")]
    [InlineData("segment")]
    [InlineData("paired-view")]
    [InlineData("paired-segment")]
    [InlineData("paired-detection")]
    public void DoubleClick_OpensClickedNode_WithoutMovingOrLeavingDrag(string kind)
    {
        var (editor, id) = Create(kind);
        var gesture = new FlowCardInteraction();
        var before = Snapshot(editor);
        var center = Center(editor, id);

        Assert.Equal(FlowCardPressAction.Selected, gesture.Press(editor, center.X, center.Y, 1));
        Assert.Equal((true, false), gesture.Release(editor));
        Assert.False(gesture.IsDragPending);

        Assert.Equal(FlowCardPressAction.OpenWorkspace, gesture.Press(editor, center.X + 1, center.Y, 2));
        Assert.Equal(id, gesture.LastNodeId);
        Assert.Equal(id, editor.SelectedNodeId);
        Assert.False(gesture.IsDragPending);
        Assert.False(gesture.IsDragging);
        Assert.False(gesture.Move(editor, center.X + 80, center.Y + 80, true));
        Assert.Equal((false, false), gesture.Release(editor));
        Assert.Equal(before, Snapshot(editor));

        // 即使前一次按下未收到放開事件，雙擊也必須清除殘留拖曳。
        Assert.Equal(FlowCardPressAction.Selected, gesture.Press(editor, center.X, center.Y, 1));
        Assert.Equal(FlowCardPressAction.OpenWorkspace, gesture.Press(editor, center.X, center.Y, 2));
        Assert.False(gesture.IsDragPending);
        Assert.Equal(before, Snapshot(editor));
    }

    [Theory]
    [InlineData("segment", 1)]
    [InlineData("segment", 2)]
    [InlineData("paired-segment", 1)]
    [InlineData("paired-segment", 2)]
    public void ActionTarget_DoesNotSelectOpenOrDrag(string kind, int clickCount)
    {
        var (editor, id) = Create(kind);
        var gesture = new FlowCardInteraction();
        var input = FlowGraph.FindInputNode(editor.Document)!;
        editor.SelectedNodeId = input.Id;
        var before = Snapshot(editor);
        var center = Center(editor, id);

        Assert.Equal(FlowCardPressAction.Ignored, gesture.Press(editor, center.X, center.Y, clickCount, isAction: true));
        Assert.Equal(input.Id, editor.SelectedNodeId);
        Assert.False(gesture.IsDragPending);
        Assert.False(gesture.Move(editor, center.X + 50, center.Y + 50, true));
        Assert.Equal((false, false), gesture.Release(editor));
        Assert.Equal(before, Snapshot(editor));
    }

    [Fact]
    public void EmptyCanvasAndProjectChange_DoNotLeaveDragState()
    {
        var (editor, id) = Create("paired-segment");
        var gesture = new FlowCardInteraction();
        var center = Center(editor, id);

        gesture.Press(editor, center.X, center.Y, 1);
        var other = new FlowEditorState();
        var otherBefore = Snapshot(other);
        Assert.False(gesture.Move(other, center.X + 50, center.Y + 50, true));
        Assert.False(gesture.IsDragPending);
        Assert.Equal(otherBefore, Snapshot(other));

        gesture.Press(editor, center.X, center.Y, 1);
        Assert.Equal(FlowCardPressAction.Deselected, gesture.Press(editor, -10000, -10000, 1));
        Assert.Null(editor.SelectedNodeId);
        Assert.False(gesture.IsDragPending);
    }

    [Fact]
    public void MainWindow_OpensEmbeddedWorkspaceOnlyOnDoubleClick()
    {
        var main = Read("src", "VzAiStudio.App", "Views", "MainWindow.xaml.cs");
        var canvas = Read("src", "VzAiStudio.App", "Controls", "FlowCanvasControl.xaml.cs");

        Assert.Contains("FlowCanvas.NodeSelected += OnFlowCanvasNodeSelected;", main);
        Assert.DoesNotContain("FlowCanvas.NodeSelected += OnFlowNodeSelected;", main);
        Assert.Contains("FlowCanvas.NodeLeftClicked += OnFlowNodeLeftClicked;", main);
        Assert.Contains("FlowCanvas.RequestOpenShell += OnOpenNodeShell;", main);
        Assert.Contains("private void OnFlowCanvasNodeSelected(string nodeId) => _vm.SelectFlowNode(nodeId);", main);

        var open = Between(main, "private void OnFlowNodeLeftClicked(string nodeId)", "private SegmentationWorkspaceView?");
        Assert.Contains("OnFlowNodeSelected(nodeId);", open);
        Assert.Contains("ReturnToAnnotationStep()", open);
        Assert.DoesNotContain("OnOpenNodeShell", open);

        var embedded = Between(main, "private void OnFlowNodeSelected(string nodeId)", "private static bool IsEmbeddableModuleType");
        Assert.Contains("OnOpenViewConverter(node.Id)", embedded);
        Assert.Contains("OnOpenSegmentation(node.Id)", embedded);
        Assert.Contains("OnOpenJudgmentWorkbench(node.Id)", embedded);
        Assert.Contains("OnOpenNodeShell(node.Id)", embedded);
        Assert.DoesNotContain(".ShowDialog(", embedded);

        var cardPress = Between(canvas, "internal bool HandleCardPress(", "private void ReleaseCardCapture(");
        Assert.DoesNotContain("RequestOpenShell", cardPress);
        Assert.True(cardPress.IndexOf("FlowCanvas.ReleaseMouseCapture()", StringComparison.Ordinal) <
                    cardPress.IndexOf("NodeLeftClicked?.Invoke", StringComparison.Ordinal));

        // 連接埠、連線拖曳及右鍵選單保留原有入口。
        Assert.Contains("port.MouseLeftButtonDown += OnPortMouseDown;", canvas);
        Assert.Contains("RequestConnect?.Invoke(fromId, target.Id);", canvas);
        var right = Between(canvas, "private void OnCanvasRightClick(", "private void ");
        Assert.Contains("NodeSelected?.Invoke(node.Id);", right);
        Assert.Contains("RequestOpenShell?.Invoke(node.Id)", right);
        Assert.DoesNotContain("單擊切到", canvas);
    }

    private static (FlowEditorState Editor, string Id) Create(string kind)
    {
        var editor = new FlowEditorState();
        var input = FlowGraph.FindInputNode(editor.Document)!;
        string id = input.Id;
        if (kind != "input")
        {
            var type = kind switch
            {
                "view-converter" => ToolRegistry.ViewConverterTypeId,
                "paired-detection" => "detection",
                _ => "segment"
            };
            var added = editor.AddNode(type, input.Id);
            Assert.True(added.Success, added.Message);
            id = added.NodeId!;
            if (kind == "segment")
            {
                // 移除前置連線，建立獨立顯示的分割卡。
                editor.Document.Edges.RemoveAll(e => e.ToNodeId == added.NodeId);
                Assert.Null(FlowPairing.FindPairForNode(editor.Document, id));
            }
            if (kind == "paired-view")
                id = FlowPairing.FindPairForNode(editor.Document, id)!.ViewConverter.Id;
        }

        // 把各節點明確分開，避免測試依賴預設排版。
        for (int i = 0; i < editor.Document.Nodes.Count; i++)
        {
            editor.Document.Nodes[i].X = 40 + i * 500;
            editor.Document.Nodes[i].Y = 40;
        }
        foreach (var pair in FlowPairing.GetPairs(editor.Document))
        {
            pair.Module.X = pair.ViewConverter.X + FlowLayoutMetrics.NodeWidth;
            pair.Module.Y = pair.ViewConverter.Y;
        }
        return (editor, id);
    }

    private static (double X, double Y) Center(FlowEditorState editor, string id)
    {
        var n = FlowGraph.FindNode(editor.Document, id)!;
        var r = FlowPairing.GetVisualBounds(editor.Document, n);
        return (r.X + r.Width / 2, r.Y + r.Height / 2);
    }

    private static (string Id, double X, double Y)[] Snapshot(FlowEditorState editor) =>
        editor.Document.Nodes.Select(n => (n.Id, n.X, n.Y)).ToArray();

    private static string Read(params string[] parts)
    {
        var relative = Path.Combine(parts);
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate))
                return File.ReadAllText(candidate);
            dir = dir.Parent;
        }
        throw new FileNotFoundException(relative);
    }

    private static string Between(string source, string start, string end)
    {
        var a = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(a >= 0, start);
        var b = source.IndexOf(end, a + start.Length, StringComparison.Ordinal);
        if (b < 0)
            return source[a..];
        return source[a..b];
    }
}
