namespace VzAiStudio.Core.Flow;

/// <summary>
/// 由左到右的分層自動排版（簡化 Sugiyama）。
/// 層級取最長路徑，同層以重心法減少交叉，座標穩定且同層不重疊。
/// </summary>
public static class FlowLayoutEngine
{
    public static void ApplyLeftToRight(FlowDocument document)
    {
        FlowGraph.Normalize(document);
        if (document.Nodes.Count == 0)
            return;

        var layers = AssignLayers(document);
        OrderLayers(document, layers);
        AssignCoordinates(document, layers);
    }

    /// <summary>
    /// 檢查同層節點外框是否重疊。測試與除錯使用。
    /// </summary>
    public static bool HasOverlappingNodes(FlowDocument document)
    {
        for (int i = 0; i < document.Nodes.Count; i++)
        {
            for (int j = i + 1; j < document.Nodes.Count; j++)
            {
                var a = document.Nodes[i];
                var b = document.Nodes[j];
                bool overlapX = a.X < b.X + FlowLayoutMetrics.NodeWidth && b.X < a.X + FlowLayoutMetrics.NodeWidth;
                bool overlapY = a.Y < b.Y + FlowLayoutMetrics.NodeHeight && b.Y < a.Y + FlowLayoutMetrics.NodeHeight;
                if (overlapX && overlapY)
                    return true;
            }
        }

        return false;
    }

    private static Dictionary<string, int> AssignLayers(FlowDocument document)
    {
        var layers = document.Nodes.ToDictionary(n => n.Id, _ => 0, StringComparer.OrdinalIgnoreCase);
        var (ok, order, _) = FlowGraph.TopologicalSort(document);
        IEnumerable<string> sequence = ok
            ? order
            : document.Nodes.Select(n => n.Id);

        // 最長路徑分層：下游至少在上游右側一層。
        bool changed = true;
        int guard = 0;
        while (changed && guard++ < document.Nodes.Count + 2)
        {
            changed = false;
            foreach (var id in sequence)
            {
                foreach (var edge in FlowGraph.Outgoing(document, id))
                {
                    if (!layers.ContainsKey(edge.ToNodeId))
                        continue;
                    int next = layers[id] + 1;
                    if (layers[edge.ToNodeId] < next)
                    {
                        layers[edge.ToNodeId] = next;
                        changed = true;
                    }
                }
            }
        }

        var input = FlowGraph.FindInputNode(document);
        if (input is not null)
            layers[input.Id] = 0;

        return layers;
    }

    private static void OrderLayers(FlowDocument document, Dictionary<string, int> layers)
    {
        var grouped = document.Nodes
            .GroupBy(n => layers[n.Id])
            .ToDictionary(g => g.Key, g => g.Select(n => n.Id).OrderBy(id => id, StringComparer.Ordinal).ToList());

        // 兩次重心掃描，讓匯總節點靠近上游平均位置，同時保持穩定。
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (var layer in grouped.Keys.OrderBy(k => k))
            {
                if (layer == 0)
                    continue;

                grouped[layer] = grouped[layer]
                    .Select(id => (Id: id, Score: Barycenter(document, id, grouped, layers, incoming: true)))
                    .OrderBy(x => x.Score)
                    .ThenBy(x => x.Id, StringComparer.Ordinal)
                    .Select(x => x.Id)
                    .ToList();
            }

            foreach (var layer in grouped.Keys.OrderByDescending(k => k))
            {
                grouped[layer] = grouped[layer]
                    .Select(id => (Id: id, Score: Barycenter(document, id, grouped, layers, incoming: false)))
                    .OrderBy(x => x.Score)
                    .ThenBy(x => x.Id, StringComparer.Ordinal)
                    .Select(x => x.Id)
                    .ToList();
            }
        }

        // 把排序結果暫存在 Notes 以外的地方：直接寫回節點 Y 的相對序，稍後 AssignCoordinates 使用。
        foreach (var pair in grouped)
        {
            for (int i = 0; i < pair.Value.Count; i++)
            {
                var node = FlowGraph.FindNode(document, pair.Value[i]);
                if (node is not null)
                    node.Y = i; // 暫存同層序號，下一步再換成實際座標
            }
        }
    }

    private static double Barycenter(
        FlowDocument document,
        string nodeId,
        Dictionary<int, List<string>> grouped,
        Dictionary<string, int> layers,
        bool incoming)
    {
        var neighbors = incoming
            ? FlowGraph.Incoming(document, nodeId).Select(e => e.FromNodeId)
            : FlowGraph.Outgoing(document, nodeId).Select(e => e.ToNodeId);

        var positions = new List<int>();
        foreach (var neighborId in neighbors)
        {
            if (!layers.TryGetValue(neighborId, out int layer))
                continue;
            if (!grouped.TryGetValue(layer, out var list))
                continue;
            int index = list.FindIndex(id => string.Equals(id, neighborId, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
                positions.Add(index);
        }

        if (positions.Count == 0)
        {
            var node = FlowGraph.FindNode(document, nodeId);
            return node?.Y ?? 0;
        }

        return positions.Average();
    }

    private static void AssignCoordinates(FlowDocument document, Dictionary<string, int> layers)
    {
        var byLayer = document.Nodes
            .GroupBy(n => layers[n.Id])
            .OrderBy(g => g.Key);

        foreach (var group in byLayer)
        {
            var ordered = group.OrderBy(n => n.Y).ThenBy(n => n.Id, StringComparer.Ordinal).ToList();
            for (int i = 0; i < ordered.Count; i++)
            {
                ordered[i].X = FlowLayoutMetrics.OriginX + group.Key * (FlowLayoutMetrics.NodeWidth + FlowLayoutMetrics.LayerGapX);
                ordered[i].Y = FlowLayoutMetrics.OriginY + i * (FlowLayoutMetrics.NodeHeight + FlowLayoutMetrics.NodeGapY);
            }
        }
    }
}
