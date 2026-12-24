namespace VzAiStudio.Core.Flow;

/// <summary>
/// 流程畫布上的視覺外框（邏輯座標）。
/// </summary>
public readonly record struct FlowNodeVisualRect(double X, double Y, double Width, double Height);

/// <summary>
/// 依流程拓撲推導出的「視圖轉換器 ＋ AI 模組」成對物件。
/// 不改變 flow.vzflow.json 格式，既有舊專案載入後即可自動以合體方式呈現。
/// </summary>
public sealed record FlowNodePair(FlowNodeRecord ViewConverter, FlowNodeRecord Module)
{
    public double X => ViewConverter.X;
    public double Y => ViewConverter.Y;
    public double Width => FlowLayoutMetrics.NodeWidth * 2;
    public double Height => FlowLayoutMetrics.NodeHeight;
}

/// <summary>
/// 成對節點拓撲推導與視覺外框計算（純函式，不修改 FlowDocument）。
/// 判定條件：V 為視圖轉換器、M 為需要前置視圖轉換器的演算法／工具、存在 V → M 邊、
/// V 剛好只有 1 條出邊、且 M 剛好只有 1 條入邊。
/// 一對多分枝、多輸入區域計算或獨立視圖轉換器皆自然退回獨立節點。
/// </summary>
public static class FlowPairing
{
    public static IReadOnlyList<FlowNodePair> GetPairs(FlowDocument document)
    {
        var pairs = new List<FlowNodePair>();
        var usedModuleIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var node in document.Nodes)
        {
            if (!IsViewConverter(node))
                continue;

            var outgoing = FlowGraph.Outgoing(document, node.Id);
            if (outgoing.Count != 1)
                continue;

            var target = FlowGraph.FindNode(document, outgoing[0].ToNodeId);
            if (target is null)
                continue;

            if (!RequiresViewConverter(target))
                continue;

            var incoming = FlowGraph.Incoming(document, target.Id);
            if (incoming.Count != 1)
                continue;

            if (!string.Equals(incoming[0].FromNodeId, node.Id, StringComparison.OrdinalIgnoreCase))
                continue;

            if (usedModuleIds.Add(target.Id))
                pairs.Add(new FlowNodePair(node, target));
        }

        return pairs;
    }

    public static IReadOnlyList<FlowNodeRecord> GetStandaloneNodes(FlowDocument document)
    {
        var pairs = GetPairs(document);
        var pairedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in pairs)
        {
            pairedIds.Add(pair.ViewConverter.Id);
            pairedIds.Add(pair.Module.Id);
        }

        return document.Nodes.Where(n => !pairedIds.Contains(n.Id)).ToList();
    }

    public static FlowNodePair? FindPairForNode(FlowDocument document, string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
            return null;

        var node = FlowGraph.FindNode(document, nodeId);
        if (node is null)
            return null;

        if (IsViewConverter(node))
        {
            var outgoing = FlowGraph.Outgoing(document, node.Id);
            if (outgoing.Count != 1)
                return null;
            var target = FlowGraph.FindNode(document, outgoing[0].ToNodeId);
            if (target is null || !RequiresViewConverter(target))
                return null;
            var incoming = FlowGraph.Incoming(document, target.Id);
            if (incoming.Count != 1 || !string.Equals(incoming[0].FromNodeId, node.Id, StringComparison.OrdinalIgnoreCase))
                return null;
            return new FlowNodePair(node, target);
        }

        if (RequiresViewConverter(node))
        {
            var incoming = FlowGraph.Incoming(document, node.Id);
            if (incoming.Count != 1)
                return null;
            var source = FlowGraph.FindNode(document, incoming[0].FromNodeId);
            if (source is null || !IsViewConverter(source))
                return null;
            var outgoing = FlowGraph.Outgoing(document, source.Id);
            if (outgoing.Count != 1 || !string.Equals(outgoing[0].ToNodeId, node.Id, StringComparison.OrdinalIgnoreCase))
                return null;
            return new FlowNodePair(source, node);
        }

        return null;
    }

    public static bool IsPairViewConverter(FlowDocument document, string? nodeId)
    {
        var pair = FindPairForNode(document, nodeId);
        return pair is not null && string.Equals(pair.ViewConverter.Id, nodeId, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsPairModule(FlowDocument document, string? nodeId)
    {
        var pair = FindPairForNode(document, nodeId);
        return pair is not null && string.Equals(pair.Module.Id, nodeId, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsInternalPairEdge(FlowDocument document, FlowEdgeRecord edge)
    {
        var pair = FindPairForNode(document, edge.FromNodeId);
        return pair is not null &&
               string.Equals(pair.ViewConverter.Id, edge.FromNodeId, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(pair.Module.Id, edge.ToNodeId, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 取得節點在畫布上的視覺外框。若屬成對右半（AI 模組），視覺位置一律緊貼左半視圖轉換器右側，
    /// 藉此在不改動舊專案 flow.vzflow.json 座標的前提下呈現合體外觀。
    /// </summary>
    public static FlowNodeVisualRect GetVisualBounds(FlowDocument document, FlowNodeRecord node)
    {
        var pair = FindPairForNode(document, node.Id);
        if (pair is null)
            return new FlowNodeVisualRect(node.X, node.Y, FlowLayoutMetrics.NodeWidth, FlowLayoutMetrics.NodeHeight);

        if (string.Equals(pair.ViewConverter.Id, node.Id, StringComparison.OrdinalIgnoreCase))
            return new FlowNodeVisualRect(pair.X, pair.Y, FlowLayoutMetrics.NodeWidth, FlowLayoutMetrics.NodeHeight);

        return new FlowNodeVisualRect(pair.X + FlowLayoutMetrics.NodeWidth, pair.Y, FlowLayoutMetrics.NodeWidth, FlowLayoutMetrics.NodeHeight);
    }

    public static FlowNodeVisualRect GetGroupBounds(FlowNodePair pair) =>
        new(pair.X, pair.Y, pair.Width, pair.Height);

    private static bool IsViewConverter(FlowNodeRecord node) =>
        string.Equals(node.TypeId, ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase);

    private static bool RequiresViewConverter(FlowNodeRecord node) =>
        ToolRegistry.TryGet(node.TypeId, out var descriptor) && descriptor.RequiresPrecedingViewConverter;
}
