namespace VzAiStudio.Core.Flow;

/// <summary>
/// 流程結構驗證器。回傳全部問題，不在驗證階段偷偷改圖。
/// </summary>
public static class FlowValidator
{
    public static FlowValidationReport Validate(FlowDocument document)
    {
        var issues = new List<FlowValidationIssue>();
        FlowGraph.Normalize(FlowGraph.Clone(document)); // 只檢查複本正規化後的欄位完整性，不改原文件
        var working = FlowGraph.Clone(document);
        FlowGraph.Normalize(working);

        ValidateRegistryAndUniqueness(working, issues);
        ValidateEdges(working, issues);
        ValidateViewConverterRule(working, issues);
        ValidateIntegrationInput(working, issues);
        ValidateReachability(working, issues);
        ValidateDuplicateNames(working, issues);
        ValidatePortArity(working, issues);

        return new FlowValidationReport { Issues = issues };
    }

    /// <summary>
    /// 連線前的即時檢查。通過回傳 null，否則回傳繁中原因。
    /// </summary>
    public static string? ValidateNewConnection(FlowDocument document, string fromNodeId, string toNodeId)
    {
        if (string.Equals(fromNodeId, toNodeId, StringComparison.OrdinalIgnoreCase))
            return "不能連到自己，禁止自環。";

        var from = FlowGraph.FindNode(document, fromNodeId);
        var to = FlowGraph.FindNode(document, toNodeId);
        if (from is null || to is null)
            return "找不到連線的起點或終點節點。";

        if (!ToolRegistry.TryGet(from.TypeId, out var fromType) || fromType.Role != ToolItemRole.FlowNode)
            return "起點不是有效的流程節點。";
        if (!ToolRegistry.TryGet(to.TypeId, out var toType) || toType.Role != ToolItemRole.FlowNode)
            return "終點不是有效的流程節點。";

        if (fromType.OutputArity == FlowPortArity.None)
            return $"「{from.DisplayName}」沒有輸出埠，不能作為連線起點。";
        if (toType.InputArity == FlowPortArity.None)
            return "輸入節點不能有入邊。";

        if (FlowGraph.HasEdge(document, fromNodeId, toNodeId))
            return "這兩個節點之間已有相同連線，不能重複連接。";

        if (FlowGraph.WouldCreateCycle(document, fromNodeId, toNodeId))
            return "不能形成循環。";

        if (toType.InputArity == FlowPortArity.Single && FlowGraph.Incoming(document, to.Id).Count >= 1)
            return $"「{to.DisplayName}」只接受一條上游連線。";

        // 單一輸入的演算法節點，唯一上游必須是視圖轉換器。
        if (toType.RequiresPrecedingViewConverter && toType.InputArity == FlowPortArity.Single)
        {
            if (!string.Equals(from.TypeId, ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase))
                return "必須先經過視圖轉換器。每個演算法節點前面都要有視圖轉換器，不能跳過。";
        }

        // 區域計算可匯總，但新增的第一條上游仍必須是視圖轉換器；之後才可再連其他分支。
        if (string.Equals(to.TypeId, ToolRegistry.RegionCalcTypeId, StringComparison.OrdinalIgnoreCase))
        {
            var hasVc = FlowGraph.HasPrecedingViewConverter(document, to.Id);
            var fromIsVc = string.Equals(from.TypeId, ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase);
            if (!hasVc && !fromIsVc)
                return "區域計算／區域建模必須先經過視圖轉換器，之後才能匯總其他上游分支。";
        }

        // 其他需前置視圖轉換器且允許多輸入的節點，同樣至少要有一條來自視圖轉換器的入邊。
        if (toType.RequiresPrecedingViewConverter &&
            toType.InputArity == FlowPortArity.Multiple &&
            !string.Equals(to.TypeId, ToolRegistry.RegionCalcTypeId, StringComparison.OrdinalIgnoreCase))
        {
            var hasVc = FlowGraph.HasPrecedingViewConverter(document, to.Id);
            var fromIsVc = string.Equals(from.TypeId, ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase);
            if (!hasVc && !fromIsVc)
                return "必須先經過視圖轉換器。";
        }

        return null;
    }

