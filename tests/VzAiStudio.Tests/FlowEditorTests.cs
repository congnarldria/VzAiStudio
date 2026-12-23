using VzAiStudio.Core.Flow;

namespace VzAiStudio.Tests;

public sealed class FlowEditorTests
{
    [Fact]
    public void DefaultFlow_HasSingleInput_AndCannotDeleteOrBypassOrAcceptIncoming()
    {
        var editor = new FlowEditorState();
        Assert.Single(editor.Document.Nodes);
        var input = editor.Document.Nodes[0];
        Assert.Equal(ToolRegistry.InputTypeId, input.TypeId);

        var delete = editor.DeleteNode(input.Id, FlowDeleteMode.DisconnectDownstream);
        Assert.False(delete.Success);
        Assert.Contains("不可刪除", delete.Message);

        var bypass = editor.SetNodeEnabled(input.Id, false);
        Assert.False(bypass.Success);
        Assert.Contains("不可停用", bypass.Message);

        var addVc = editor.AddNode(ToolRegistry.ViewConverterTypeId, input.Id);
        Assert.True(addVc.Success, addVc.Message);
        var incoming = editor.Connect(addVc.NodeId!, input.Id);
        Assert.False(incoming.Success);
        Assert.Contains("輸入節點", incoming.Message);
    }

    [Fact]
    public void AddAlgorithm_AutoInsertsViewConverter_WhenUpstreamIsNotConverter()
    {
        var editor = new FlowEditorState();
        var input = editor.Document.Nodes[0];
        var result = editor.AddNode("segment", input.Id);
        Assert.True(result.Success, result.Message);
        Assert.Equal(2, result.CreatedNodeIds.Count);
        Assert.Contains(editor.Document.Nodes, n => n.TypeId == ToolRegistry.ViewConverterTypeId);
        Assert.Contains(editor.Document.Nodes, n => n.TypeId == "segment");

        var segment = editor.Document.Nodes.Single(n => n.TypeId == "segment");
        Assert.True(FlowGraph.HasPrecedingViewConverter(editor.Document, segment.Id));
        Assert.False(editor.Validate().HasErrors);
    }

    [Fact]
    public void AddAlgorithm_WithoutAutoInsert_IsRejectedWhenUpstreamIsNotConverter()
    {
        var editor = new FlowEditorState();
        var input = editor.Document.Nodes[0];
        var result = editor.AddNode("detection", input.Id, autoInsertViewConverter: false);
        Assert.False(result.Success);
        Assert.Contains("視圖轉換器", result.Message);
        Assert.Single(editor.Document.Nodes);
    }

    [Fact]
    public void Connect_AllowsBranchAndMerge_AndRejectsSkippingViewConverter()
    {
        var editor = new FlowEditorState();
        var input = editor.Document.Nodes[0];
        var vc = editor.AddNode(ToolRegistry.ViewConverterTypeId, input.Id);
        Assert.True(vc.Success, vc.Message);

        var seg = editor.AddNode("segment", vc.NodeId);
        var det = editor.AddNode("detection", vc.NodeId);
        Assert.True(seg.Success, seg.Message);
        Assert.True(det.Success, det.Message);
        Assert.Equal(2, FlowGraph.Outgoing(editor.Document, vc.NodeId!).Count);

        var skip = editor.Connect(input.Id, seg.NodeId!);
        Assert.False(skip.Success);

        var region = editor.AddNode(ToolRegistry.RegionCalcTypeId, vc.NodeId);
        Assert.True(region.Success, region.Message);
        var merge = editor.Connect(seg.NodeId!, region.NodeId!);
        Assert.True(merge.Success, merge.Message);
        Assert.True(FlowGraph.Incoming(editor.Document, region.NodeId!).Count >= 2);
    }

    [Fact]
    public void Integration_AlwaysKeepsInput_AndRejectsDisconnectingInput()
    {
        var editor = new FlowEditorState();
        var input = editor.Document.Nodes[0];
        var added = editor.AddNode(ToolRegistry.IntegrationTypeId, input.Id);
        Assert.True(added.Success, added.Message);
        Assert.True(FlowGraph.HasEdge(editor.Document, input.Id, added.NodeId!));

        var disconnect = editor.Disconnect(input.Id, added.NodeId!);
        Assert.False(disconnect.Success);
        Assert.Contains("不可取消", disconnect.Message);

        var vc = editor.AddNode(ToolRegistry.ViewConverterTypeId, input.Id);
        var classify = editor.AddNode("classify", vc.NodeId);
        var scope = editor.SetIntegrationScope(added.NodeId!, [classify.NodeId!]);
        Assert.True(scope.Success, scope.Message);
        Assert.True(FlowGraph.HasEdge(editor.Document, input.Id, added.NodeId!));
        Assert.True(FlowGraph.HasEdge(editor.Document, classify.NodeId!, added.NodeId!));

        var removeInput = editor.SetIntegrationScope(added.NodeId!, [classify.NodeId!]);
        Assert.True(removeInput.Success, removeInput.Message);
        Assert.True(FlowGraph.HasEdge(editor.Document, input.Id, added.NodeId!));
    }

