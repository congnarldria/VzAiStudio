using System.Text.Json;
using VzAiStudio.Core.Flow;
using Xunit;

namespace VzAiStudio.Tests;

public sealed class FlowPairingTests
{
    [Fact]
    public void AllRequiresViewConverterModules_FormOneToOnePairs()
    {
        var moduleTypes = ToolRegistry.FlowNodeTypes
            .Where(t => t.RequiresPrecedingViewConverter)
            .ToList();

        Assert.NotEmpty(moduleTypes);

        foreach (var desc in moduleTypes)
        {
            var editor = new FlowEditorState();
            var input = FlowGraph.FindInputNode(editor.Document)!;
            var added = editor.AddNode(desc.TypeId, input.Id);
            Assert.True(added.Success, $"{desc.TypeId}: {added.Message}");
            Assert.Equal(2, added.CreatedNodeIds.Count);

            var pairs = FlowPairing.GetPairs(editor.Document);
            Assert.Single(pairs);
            Assert.Equal(ToolRegistry.ViewConverterTypeId, pairs[0].ViewConverter.TypeId);
            Assert.Equal(desc.TypeId, pairs[0].Module.TypeId);
            Assert.True(FlowPairing.IsPairViewConverter(editor.Document, pairs[0].ViewConverter.Id));
            Assert.True(FlowPairing.IsPairModule(editor.Document, pairs[0].Module.Id));

            // 新建配對模組應緊貼在視圖轉換器右側
            Assert.Equal(pairs[0].ViewConverter.X + FlowLayoutMetrics.NodeWidth, pairs[0].Module.X);
            Assert.Equal(pairs[0].ViewConverter.Y, pairs[0].Module.Y);

            // 單次 Undo 應同時移除視圖轉換器與模組
            Assert.True(editor.Undo().Success);
            Assert.Single(editor.Document.Nodes);
            Assert.Equal(ToolRegistry.InputTypeId, editor.Document.Nodes[0].TypeId);
        }
    }

    [Fact]
    public void OneToManyBranch_DoesNotPair()
    {
        var editor = new FlowEditorState();
        var input = FlowGraph.FindInputNode(editor.Document)!;
        var vc = editor.AddNode(ToolRegistry.ViewConverterTypeId, input.Id);
        Assert.True(vc.Success);

        var seg = editor.AddNode("segment", vc.NodeId);
        Assert.True(seg.Success);
        Assert.Single(FlowPairing.GetPairs(editor.Document));

        // 再從同一個視圖轉換器分支出檢測，應自動退回獨立節點
        var det = editor.AddNode("detection", vc.NodeId);
        Assert.True(det.Success);

        Assert.Empty(FlowPairing.GetPairs(editor.Document));
        Assert.Equal(4, FlowPairing.GetStandaloneNodes(editor.Document).Count);
        Assert.Null(FlowPairing.FindPairForNode(editor.Document, vc.NodeId));
        Assert.Null(FlowPairing.FindPairForNode(editor.Document, seg.NodeId));
        Assert.Null(FlowPairing.FindPairForNode(editor.Document, det.NodeId));
    }

    [Fact]
    public void MultiInputRegionCalc_DoesNotPair()
    {
        var editor = new FlowEditorState();
        var input = FlowGraph.FindInputNode(editor.Document)!;
        var vc1 = editor.AddNode(ToolRegistry.ViewConverterTypeId, input.Id);
        var vc2 = editor.AddNode(ToolRegistry.ViewConverterTypeId, input.Id);
        Assert.True(vc1.Success && vc2.Success);

        var region = editor.AddNode("region-calc", vc1.NodeId);
        Assert.True(region.Success);
        Assert.Single(FlowPairing.GetPairs(editor.Document));

        // 接上第二個視圖轉換器作為多輸入後，不再合體
        var link2 = editor.Connect(vc2.NodeId!, region.NodeId!);
        Assert.True(link2.Success, link2.Message);

        Assert.Empty(FlowPairing.GetPairs(editor.Document));
        Assert.Null(FlowPairing.FindPairForNode(editor.Document, region.NodeId));
    }

    [Fact]
    public void StandaloneViewConverter_Input_And_Integration_DoNotPair()
    {
        var editor = new FlowEditorState();
        var input = FlowGraph.FindInputNode(editor.Document)!;
        var vc = editor.AddNode(ToolRegistry.ViewConverterTypeId, input.Id);
        var integ = editor.AddNode(ToolRegistry.IntegrationTypeId, input.Id, integrationUpstreamIds: new[] { input.Id, vc.NodeId! });
        Assert.True(vc.Success && integ.Success);

        Assert.Empty(FlowPairing.GetPairs(editor.Document));
        Assert.Equal(3, FlowPairing.GetStandaloneNodes(editor.Document).Count);
    }

