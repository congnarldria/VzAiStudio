using VzAiStudio.Core.Training;

namespace VzAiStudio.Core.Flow;

/// <summary>
/// 不依賴 WPF 的流程編輯器狀態。所有新增、刪除、連線、改名、排版都經過這裡，並提供 Undo／Redo。
/// </summary>
public sealed class FlowEditorState
{
    private const int MaxHistory = 80;
    private readonly List<FlowDocument> _undo = new();
    private readonly List<FlowDocument> _redo = new();
    private FlowDocument _document;

    public FlowEditorState(FlowDocument? document = null)
    {
        _document = document is null ? FlowGraph.CreateDefault() : FlowGraph.Clone(document);
        FlowGraph.Normalize(_document);
    }

    public FlowDocument Document => _document;
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public string? SelectedNodeId { get; set; }

    public FlowValidationReport Validate() => FlowValidator.Validate(_document);

    public (bool Success, IReadOnlyList<string> Order, string Message) TopologicalSort() =>
        FlowGraph.TopologicalSort(_document);

    public void ReplaceDocument(FlowDocument document, bool clearHistory = true)
    {
        _document = FlowGraph.Clone(document);
        FlowGraph.Normalize(_document);
        if (clearHistory)
        {
            _undo.Clear();
            _redo.Clear();
        }
    }

    public FlowOperationResult Undo()
    {
        if (_undo.Count == 0)
            return FlowOperationResult.Fail("目前沒有可復原的流程操作。");

        _redo.Add(FlowGraph.Clone(_document));
        _document = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        return FlowOperationResult.Ok("已復原上一步流程操作。");
    }

    public FlowOperationResult Redo()
    {
        if (_redo.Count == 0)
            return FlowOperationResult.Fail("目前沒有可重做的流程操作。");

        _undo.Add(FlowGraph.Clone(_document));
        _document = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        return FlowOperationResult.Ok("已重做流程操作。");
    }

    /// <summary>
    /// 從指定上游新增節點。演算法節點若上游不是視圖轉換器，預設自動插入前置視圖轉換器。
    /// </summary>
    public FlowOperationResult AddNode(
        string typeId,
        string? fromNodeId,
        bool autoInsertViewConverter = true,
        IReadOnlyList<string>? integrationUpstreamIds = null)
    {
        if (!ToolRegistry.TryGet(typeId, out var descriptor))
            return FlowOperationResult.Fail($"未知的節點類型：{typeId}");
        if (descriptor.Role != ToolItemRole.FlowNode)
            return FlowOperationResult.Fail($"「{descriptor.DisplayName}」是附屬能力，不能作為獨立流程節點加入。預計{descriptor.PlannedStageText}。");
        if (descriptor.IsSingletonInput)
            return FlowOperationResult.Fail("輸入節點是流程唯一入口，不能再新增第二個輸入節點。");

        var from = ResolveFromNode(fromNodeId);
        if (from is null)
            return FlowOperationResult.Fail("找不到要接續的上游節點。");

        return Mutate(() =>
        {
            var created = new List<string>();
            FlowNodeRecord? viewConverter = null;

            if (descriptor.RequiresPrecedingViewConverter &&
                !string.Equals(from.TypeId, ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase))
            {
                if (!autoInsertViewConverter)
                    return FlowOperationResult.Fail("必須先經過視圖轉換器。每個演算法節點前面都要有視圖轉換器，不能跳過。");

                viewConverter = CreateNode(ToolRegistry.ViewConverterTypeId, from);
                _document.Nodes.Add(viewConverter);
                created.Add(viewConverter.Id);
                var vcLink = ConnectInternal(from.Id, viewConverter.Id);
                if (!vcLink.Success)
                    return vcLink;
                from = viewConverter;
            }

            // 若新節點將與前置視圖轉換器形成一對一配對（剛自動插入，或接在無其他出邊的獨立視圖轉換器後），
            // 將新模組緊貼在視圖轉換器右側以呈現合體外觀；不更動任何既有節點座標。
            bool willPairWithFrom = descriptor.RequiresPrecedingViewConverter &&
                                    string.Equals(from.TypeId, ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase) &&
                                    FlowGraph.Outgoing(_document, from.Id).Count == 0;
            var node = CreateNode(descriptor.TypeId, from, attachRightOfFrom: willPairWithFrom);
            _document.Nodes.Add(node);
            created.Add(node.Id);

            if (descriptor.RequiresPrecedingViewConverter)
            {
                var link = ConnectInternal(from.Id, node.Id);
                if (!link.Success)
                    return link;
            }
            else if (string.Equals(descriptor.TypeId, ToolRegistry.IntegrationTypeId, StringComparison.OrdinalIgnoreCase))
            {
                var scope = ApplyIntegrationScopeInternal(node.Id, integrationUpstreamIds, extraFromId: from.Id);
                if (!scope.Success)
                    return scope;
            }
            else
            {
                var link = ConnectInternal(from.Id, node.Id);
                if (!link.Success)
                    return link;
            }

            SelectedNodeId = node.Id;
            var extra = viewConverter is null ? "" : "，並已自動插入前置視圖轉換器";
            return FlowOperationResult.Ok($"已新增「{node.DisplayName}」{extra}。", node.Id, created);
        });
    }

