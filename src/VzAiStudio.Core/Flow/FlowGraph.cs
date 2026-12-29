namespace VzAiStudio.Core.Flow;

/// <summary>
/// 流程圖查詢與拓撲運算。不修改文件，供驗證器、排版與編輯器共用。
/// </summary>
public static class FlowGraph
{
    public static FlowNodeRecord? FindNode(FlowDocument document, string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
            return null;
        return document.Nodes.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.OrdinalIgnoreCase));
    }

    public static FlowNodeRecord? FindInputNode(FlowDocument document) =>
        document.Nodes.FirstOrDefault(n => string.Equals(n.TypeId, ToolRegistry.InputTypeId, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<FlowEdgeRecord> Incoming(FlowDocument document, string nodeId) =>
        document.Edges.Where(e => string.Equals(e.ToNodeId, nodeId, StringComparison.OrdinalIgnoreCase)).ToList();

    public static IReadOnlyList<FlowEdgeRecord> Outgoing(FlowDocument document, string nodeId) =>
        document.Edges.Where(e => string.Equals(e.FromNodeId, nodeId, StringComparison.OrdinalIgnoreCase)).ToList();

    public static bool HasEdge(FlowDocument document, string fromNodeId, string toNodeId) =>
        document.Edges.Any(e =>
            string.Equals(e.FromNodeId, fromNodeId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(e.ToNodeId, toNodeId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 若加入 from→to 會形成環（含自環），回傳 true。
    /// </summary>
    public static bool WouldCreateCycle(FlowDocument document, string fromNodeId, string toNodeId)
    {
        if (string.Equals(fromNodeId, toNodeId, StringComparison.OrdinalIgnoreCase))
            return true;

        // 從 to 出發能否走到 from；若可以，再加 from→to 就成環。
        return CanReach(document, toNodeId, fromNodeId);
    }

    public static bool CanReach(FlowDocument document, string startId, string targetId)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        stack.Push(startId);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!visited.Add(current))
                continue;
            if (string.Equals(current, targetId, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(startId, targetId, StringComparison.OrdinalIgnoreCase))
                return true;

            foreach (var edge in Outgoing(document, current))
                stack.Push(edge.ToNodeId);
        }

        // 起點等於終點時，只有存在回到自己的路徑才算可達（自環或繞圈）。
        if (string.Equals(startId, targetId, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var edge in Outgoing(document, startId))
            {
                if (CanReach(document, edge.ToNodeId, startId) ||
                    string.Equals(edge.ToNodeId, startId, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    public static bool HasCycle(FlowDocument document)
    {
        var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in document.Nodes)
            state[node.Id] = 0;

        foreach (var node in document.Nodes)
        {
            if (state[node.Id] == 0 && DfsCycle(document, node.Id, state))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Kahn 拓撲排序。若成環則 Success 為 false。
    /// </summary>
    public static (bool Success, IReadOnlyList<string> Order, string Message) TopologicalSort(FlowDocument document)
    {
        var indegree = document.Nodes.ToDictionary(n => n.Id, _ => 0, StringComparer.OrdinalIgnoreCase);
        foreach (var edge in document.Edges)
        {
            if (!indegree.ContainsKey(edge.FromNodeId) || !indegree.ContainsKey(edge.ToNodeId))
                continue;
            indegree[edge.ToNodeId]++;
        }

        var ready = new Queue<string>(indegree.Where(kv => kv.Value == 0).Select(kv => kv.Key).OrderBy(id => id, StringComparer.Ordinal));
        var order = new List<string>();
        while (ready.Count > 0)
        {
            var id = ready.Dequeue();
            order.Add(id);
            foreach (var edge in Outgoing(document, id).OrderBy(e => e.ToNodeId, StringComparer.Ordinal))
            {
                if (!indegree.ContainsKey(edge.ToNodeId))
                    continue;
                indegree[edge.ToNodeId]--;
                if (indegree[edge.ToNodeId] == 0)
                    ready.Enqueue(edge.ToNodeId);
            }
        }

        if (order.Count != document.Nodes.Count)
            return (false, order, "流程圖含有循環，無法進行拓撲排序。");

        return (true, order, "拓撲排序完成。");
    }

    /// <summary>
    /// 從指定節點沿出邊可到達的全部下游（不含起點）。
    /// </summary>
    public static HashSet<string> CollectDescendants(FlowDocument document, string nodeId)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        foreach (var edge in Outgoing(document, nodeId))
            stack.Push(edge.ToNodeId);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!result.Add(current))
                continue;
            foreach (var edge in Outgoing(document, current))
                stack.Push(edge.ToNodeId);
        }

        return result;
    }

    /// <summary>
    /// 從輸入節點沿出邊可到達的節點（含輸入本身）。
    /// </summary>
    public static HashSet<string> CollectReachableFromInput(FlowDocument document)
    {
        var reachable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var input = FindInputNode(document);
        if (input is null)
            return reachable;

        var stack = new Stack<string>();
        stack.Push(input.Id);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!reachable.Add(current))
                continue;
            foreach (var edge in Outgoing(document, current))
                stack.Push(edge.ToNodeId);
        }

        return reachable;
    }

    public static bool HasPrecedingViewConverter(FlowDocument document, string nodeId)
    {
        foreach (var edge in Incoming(document, nodeId))
        {
            var source = FindNode(document, edge.FromNodeId);
            if (source is not null &&
                string.Equals(source.TypeId, ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static FlowDocument Clone(FlowDocument source)
    {
        return new FlowDocument
        {
            Format = source.Format,
            FormatVersion = source.FormatVersion,
            Nodes = source.Nodes.Select(n => new FlowNodeRecord
            {
                Id = n.Id,
                TypeId = n.TypeId,
                DisplayName = n.DisplayName,
                Notes = n.Notes ?? "",
                Enabled = n.Enabled,
                X = n.X,
                Y = n.Y,
                Role = n.Role,
                ImageScope = n.ImageScope?.Clone(),
                LabelDecisionMode = n.LabelDecisionMode
            }).ToList(),
            Edges = source.Edges.Select(e => new FlowEdgeRecord
            {
                Id = e.Id,
                FromNodeId = e.FromNodeId,
                ToNodeId = e.ToNodeId
            }).ToList()
        };
    }

    public static FlowDocument CreateDefault()
    {
        var input = new FlowNodeRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            TypeId = ToolRegistry.InputTypeId,
            DisplayName = "輸入",
            Notes = "",
            Enabled = true,
            X = FlowLayoutMetrics.OriginX,
            Y = FlowLayoutMetrics.OriginY
        };

        return new FlowDocument
        {
            Format = "vzflow",
            FormatVersion = 1,
            Nodes = { input }
        };
    }

    /// <summary>
    /// 補齊缺漏欄位，並在沒有輸入節點時插入預設輸入。不刪除使用者既有節點。
    /// </summary>
    public static void Normalize(FlowDocument document)
    {
        document.Format = string.IsNullOrWhiteSpace(document.Format) ? "vzflow" : document.Format;
        if (document.FormatVersion <= 0)
            document.FormatVersion = 1;
        document.Nodes ??= new List<FlowNodeRecord>();
        document.Edges ??= new List<FlowEdgeRecord>();

        foreach (var node in document.Nodes)
        {
            node.Id = string.IsNullOrWhiteSpace(node.Id) ? Guid.NewGuid().ToString("N") : node.Id.Trim();
            node.TypeId = node.TypeId?.Trim() ?? "";
            node.DisplayName = string.IsNullOrWhiteSpace(node.DisplayName)
                ? (ToolRegistry.TryGet(node.TypeId, out var d) ? d.DisplayName : "未命名節點")
                : node.DisplayName.Trim();
            node.Notes ??= "";
            if (double.IsNaN(node.X) || double.IsInfinity(node.X))
                node.X = FlowLayoutMetrics.OriginX;
            if (double.IsNaN(node.Y) || double.IsInfinity(node.Y))
                node.Y = FlowLayoutMetrics.OriginY;
        }

        foreach (var edge in document.Edges)
        {
            edge.Id = string.IsNullOrWhiteSpace(edge.Id) ? Guid.NewGuid().ToString("N") : edge.Id.Trim();
            edge.FromNodeId = edge.FromNodeId?.Trim() ?? "";
            edge.ToNodeId = edge.ToNodeId?.Trim() ?? "";
        }

        if (FindInputNode(document) is null)
        {
            document.Nodes.Insert(0, new FlowNodeRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                TypeId = ToolRegistry.InputTypeId,
                DisplayName = "輸入",
                Enabled = true,
                X = FlowLayoutMetrics.OriginX,
                Y = FlowLayoutMetrics.OriginY
            });
        }

        var input = FindInputNode(document)!;
        input.Enabled = true;
        if (string.IsNullOrWhiteSpace(input.DisplayName))
            input.DisplayName = "輸入";
    }

    private static bool DfsCycle(FlowDocument document, string nodeId, Dictionary<string, int> state)
    {
        state[nodeId] = 1;
        foreach (var edge in Outgoing(document, nodeId))
        {
            if (!state.ContainsKey(edge.ToNodeId))
                continue;
            if (state[edge.ToNodeId] == 1)
                return true;
            if (state[edge.ToNodeId] == 0 && DfsCycle(document, edge.ToNodeId, state))
                return true;
        }

        state[nodeId] = 2;
        return false;
    }
}