    [Fact]
    public void Connect_RejectsCyclesSelfLoopAndDuplicateEdges()
    {
        var editor = new FlowEditorState();
        var input = editor.Document.Nodes[0];
        var vc1 = editor.AddNode(ToolRegistry.ViewConverterTypeId, input.Id);
        var seg = editor.AddNode("segment", vc1.NodeId);
        var vc2 = editor.AddNode(ToolRegistry.ViewConverterTypeId, seg.NodeId);
        Assert.True(vc2.Success, vc2.Message);

        var self = editor.Connect(vc1.NodeId!, vc1.NodeId!);
        Assert.False(self.Success);
        Assert.Contains("自環", self.Message);

        var duplicate = editor.Connect(input.Id, vc1.NodeId!);
        Assert.False(duplicate.Success);
        Assert.Contains("重複", duplicate.Message);

        var cycle = editor.Connect(vc2.NodeId!, vc1.NodeId!);
        Assert.False(cycle.Success);
        Assert.Contains("循環", cycle.Message);

        var longCycle = editor.Connect(seg.NodeId!, input.Id);
        Assert.False(longCycle.Success);
    }

    [Fact]
    public void Delete_DisconnectVsSubtree_AndUndoRedoRestoresSequence()
    {
        var editor = new FlowEditorState();
        var input = editor.Document.Nodes[0];
        var vc = editor.AddNode(ToolRegistry.ViewConverterTypeId, input.Id);
        var seg = editor.AddNode("segment", vc.NodeId);
        Assert.True(seg.Success, seg.Message);

        var disconnectVc = editor.DeleteNode(vc.NodeId!, FlowDeleteMode.DisconnectDownstream);
        Assert.False(disconnectVc.Success);
        Assert.Contains("視圖轉換器", disconnectVc.Message);

        var subtree = editor.DeleteNode(vc.NodeId!, FlowDeleteMode.DeleteSubtree);
        Assert.True(subtree.Success, subtree.Message);
        Assert.Single(editor.Document.Nodes);

        Assert.True(editor.Undo().Success);
        Assert.Equal(3, editor.Document.Nodes.Count);
        Assert.True(editor.Undo().Success);
        Assert.True(editor.Redo().Success);
        Assert.Contains(editor.Document.Nodes, n => n.TypeId == "segment");
    }

    [Fact]
    public void RenameNotesBypassAndAttachedCapabilityRules()
    {
        var editor = new FlowEditorState();
        var input = editor.Document.Nodes[0];
        var vc = editor.AddNode(ToolRegistry.ViewConverterTypeId, input.Id);
        var seg = editor.AddNode("segment", vc.NodeId);

        var empty = editor.RenameNode(seg.NodeId!, "   ");
        Assert.False(empty.Success);

        var renamed = editor.RenameNode(seg.NodeId!, "  正面刮傷分割  ");
        Assert.True(renamed.Success, renamed.Message);
        Assert.Equal("正面刮傷分割", FlowGraph.FindNode(editor.Document, seg.NodeId!)!.DisplayName);

        Assert.True(editor.SetNodeNotes(seg.NodeId!, "  正面  ").Success);
        Assert.Equal("正面", FlowGraph.FindNode(editor.Document, seg.NodeId!)!.Notes);
        Assert.True(editor.SetNodeEnabled(seg.NodeId!, false).Success);
        Assert.False(FlowGraph.FindNode(editor.Document, seg.NodeId!)!.Enabled);

        var attached = editor.AddNode(ToolRegistry.SmartLabelTypeId, input.Id);
        Assert.False(attached.Success);
        Assert.Contains("附屬能力", attached.Message);
        var agent = editor.AddNode(ToolRegistry.AiAgentTypeId, input.Id);
        Assert.False(agent.Success);
    }

    [Fact]
    public void TopologyAndAutoLayout_AreStableAndDoNotOverlap()
    {
        var editor = new FlowEditorState();
        var input = editor.Document.Nodes[0];
        var vc = editor.AddNode(ToolRegistry.ViewConverterTypeId, input.Id);
        editor.AddNode("segment", vc.NodeId);
        editor.AddNode("detection", vc.NodeId);
        editor.AddNode(ToolRegistry.IntegrationTypeId, input.Id);

        var sort = editor.TopologicalSort();
        Assert.True(sort.Success, sort.Message);
        Assert.Equal(editor.Document.Nodes.Count, sort.Order.Count);
        Assert.Equal(input.Id, sort.Order[0]);

        Assert.True(editor.AutoLayout().Success);
        Assert.False(FlowLayoutEngine.HasOverlappingNodes(editor.Document));

        var first = editor.Document.Nodes.Select(n => (n.Id, n.X, n.Y)).ToList();
        Assert.True(editor.AutoLayout().Success);
        var second = editor.Document.Nodes.Select(n => (n.Id, n.X, n.Y)).ToList();
        Assert.Equal(first, second);

        var inputNode = FlowGraph.FindInputNode(editor.Document)!;
        Assert.True(editor.Document.Nodes.Where(n => n.Id != inputNode.Id).All(n => n.X > inputNode.X));
    }

    [Fact]
    public void Validator_ReportsDuplicateNamesAndMissingConverter()
    {
        var editor = new FlowEditorState();
        var input = editor.Document.Nodes[0];
        var vc = editor.AddNode(ToolRegistry.ViewConverterTypeId, input.Id);
        var a = editor.AddNode("segment", vc.NodeId);
        var b = editor.AddNode("classify", vc.NodeId);
        editor.RenameNode(a.NodeId!, "同名");
        editor.RenameNode(b.NodeId!, "同名");
        var report = editor.Validate();
        Assert.Contains(report.Issues, i => i.Code == "duplicate-name");

        var broken = FlowGraph.Clone(editor.Document);
        broken.Edges.RemoveAll(e => e.ToNodeId == a.NodeId);
        var brokenReport = FlowValidator.Validate(broken);
        Assert.Contains(brokenReport.Issues, i => i.Code == "missing-view-converter");
        Assert.Contains(brokenReport.Issues, i => i.Code == "isolated-node");
    }
}