    public FlowOperationResult DeleteNode(string nodeId, FlowDeleteMode mode)
    {
        var node = FlowGraph.FindNode(_document, nodeId);
        if (node is null)
            return FlowOperationResult.Fail("找不到要刪除的節點。");
        if (!ToolRegistry.TryGet(node.TypeId, out var descriptor) || !descriptor.CanDelete)
            return FlowOperationResult.Fail("輸入節點是流程唯一入口，不可刪除。");

        return Mutate(() =>
        {
            var removeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { node.Id };
            if (mode == FlowDeleteMode.DeleteSubtree)
            {
                foreach (var id in FlowGraph.CollectDescendants(_document, node.Id))
                {
                    var child = FlowGraph.FindNode(_document, id);
                    if (child is null)
                        continue;
                    if (string.Equals(child.TypeId, ToolRegistry.InputTypeId, StringComparison.OrdinalIgnoreCase))
                        continue;
                    removeIds.Add(id);
                }
            }

            var snapshot = FlowGraph.Clone(_document);
            _document.Nodes.RemoveAll(n => removeIds.Contains(n.Id));
            _document.Edges.RemoveAll(e => removeIds.Contains(e.FromNodeId) || removeIds.Contains(e.ToNodeId));

            if (mode == FlowDeleteMode.DisconnectDownstream)
            {
                var report = FlowValidator.Validate(_document);
                var blocking = report.Issues.Where(i =>
                    i.Severity == FlowIssueSeverity.Error &&
                    i.Code is "missing-view-converter" or "isolated-node" or "integration-missing-input").ToList();
                if (blocking.Count > 0)
                {
                    _document = snapshot;
                    return FlowOperationResult.Fail(
                        "只刪除此節點會留下非法懸空或缺少前置視圖轉換器的狀態。請改選「同時移除受影響子樹」，或先調整下游連線。\n" +
                        blocking[0].Message);
                }
            }

            if (SelectedNodeId is not null && removeIds.Contains(SelectedNodeId))
                SelectedNodeId = FlowGraph.FindInputNode(_document)?.Id;

            var modeText = mode == FlowDeleteMode.DeleteSubtree ? "並移除受影響子樹" : "並斷開下游連線";
            return FlowOperationResult.Ok($"已刪除「{node.DisplayName}」{modeText}。", node.Id, removed: removeIds.ToList());
        });
    }

