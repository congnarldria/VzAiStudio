namespace VzAiStudio.Core.Flow;

/// <summary>
/// 由左到右的分層自動排版（簡化 Sugiyama）。
/// 層級取最長路徑，同層以重心法減少交叉，座標穩定且同層不重疊。
/// 成對的「視圖轉換器 ＋ AI 模組」視為同層單一合體單位（寬度 2 × NodeWidth），
/// 模組緊貼在視圖轉換器右側，後續節點再由合體右緣往右留 LayerGapX。
/// </summary>
public static class FlowLayoutEngine
{
    private sealed class LayoutUnit
    {
        public required string Id { get; init; }
        public required FlowNodeRecord Primary { get; init; }
        public FlowNodeRecord? PairedModule { get; init; }
        public double Width => PairedModule is null ? FlowLayoutMetrics.NodeWidth : FlowLayoutMetrics.NodeWidth * 2;
        public int RowOrder { get; set; }
    }

    public static void ApplyLeftToRight(FlowDocument document)
    {
        FlowGraph.Normalize(document);
        if (document.Nodes.Count == 0)
            return;

        var (units, nodeToUnitId) = BuildUnits(document);
        var (outgoing, incoming) = BuildUnitEdges(document, units, nodeToUnitId);
        var layers = AssignUnitLayers(document, units, outgoing, nodeToUnitId);
        OrderUnitLayers(units, layers, outgoing, incoming);
        AssignUnitCoordinates(units, layers);
    }

    /// <summary>
    /// 檢查同層節點外框是否重疊。測試與除錯使用。
    /// 緊貼（a.X + NodeWidth == b.X）不視為重疊。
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

    private static (Dictionary<string, LayoutUnit> Units, Dictionary<string, string> NodeToUnitId) BuildUnits(FlowDocument document)
    {
        var units = new Dictionary<string, LayoutUnit>(StringComparer.OrdinalIgnoreCase);
        var nodeToUnitId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var pair in FlowPairing.GetPairs(document))
        {
            var unit = new LayoutUnit
            {
                Id = pair.ViewConverter.Id,
                Primary = pair.ViewConverter,
                PairedModule = pair.Module
            };
            units[unit.Id] = unit;
            nodeToUnitId[pair.ViewConverter.Id] = unit.Id;
            nodeToUnitId[pair.Module.Id] = unit.Id;
        }

        foreach (var node in FlowPairing.GetStandaloneNodes(document))
        {
            var unit = new LayoutUnit
            {
                Id = node.Id,
                Primary = node
            };
            units[unit.Id] = unit;
            nodeToUnitId[node.Id] = unit.Id;
        }