    [Fact]
    public void LegacyTestFlowStructure_PairsAutomaticallyWithoutMutatingDocumentOrFile()
    {
        var doc = new FlowDocument
        {
            Format = "vzflow",
            FormatVersion = 1,
            Nodes =
            {
                new FlowNodeRecord { Id = "1a51955fc6a843e6a7f72f2afb8905d0", TypeId = "input", DisplayName = "輸入", X = 36, Y = 28 },
                new FlowNodeRecord { Id = "a1660e5a6e3b463795abb1a129ebb438", TypeId = "view-converter", DisplayName = "視圖轉換", X = 300, Y = 28 },
                new FlowNodeRecord { Id = "ccf15ec8963e4b41b4cdcbfa6a36933a", TypeId = "segment", DisplayName = "分割", X = 564, Y = 28 },
                new FlowNodeRecord { Id = "674a6247f82f49fcaca8e0e9a8703705", TypeId = "view-converter", DisplayName = "視圖轉換 2", X = 828, Y = 28 },
                new FlowNodeRecord { Id = "885bf78581e8470eb8d740b02833c034", TypeId = "segment", DisplayName = "分割 2", X = 1092, Y = 28 },
            },
            Edges =
            {
                new FlowEdgeRecord { Id = "e1", FromNodeId = "1a51955fc6a843e6a7f72f2afb8905d0", ToNodeId = "a1660e5a6e3b463795abb1a129ebb438" },
                new FlowEdgeRecord { Id = "e2", FromNodeId = "a1660e5a6e3b463795abb1a129ebb438", ToNodeId = "ccf15ec8963e4b41b4cdcbfa6a36933a" },
                new FlowEdgeRecord { Id = "e3", FromNodeId = "ccf15ec8963e4b41b4cdcbfa6a36933a", ToNodeId = "674a6247f82f49fcaca8e0e9a8703705" },
                new FlowEdgeRecord { Id = "e4", FromNodeId = "674a6247f82f49fcaca8e0e9a8703705", ToNodeId = "885bf78581e8470eb8d740b02833c034" },
            }
        };

        var beforeJson = JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true });

        var pairs = FlowPairing.GetPairs(doc);
        Assert.Equal(2, pairs.Count);
        Assert.Equal("a1660e5a6e3b463795abb1a129ebb438", pairs[0].ViewConverter.Id);
        Assert.Equal("ccf15ec8963e4b41b4cdcbfa6a36933a", pairs[0].Module.Id);
        Assert.Equal("674a6247f82f49fcaca8e0e9a8703705", pairs[1].ViewConverter.Id);
        Assert.Equal("885bf78581e8470eb8d740b02833c034", pairs[1].Module.Id);

        // 視覺外框緊貼左半右側，且內部邊被標記隱藏、跨組邊保留
        var seg1Visual = FlowPairing.GetVisualBounds(doc, pairs[0].Module);
        Assert.Equal(300 + FlowLayoutMetrics.NodeWidth, seg1Visual.X);
        Assert.Equal(28, seg1Visual.Y);
        Assert.True(FlowPairing.IsInternalPairEdge(doc, doc.Edges[1]));
        Assert.False(FlowPairing.IsInternalPairEdge(doc, doc.Edges[2]));
        Assert.True(FlowPairing.IsInternalPairEdge(doc, doc.Edges[3]));

        // 純查詢完全不修改原文件（ID、座標、邊全數不變）
        var afterJson = JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true });
        Assert.Equal(beforeJson, afterJson);
    }

    [Fact]
    public void MoveNodes_SupportsNegativeCoordinates_AndSingleUndoRedo()
    {
        var editor = new FlowEditorState();
        var input = FlowGraph.FindInputNode(editor.Document)!;
        var added = editor.AddNode("segment", input.Id);
        Assert.True(added.Success);

        var pair = FlowPairing.FindPairForNode(editor.Document, added.NodeId)!;
        var origVcX = pair.ViewConverter.X;
        var origVcY = pair.ViewConverter.Y;
        var origModX = pair.Module.X;
        var origModY = pair.Module.Y;

        var move = editor.MoveNodes(new[]
        {
            (pair.ViewConverter.Id, -120.0, -35.0),
            (pair.Module.Id, -120.0 + FlowLayoutMetrics.NodeWidth, -35.0)
        });
        Assert.True(move.Success, move.Message);

        Assert.Equal(-120.0, FlowGraph.FindNode(editor.Document, pair.ViewConverter.Id)!.X);
        Assert.Equal(-35.0, FlowGraph.FindNode(editor.Document, pair.ViewConverter.Id)!.Y);
        Assert.Equal(-120.0 + FlowLayoutMetrics.NodeWidth, FlowGraph.FindNode(editor.Document, pair.Module.Id)!.X);
        Assert.Equal(-35.0, FlowGraph.FindNode(editor.Document, pair.Module.Id)!.Y);

        // 單筆 Undo 一次還原兩個節點
        Assert.True(editor.Undo().Success);
        Assert.Equal(origVcX, FlowGraph.FindNode(editor.Document, pair.ViewConverter.Id)!.X);
        Assert.Equal(origVcY, FlowGraph.FindNode(editor.Document, pair.ViewConverter.Id)!.Y);
        Assert.Equal(origModX, FlowGraph.FindNode(editor.Document, pair.Module.Id)!.X);
        Assert.Equal(origModY, FlowGraph.FindNode(editor.Document, pair.Module.Id)!.Y);

        // Redo 一次重做兩個節點
        Assert.True(editor.Redo().Success);
        Assert.Equal(-120.0, FlowGraph.FindNode(editor.Document, pair.ViewConverter.Id)!.X);
        Assert.Equal(-120.0 + FlowLayoutMetrics.NodeWidth, FlowGraph.FindNode(editor.Document, pair.Module.Id)!.X);
    }

    [Fact]
    public void AutoLayout_PlacesPairsAdjacent_WithProperLayerGapAndNoOverlap()
    {
        var editor = new FlowEditorState();
        var input = FlowGraph.FindInputNode(editor.Document)!;
        var seg1 = editor.AddNode("segment", input.Id);
        var seg2 = editor.AddNode("segment", seg1.NodeId);
        Assert.True(seg1.Success && seg2.Success);

        Assert.True(editor.AutoLayout().Success);
        Assert.False(FlowLayoutEngine.HasOverlappingNodes(editor.Document));

        var inputNode = FlowGraph.FindInputNode(editor.Document)!;
        var pair1 = FlowPairing.FindPairForNode(editor.Document, seg1.NodeId)!;
        var pair2 = FlowPairing.FindPairForNode(editor.Document, seg2.NodeId)!;

        Assert.Equal(FlowLayoutMetrics.OriginX, inputNode.X);
        Assert.Equal(inputNode.X + FlowLayoutMetrics.NodeWidth + FlowLayoutMetrics.LayerGapX, pair1.ViewConverter.X);
        Assert.Equal(pair1.ViewConverter.X + FlowLayoutMetrics.NodeWidth, pair1.Module.X);
        Assert.Equal(pair1.ViewConverter.Y, pair1.Module.Y);

        // 第二組應從第一組合體右緣往右留 LayerGapX
        Assert.Equal(pair1.ViewConverter.X + FlowLayoutMetrics.NodeWidth * 2 + FlowLayoutMetrics.LayerGapX, pair2.ViewConverter.X);
        Assert.Equal(pair2.ViewConverter.X + FlowLayoutMetrics.NodeWidth, pair2.Module.X);
        Assert.Equal(pair2.ViewConverter.Y, pair2.Module.Y);

        // 重複自動排版結果應穩定一致
        var first = editor.Document.Nodes.Select(n => (n.Id, n.X, n.Y)).ToList();
        Assert.True(editor.AutoLayout().Success);
        var second = editor.Document.Nodes.Select(n => (n.Id, n.X, n.Y)).ToList();
        Assert.Equal(first, second);
    }

    [Fact]
    public void DeletePair_And_SingleDelete_RespectFlowValidatorRules()
    {
        var editor = new FlowEditorState();
        var input = FlowGraph.FindInputNode(editor.Document)!;
        var seg1 = editor.AddNode("segment", input.Id);
        var seg2 = editor.AddNode("segment", seg1.NodeId);
        Assert.True(seg1.Success && seg2.Success);

        var pair1 = FlowPairing.FindPairForNode(editor.Document, seg1.NodeId)!;
        var pair2 = FlowPairing.FindPairForNode(editor.Document, seg2.NodeId)!;

        // 單刪視圖轉換器並選擇斷開下游：會留下缺少前置視圖的分割，應拒絕
        var singleDeleteVc = editor.DeleteNode(pair2.ViewConverter.Id, FlowDeleteMode.DisconnectDownstream);
        Assert.False(singleDeleteVc.Success);

        // 刪除末端整組（視圖2 + 分割2）應成功且單筆 Undo 一次還原
        var delPair2 = editor.DeletePair(pair2.Module.Id, FlowDeleteMode.DisconnectDownstream);
        Assert.True(delPair2.Success, delPair2.Message);
        Assert.Equal(3, editor.Document.Nodes.Count);
        Assert.True(editor.Undo().Success);
        Assert.Equal(5, editor.Document.Nodes.Count);

        // 刪除中間整組（視圖1 + 分割1）時若選斷開下游，因會留下孤立的組2，應拒絕
        var delPair1Disconnect = editor.DeletePair(pair1.ViewConverter.Id, FlowDeleteMode.DisconnectDownstream);
        Assert.False(delPair1Disconnect.Success);

        // 刪除中間整組並選 DeleteSubtree 應一併移除下游並只留輸入節點
        var delPair1Subtree = editor.DeletePair(pair1.ViewConverter.Id, FlowDeleteMode.DeleteSubtree);
        Assert.True(delPair1Subtree.Success, delPair1Subtree.Message);
        Assert.Single(editor.Document.Nodes);
        Assert.Equal(ToolRegistry.InputTypeId, editor.Document.Nodes[0].TypeId);
    }
}