    /// <summary>
    /// 一次刪除成對的「視圖轉換器 ＋ AI 模組」（只記錄一筆 Undo）。
    /// 若選擇斷開下游但會造成孤立節點或缺少前置視圖，會自動回滾並提示改選移除子樹。
    /// </summary>
    public FlowOperationResult DeletePair(string nodeId, FlowDeleteMode mode = FlowDeleteMode.DisconnectDownstream)
    {
        var pair = FlowPairing.FindPairForNode(_document, nodeId);
        if (pair is null)
            return FlowOperationResult.Fail("此節點不屬於成對的「視圖轉換＋AI 模組」。");

        return Mutate(() =>
        {
            var removeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                pair.ViewConverter.Id,
                pair.Module.Id
            };

            if (mode == FlowDeleteMode.DeleteSubtree)
            {
                foreach (var id in FlowGraph.CollectDescendants(_document, pair.Module.Id))
                {
                    var child = FlowGraph.FindNode(_document, id);
                    if (child is null)
                        continue;
                    if (string.Equals(child.TypeId, ToolRegistry.InputTypeId, StringComparison.OrdinalIgnoreCase))
                        continue;
                    removeIds.Add(id);
                }
            }

            var snapshot = FlowGraph.Clone(_document);
            _document.Nodes.RemoveAll(n => removeIds.Contains(n.Id));
            _document.Edges.RemoveAll(e => removeIds.Contains(e.FromNodeId) || removeIds.Contains(e.ToNodeId));

            if (mode == FlowDeleteMode.DisconnectDownstream)
            {
                var report = FlowValidator.Validate(_document);
                var blocking = report.Issues.Where(i =>
                    i.Severity == FlowIssueSeverity.Error &&
                    i.Code is "missing-view-converter" or "isolated-node" or "integration-missing-input").ToList();
                if (blocking.Count > 0)
                {
                    _document = snapshot;
                    return FlowOperationResult.Fail(
                        "只刪除此成對節點會留下非法懸空或缺少前置視圖轉換器的狀態。請改選「同時移除受影響子樹」，或先調整下游連線。\n" +
                        blocking[0].Message);
                }
            }

            if (SelectedNodeId is not null && removeIds.Contains(SelectedNodeId))
                SelectedNodeId = FlowGraph.FindInputNode(_document)?.Id;

            var modeText = mode == FlowDeleteMode.DeleteSubtree ? "並移除受影響子樹" : "";
            return FlowOperationResult.Ok(
                $"已刪除整組「{pair.ViewConverter.DisplayName} ＋ {pair.Module.DisplayName}」{modeText}。",
                pair.ViewConverter.Id,
                removed: removeIds.ToList());
        });
    }

    public FlowOperationResult RenameNode(string nodeId, string? newName)
    {
        var node = FlowGraph.FindNode(_document, nodeId);
        if (node is null)
            return FlowOperationResult.Fail("找不到要重新命名的節點。");

        string trimmed;
        try
        {
            trimmed = ValidateNodeName(newName);
        }
        catch (Exceptions.StudioException ex)
        {
            return FlowOperationResult.Fail(ex.Message);
        }

        return Mutate(() =>
        {
            node.DisplayName = trimmed;
            return FlowOperationResult.Ok($"節點已重新命名為「{trimmed}」。", node.Id);
        });
    }

    public FlowOperationResult SetNodeEnabled(string nodeId, bool enabled)
    {
        var node = FlowGraph.FindNode(_document, nodeId);
        if (node is null)
            return FlowOperationResult.Fail("找不到要啟用或停用的節點。");
        if (!ToolRegistry.TryGet(node.TypeId, out var descriptor) || !descriptor.CanBypass)
            return FlowOperationResult.Fail("輸入節點不可停用。");

        return Mutate(() =>
        {
            node.Enabled = enabled;
            return FlowOperationResult.Ok(enabled ? $"已啟用「{node.DisplayName}」。" : $"已停用「{node.DisplayName}」（Bypass）。", node.Id);
        });
    }

    /// <summary>設定分割節點的判定方式；null 表示沿用推理參數（預設 argmax）。</summary>
    public FlowOperationResult SetNodeLabelDecisionMode(string nodeId, SegmentationLabelDecisionMode? mode)
    {
        var node = FlowGraph.FindNode(_document, nodeId);
        if (node is null)
            return FlowOperationResult.Fail("找不到要設定分割判定方式的節點。");
        if (!string.Equals(node.TypeId, "segment", StringComparison.OrdinalIgnoreCase))
            return FlowOperationResult.Fail("只有分割節點可以設定分割判定方式。");
        return Mutate(() =>
        {
            node.LabelDecisionMode = mode;
            string text = mode == SegmentationLabelDecisionMode.ClassProbabilityThreshold ? "類別機率門檻"
                : mode == SegmentationLabelDecisionMode.ArgMax ? "argmax" : "沿用推理參數（預設 argmax）";
            return FlowOperationResult.Ok($"已將「{node.DisplayName}」的分割判定方式設為「{text}」。", node.Id);
        });
    }

    /// <summary>設定節點角色；null 表示自動。</summary>
    public FlowOperationResult SetNodeRole(string nodeId, FlowNodeRole? role)
    {
        var node = FlowGraph.FindNode(_document, nodeId);
        if (node is null)
            return FlowOperationResult.Fail("找不到要設定角色的節點。");
        if (!FlowNodeRoles.Supports(node.TypeId))
            return FlowOperationResult.Fail("只有分割、非監督分割與檢測節點可以設定角色。");
        return Mutate(() =>
        {
            node.Role = role;
            return FlowOperationResult.Ok($"已將「{node.DisplayName}」的角色設為「{FlowNodeRoles.DisplayName(role)}」。", node.Id);
        });
    }

    /// <summary>設定節點使用的影像範圍；null 表示跟隨上游。</summary>
    public FlowOperationResult SetNodeImageScope(string nodeId, FlowNodeImageScope? scope)
    {
        var node = FlowGraph.FindNode(_document, nodeId);
        if (node is null)
            return FlowOperationResult.Fail("找不到要設定影像範圍的節點。");
        if (!FlowNodeImageScopes.Supports(node.TypeId))
            return FlowOperationResult.Fail("此類節點不能設定影像範圍。");
        return Mutate(() =>
        {
            node.ImageScope = scope?.Clone();
            return FlowOperationResult.Ok($"已將「{node.DisplayName}」的影像範圍設為「{FlowNodeImageScopes.Describe(scope)}」。", node.Id);
        });
    }

    public FlowOperationResult SetNodeNotes(string nodeId, string? notes)
    {
        var node = FlowGraph.FindNode(_document, nodeId);
        if (node is null)
            return FlowOperationResult.Fail("找不到要更新備註的節點。");

        return Mutate(() =>
        {
            node.Notes = notes?.Trim() ?? "";
            return FlowOperationResult.Ok($"已更新「{node.DisplayName}」的備註。", node.Id);
        });
    }

    public FlowOperationResult MoveNode(string nodeId, double x, double y, bool recordHistory = true)
    {
        var node = FlowGraph.FindNode(_document, nodeId);
        if (node is null)
            return FlowOperationResult.Fail("找不到要移動的節點。");
        if (double.IsNaN(x) || double.IsNaN(y) || double.IsInfinity(x) || double.IsInfinity(y))
            return FlowOperationResult.Fail("節點座標無效。");

        if (!recordHistory)
        {
            node.X = x;
            node.Y = y;
            return FlowOperationResult.Ok($"已移動「{node.DisplayName}」。", node.Id);
        }

        return Mutate(() =>
        {
            node.X = x;
            node.Y = y;
            return FlowOperationResult.Ok($"已移動「{node.DisplayName}」。", node.Id);
        });
    }

    /// <summary>
    /// 原子性一次移動多個節點（例如成對拖曳），只記錄一筆 Undo 快照。
    /// 不夾限座標下界，允許負座標。
    /// </summary>
    public FlowOperationResult MoveNodes(IReadOnlyList<(string NodeId, double X, double Y)> moves, bool recordHistory = true)
    {
        if (moves is null || moves.Count == 0)
            return FlowOperationResult.Fail("沒有要移動的節點。");

        var targets = new List<(FlowNodeRecord Node, double X, double Y)>(moves.Count);
        foreach (var (nodeId, x, y) in moves)
        {
            var node = FlowGraph.FindNode(_document, nodeId);
            if (node is null)
                return FlowOperationResult.Fail("找不到要移動的節點。");
            if (double.IsNaN(x) || double.IsNaN(y) || double.IsInfinity(x) || double.IsInfinity(y))
                return FlowOperationResult.Fail("節點座標無效。");
            targets.Add((node, x, y));
        }

        if (!recordHistory)
        {
            foreach (var (node, x, y) in targets)
            {
                node.X = x;
                node.Y = y;
            }

            return FlowOperationResult.Ok($"已移動 {targets.Count} 個節點。", targets[0].Node.Id);
        }

        return Mutate(() =>
        {
            foreach (var (node, x, y) in targets)
            {
                var current = FlowGraph.FindNode(_document, node.Id);
                if (current is not null)
                {
                    current.X = x;
                    current.Y = y;
                }
            }

            return FlowOperationResult.Ok($"已移動 {targets.Count} 個節點。", targets[0].Node.Id);
        });
    }

    public FlowOperationResult Connect(string fromNodeId, string toNodeId)
    {
        var error = FlowValidator.ValidateNewConnection(_document, fromNodeId, toNodeId);
        if (error is not null)
            return FlowOperationResult.Fail(error);

        return Mutate(() => ConnectInternal(fromNodeId, toNodeId));
    }

    public FlowOperationResult Disconnect(string fromNodeId, string toNodeId)
    {
        var error = FlowValidator.ValidateDisconnect(_document, fromNodeId, toNodeId);
        if (error is not null)
            return FlowOperationResult.Fail(error);

        return Mutate(() =>
        {
            _document.Edges.RemoveAll(e =>
                string.Equals(e.FromNodeId, fromNodeId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.ToNodeId, toNodeId, StringComparison.OrdinalIgnoreCase));

            var report = FlowValidator.Validate(_document);
            if (report.Issues.Any(i => i.Code is "isolated-node" or "missing-view-converter" or "integration-missing-input"))
            {
                // 還原由 Mutate 的失敗路徑處理：先把邊加回去再回傳失敗。
                _document.Edges.Add(new FlowEdgeRecord
                {
                    Id = Guid.NewGuid().ToString("N"),
                    FromNodeId = fromNodeId,
                    ToNodeId = toNodeId
                });
                var issue = report.Issues.First(i => i.Code is "isolated-node" or "missing-view-converter" or "integration-missing-input");
                return FlowOperationResult.Fail("斷開後會產生非法流程狀態：" + issue.Message);
            }

            return FlowOperationResult.Ok("已斷開連線。");
        });
    }

    /// <summary>
    /// 設定綜合判定的連接範圍。輸入節點固定包含且不可移除。
    /// </summary>
    public FlowOperationResult SetIntegrationScope(string integrationNodeId, IReadOnlyList<string>? upstreamIds)
    {
        var node = FlowGraph.FindNode(_document, integrationNodeId);
        if (node is null)
            return FlowOperationResult.Fail("找不到綜合判定節點。");
        if (!string.Equals(node.TypeId, ToolRegistry.IntegrationTypeId, StringComparison.OrdinalIgnoreCase))
            return FlowOperationResult.Fail("只有綜合判定節點可以編輯連接範圍。");

        return Mutate(() => ApplyIntegrationScopeInternal(integrationNodeId, upstreamIds, extraFromId: null));
    }

    public FlowOperationResult AutoLayout()
    {
        return Mutate(() =>
        {
            FlowLayoutEngine.ApplyLeftToRight(_document);
            return FlowOperationResult.Ok("已依由左到右分層完成自動排版。");
        });
    }

    public static string ValidateNodeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new Exceptions.StudioException("節點名稱不可為空白。");
        var trimmed = name.Trim();
        if (trimmed.Length > Format.StudioFormat.MaxNameLength)
            throw new Exceptions.StudioException($"節點名稱不可超過 {Format.StudioFormat.MaxNameLength} 個字元。");
        return trimmed;
    }

    private FlowOperationResult Mutate(Func<FlowOperationResult> action)
    {
        var before = FlowGraph.Clone(_document);
        var result = action();
        if (!result.Success)
        {
            _document = before;
            return result;
        }

        _undo.Add(before);
        if (_undo.Count > MaxHistory)
            _undo.RemoveAt(0);
        _redo.Clear();
        return result;
    }

    private FlowNodeRecord? ResolveFromNode(string? fromNodeId)
    {
        if (!string.IsNullOrWhiteSpace(fromNodeId))
            return FlowGraph.FindNode(_document, fromNodeId);
        if (!string.IsNullOrWhiteSpace(SelectedNodeId))
            return FlowGraph.FindNode(_document, SelectedNodeId);
        return FlowGraph.FindInputNode(_document);
    }

    private FlowNodeRecord CreateNode(string typeId, FlowNodeRecord from, bool attachRightOfFrom = false)
    {
        var descriptor = ToolRegistry.GetRequired(typeId);
        var baseName = descriptor.DisplayName;
        var name = AllocateDisplayName(baseName);
        var fromVisual = FlowPairing.GetVisualBounds(_document, from);
        double x = attachRightOfFrom
            ? fromVisual.X + FlowLayoutMetrics.NodeWidth
            : fromVisual.X + fromVisual.Width + FlowLayoutMetrics.LayerGapX;
        double y = fromVisual.Y;
        return new FlowNodeRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            TypeId = typeId,
            DisplayName = name,
            Notes = "",
            Enabled = true,
            X = x,
            Y = y
        };
    }

    private string AllocateDisplayName(string baseName)
    {
        if (_document.Nodes.All(n => !string.Equals(n.DisplayName, baseName, StringComparison.OrdinalIgnoreCase)))
            return baseName;
        for (int i = 2; i < 1000; i++)
        {
            var candidate = $"{baseName} {i}";
            if (_document.Nodes.All(n => !string.Equals(n.DisplayName, candidate, StringComparison.OrdinalIgnoreCase)))
                return candidate;
        }

        return baseName + " " + Guid.NewGuid().ToString("N")[..4];
    }

    private FlowOperationResult ConnectInternal(string fromNodeId, string toNodeId)
    {
        var error = FlowValidator.ValidateNewConnection(_document, fromNodeId, toNodeId);
        if (error is not null)
            return FlowOperationResult.Fail(error);

        _document.Edges.Add(new FlowEdgeRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            FromNodeId = fromNodeId,
            ToNodeId = toNodeId
        });
        return FlowOperationResult.Ok("已建立連線。");
    }

    private FlowOperationResult ApplyIntegrationScopeInternal(string integrationNodeId, IReadOnlyList<string>? upstreamIds, string? extraFromId)
    {
        var input = FlowGraph.FindInputNode(_document);
        if (input is null)
            return FlowOperationResult.Fail("流程缺少輸入節點，無法設定綜合判定連接範圍。");

        var desired = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { input.Id };
        if (upstreamIds is not null)
        {
            foreach (var id in upstreamIds)
            {
                if (!string.IsNullOrWhiteSpace(id))
                    desired.Add(id.Trim());
            }
        }

        if (!string.IsNullOrWhiteSpace(extraFromId))
            desired.Add(extraFromId);

        desired.Remove(integrationNodeId);

        foreach (var id in desired)
        {
            if (FlowGraph.FindNode(_document, id) is null)
                return FlowOperationResult.Fail("連接範圍含有不存在的節點。");
        }

        _document.Edges.RemoveAll(e => string.Equals(e.ToNodeId, integrationNodeId, StringComparison.OrdinalIgnoreCase));

        foreach (var fromId in desired.OrderBy(id => id, StringComparer.Ordinal))
        {
            var link = ConnectInternal(fromId, integrationNodeId);
            if (!link.Success)
                return link;
        }

        if (!FlowGraph.HasEdge(_document, input.Id, integrationNodeId))
            return FlowOperationResult.Fail("綜合判定必須固定連接輸入節點。");

        return FlowOperationResult.Ok("已更新綜合判定連接範圍，輸入節點固定參與。", integrationNodeId);
    }
}