        return (units, nodeToUnitId);
    }

    private static (Dictionary<string, List<string>> Outgoing, Dictionary<string, List<string>> Incoming) BuildUnitEdges(
        FlowDocument document,
        Dictionary<string, LayoutUnit> units,
        Dictionary<string, string> nodeToUnitId)
    {
        var outgoing = units.Keys.ToDictionary(id => id, _ => new List<string>(), StringComparer.OrdinalIgnoreCase);
        var incoming = units.Keys.ToDictionary(id => id, _ => new List<string>(), StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var edge in document.Edges)
        {
            if (FlowPairing.IsInternalPairEdge(document, edge))
                continue;
            if (!nodeToUnitId.TryGetValue(edge.FromNodeId, out var fromUnit) ||
                !nodeToUnitId.TryGetValue(edge.ToNodeId, out var toUnit))
                continue;
            if (string.Equals(fromUnit, toUnit, StringComparison.OrdinalIgnoreCase))
                continue;

            var key = $"{fromUnit}->{toUnit}";
            if (!seen.Add(key))
                continue;

            outgoing[fromUnit].Add(toUnit);
            incoming[toUnit].Add(fromUnit);
        }

        return (outgoing, incoming);
    }

    private static Dictionary<string, int> AssignUnitLayers(
        FlowDocument document,
        Dictionary<string, LayoutUnit> units,
        Dictionary<string, List<string>> outgoing,
        Dictionary<string, string> nodeToUnitId)
    {
        var layers = units.Keys.ToDictionary(id => id, _ => 0, StringComparer.OrdinalIgnoreCase);
        var (ok, order, _) = FlowGraph.TopologicalSort(document);

        var unitSequence = new List<string>(units.Count);
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> rawSeq = ok ? order : document.Nodes.Select(n => n.Id);
        foreach (var nodeId in rawSeq)
        {
            if (nodeToUnitId.TryGetValue(nodeId, out var uId) && added.Add(uId))
                unitSequence.Add(uId);
        }

        bool changed = true;
        int guard = 0;
        while (changed && guard++ < units.Count + 2)
        {
            changed = false;
            foreach (var uId in unitSequence)
            {
                foreach (var targetUnit in outgoing[uId])
                {
                    int next = layers[uId] + 1;
                    if (layers[targetUnit] < next)
                    {
                        layers[targetUnit] = next;
                        changed = true;
                    }
                }
            }
        }

        var input = FlowGraph.FindInputNode(document);
        if (input is not null && nodeToUnitId.TryGetValue(input.Id, out var inputUnit))
            layers[inputUnit] = 0;

        return layers;
    }

    private static void OrderUnitLayers(
        Dictionary<string, LayoutUnit> units,
        Dictionary<string, int> layers,
        Dictionary<string, List<string>> outgoing,
        Dictionary<string, List<string>> incoming)
    {
        var grouped = units.Keys
            .GroupBy(id => layers[id])
            .ToDictionary(g => g.Key, g => g.OrderBy(id => id, StringComparer.Ordinal).ToList());

        for (int pass = 0; pass < 2; pass++)
        {
            foreach (var layer in grouped.Keys.OrderBy(k => k))
            {
                if (layer == 0)
                    continue;

                grouped[layer] = grouped[layer]
                    .Select(id => (Id: id, Score: Barycenter(id, grouped, layers, incoming[id], units)))
                    .OrderBy(x => x.Score)
                    .ThenBy(x => x.Id, StringComparer.Ordinal)
                    .Select(x => x.Id)
                    .ToList();
            }

            foreach (var layer in grouped.Keys.OrderByDescending(k => k))
            {
                grouped[layer] = grouped[layer]
                    .Select(id => (Id: id, Score: Barycenter(id, grouped, layers, outgoing[id], units)))
                    .OrderBy(x => x.Score)
                    .ThenBy(x => x.Id, StringComparer.Ordinal)
                    .Select(x => x.Id)
                    .ToList();
            }
        }

        foreach (var pair in grouped)
        {
            for (int i = 0; i < pair.Value.Count; i++)
                units[pair.Value[i]].RowOrder = i;
        }
    }

    private static double Barycenter(
        string unitId,
        Dictionary<int, List<string>> grouped,
        Dictionary<string, int> layers,
        List<string> neighbors,
        Dictionary<string, LayoutUnit> units)
    {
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

        return positions.Count == 0 ? units[unitId].RowOrder : positions.Average();
    }

    private static void AssignUnitCoordinates(Dictionary<string, LayoutUnit> units, Dictionary<string, int> layers)
    {
        var orderedLayers = units.Values
            .GroupBy(u => layers[u.Id])
            .OrderBy(g => g.Key)
            .ToList();

        double currentX = FlowLayoutMetrics.OriginX;
        foreach (var group in orderedLayers)
        {
            var ordered = group.OrderBy(u => u.RowOrder).ThenBy(u => u.Id, StringComparer.Ordinal).ToList();
            double layerWidth = ordered.Max(u => u.Width);

            for (int i = 0; i < ordered.Count; i++)
            {
                var unit = ordered[i];
                double y = FlowLayoutMetrics.OriginY + i * (FlowLayoutMetrics.NodeHeight + FlowLayoutMetrics.NodeGapY);
                unit.Primary.X = currentX;
                unit.Primary.Y = y;
                if (unit.PairedModule is not null)
                {
                    unit.PairedModule.X = currentX + FlowLayoutMetrics.NodeWidth;
                    unit.PairedModule.Y = y;
                }
            }

            currentX += layerWidth + FlowLayoutMetrics.LayerGapX;
        }
    }
}