    /// <summary>
    /// 斷線前檢查。綜合判定不可斷開輸入；演算法不可失去唯一的前置視圖轉換器。
    /// </summary>
    public static string? ValidateDisconnect(FlowDocument document, string fromNodeId, string toNodeId)
    {
        var from = FlowGraph.FindNode(document, fromNodeId);
        var to = FlowGraph.FindNode(document, toNodeId);
        if (from is null || to is null)
            return "找不到要斷開的節點。";
        if (!FlowGraph.HasEdge(document, fromNodeId, toNodeId))
            return "這兩個節點之間沒有連線。";

        if (string.Equals(to.TypeId, ToolRegistry.IntegrationTypeId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(from.TypeId, ToolRegistry.InputTypeId, StringComparison.OrdinalIgnoreCase))
            return "綜合判定的輸入節點固定參與，不可取消這條連線。";

        if (ToolRegistry.RequiresPrecedingViewConverter(to.TypeId) &&
            string.Equals(from.TypeId, ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase))
        {
            var otherVc = FlowGraph.Incoming(document, to.Id).Any(e =>
                !string.Equals(e.FromNodeId, fromNodeId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(FlowGraph.FindNode(document, e.FromNodeId)?.TypeId, ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase));
            if (!otherVc)
                return "斷開後此演算法節點將缺少前置視圖轉換器。請改接其他視圖轉換器，或刪除該演算法節點。";
        }

        return null;
    }

    private static void ValidateRegistryAndUniqueness(FlowDocument document, List<FlowValidationIssue> issues)
    {
        var inputs = document.Nodes.Where(n => string.Equals(n.TypeId, ToolRegistry.InputTypeId, StringComparison.OrdinalIgnoreCase)).ToList();
        if (inputs.Count == 0)
        {
            issues.Add(Error("missing-input", "流程缺少輸入節點。", null));
        }
        else if (inputs.Count > 1)
        {
            issues.Add(Error("duplicate-input", "輸入節點必須唯一，不可有多個輸入節點。", inputs[1].Id));
        }

        foreach (var node in document.Nodes)
        {
            if (!ToolRegistry.TryGet(node.TypeId, out var descriptor))
            {
                issues.Add(Error("unknown-type", $"節點「{node.DisplayName}」使用未知類型：{node.TypeId}", node.Id));
                continue;
            }

            if (descriptor.Role != ToolItemRole.FlowNode)
                issues.Add(Error("attached-as-node", $"「{descriptor.DisplayName}」是附屬能力，不能作為流程節點。", node.Id));

            if (string.Equals(node.TypeId, ToolRegistry.InputTypeId, StringComparison.OrdinalIgnoreCase) && !node.Enabled)
                issues.Add(Error("input-disabled", "輸入節點不可停用。", node.Id));
        }
    }

    private static void ValidateEdges(FlowDocument document, List<FlowValidationIssue> issues)
    {
        var nodeIds = new HashSet<string>(document.Nodes.Select(n => n.Id), StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var edge in document.Edges)
        {
            if (!nodeIds.Contains(edge.FromNodeId) || !nodeIds.Contains(edge.ToNodeId))
            {
                issues.Add(Error("dangling-edge", "存在指向不存在節點的連線。", edge.ToNodeId));
                continue;
            }

            if (string.Equals(edge.FromNodeId, edge.ToNodeId, StringComparison.OrdinalIgnoreCase))
                issues.Add(Error("self-loop", "存在自環連線。", edge.FromNodeId));

            var key = edge.FromNodeId + "->" + edge.ToNodeId;
            if (!seen.Add(key))
                issues.Add(Error("duplicate-edge", "存在重複連線。", edge.ToNodeId));

            var to = FlowGraph.FindNode(document, edge.ToNodeId);
            if (to is not null && string.Equals(to.TypeId, ToolRegistry.InputTypeId, StringComparison.OrdinalIgnoreCase))
                issues.Add(Error("input-incoming", "輸入節點不能有入邊。", to.Id));
        }

        if (FlowGraph.HasCycle(document))
            issues.Add(Error("cycle", "流程圖含有循環。", null));
    }

    private static void ValidateViewConverterRule(FlowDocument document, List<FlowValidationIssue> issues)
    {
        foreach (var node in document.Nodes)
        {
            if (!ToolRegistry.RequiresPrecedingViewConverter(node.TypeId))
                continue;
            if (!FlowGraph.HasPrecedingViewConverter(document, node.Id))
            {
                issues.Add(Error(
                    "missing-view-converter",
                    $"「{node.DisplayName}」缺少前置視圖轉換器。每個演算法節點前面都要有視圖轉換器，不能跳過。",
                    node.Id));
            }
        }
    }

    private static void ValidateIntegrationInput(FlowDocument document, List<FlowValidationIssue> issues)
    {
        var input = FlowGraph.FindInputNode(document);
        foreach (var node in document.Nodes.Where(n => string.Equals(n.TypeId, ToolRegistry.IntegrationTypeId, StringComparison.OrdinalIgnoreCase)))
        {
            if (input is null || !FlowGraph.HasEdge(document, input.Id, node.Id))
            {
                issues.Add(Error(
                    "integration-missing-input",
                    $"綜合判定「{node.DisplayName}」缺少輸入節點連線。輸入節點固定參與且不可取消。",
                    node.Id));
            }
        }
    }

    private static void ValidateReachability(FlowDocument document, List<FlowValidationIssue> issues)
    {
        var reachable = FlowGraph.CollectReachableFromInput(document);
        foreach (var node in document.Nodes)
        {
            if (!reachable.Contains(node.Id))
            {
                issues.Add(Error(
                    "isolated-node",
                    $"節點「{node.DisplayName}」無法從輸入節點到達，屬於孤立或懸空節點。",
                    node.Id));
            }
        }
    }

    private static void ValidateDuplicateNames(FlowDocument document, List<FlowValidationIssue> issues)
    {
        var groups = document.Nodes
            .GroupBy(n => n.DisplayName.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1);
        foreach (var group in groups)
        {
            issues.Add(new FlowValidationIssue
            {
                Severity = FlowIssueSeverity.Warning,
                Code = "duplicate-name",
                Message = $"有多個節點使用相同顯示名稱「{group.Key}」。",
                NodeId = group.First().Id
            });
        }
    }

    private static void ValidatePortArity(FlowDocument document, List<FlowValidationIssue> issues)
    {
        foreach (var node in document.Nodes)
        {
            if (!ToolRegistry.TryGet(node.TypeId, out var descriptor))
                continue;

            var incoming = FlowGraph.Incoming(document, node.Id);
            if (descriptor.InputArity == FlowPortArity.None && incoming.Count > 0)
                issues.Add(Error("input-incoming", $"「{node.DisplayName}」不能有入邊。", node.Id));
            if (descriptor.InputArity == FlowPortArity.Single && incoming.Count > 1)
                issues.Add(Error("too-many-inputs", $"「{node.DisplayName}」只接受一條上游連線。", node.Id));
        }
    }

    private static FlowValidationIssue Error(string code, string message, string? nodeId) => new()
    {
        Severity = FlowIssueSeverity.Error,
        Code = code,
        Message = message,
        NodeId = nodeId
    };
}
