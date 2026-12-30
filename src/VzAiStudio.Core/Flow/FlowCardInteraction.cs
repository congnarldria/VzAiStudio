namespace VzAiStudio.Core.Flow;

public enum FlowCardPressAction
{
    Ignored,
    Deselected,
    Selected,
    OpenWorkspace
}

/// <summary>
/// 流程卡的左鍵互動：單擊只選取並準備拖曳，雙擊清除拖曳狀態後才切換內嵌工作區。
/// 成對卡片以左右半邊分別選取，拖曳時整組移動。
/// </summary>
public sealed class FlowCardInteraction
{
    public const string Hint = "單擊選取／拖曳，雙擊切換模組工作區";

    private FlowEditorState? _editor;
    private string? _dragNodeId;
    private string? _dragPairModuleId;
    private string? _selectedNodeId;
    private double _dragStartX;
    private double _dragStartY;
    private double _dragOriginX;
    private double _dragOriginY;
    private double _dragPairModuleOriginX;
    private double _dragPairModuleOriginY;
    private bool _dragging;

    /// <summary>已按下卡片，等待移動或正在拖曳。</summary>
    public bool IsDragPending => _dragNodeId is not null;
    public bool IsDragging => _dragging;
    public string? LastNodeId => _selectedNodeId;

    public static FlowNodeRecord? HitNode(FlowDocument document, double x, double y)
    {
        // 獨立節點繪製在配對節點之上，依繪製順序由上而下命中。
        var standalones = FlowPairing.GetStandaloneNodes(document);
        for (int i = standalones.Count - 1; i >= 0; i--)
        {
            var n = standalones[i];
            if (x >= n.X && x <= n.X + FlowLayoutMetrics.NodeWidth &&
                y >= n.Y && y <= n.Y + FlowLayoutMetrics.NodeHeight)
                return n;
        }

        var pairs = FlowPairing.GetPairs(document);
        for (int i = pairs.Count - 1; i >= 0; i--)
        {
            var pair = pairs[i];
            if (x >= pair.X && x <= pair.X + pair.Width &&
                y >= pair.Y && y <= pair.Y + pair.Height)
            {
                return x < pair.X + FlowLayoutMetrics.NodeWidth
                    ? pair.ViewConverter
                    : pair.Module;
            }
        }

        return null;
    }

    public FlowCardPressAction Press(FlowEditorState editor, double x, double y, int clickCount, bool isAction = false)
    {
        if (isAction)
            return FlowCardPressAction.Ignored;

        // 每次新的按下都不沿用前一次的拖曳起點。
        Reset();
        var node = HitNode(editor.Document, x, y);
        if (node is null)
        {
            editor.SelectedNodeId = null;
            return FlowCardPressAction.Deselected;
        }

        editor.SelectedNodeId = node.Id;
        _selectedNodeId = node.Id;

        if (clickCount == 2)
            return FlowCardPressAction.OpenWorkspace;
        if (clickCount != 1)
            return FlowCardPressAction.Selected;

        _editor = editor;
        var pair = FlowPairing.FindPairForNode(editor.Document, node.Id);
        if (pair is not null)
        {
            _dragNodeId = pair.ViewConverter.Id;
            _dragOriginX = pair.ViewConverter.X;
            _dragOriginY = pair.ViewConverter.Y;
            _dragPairModuleId = pair.Module.Id;
            _dragPairModuleOriginX = pair.Module.X;
            _dragPairModuleOriginY = pair.Module.Y;
        }
        else
        {
            _dragNodeId = node.Id;
            _dragOriginX = node.X;
            _dragOriginY = node.Y;
        }

        _dragStartX = x;
        _dragStartY = y;
        return FlowCardPressAction.Selected;
    }

    /// <summary>移動至目前座標；有實際移動卡片時回傳 true。</summary>
    public bool Move(FlowEditorState editor, double x, double y, bool leftButtonPressed)
    {
        if (_dragNodeId is null || !leftButtonPressed)
            return false;
        if (!ReferenceEquals(_editor, editor))
        {
            Reset();
            return false;
        }

        var dx = x - _dragStartX;
        var dy = y - _dragStartY;
        if (!_dragging && Math.Abs(dx) < 3 && Math.Abs(dy) < 3)
            return false;

        _dragging = true;
        // 允許負座標，節點可移入畫布置中時左側的空白區；座標只存在 flow.vzflow.json，載入、連線、Undo/Redo 皆支援負值。
        double nextX = _dragOriginX + dx;
        double nextY = _dragOriginY + dy;
        if (_dragPairModuleId is not null)
        {
            editor.MoveNodes(
                new[]
                {
                    (_dragNodeId, nextX, nextY),
                    (_dragPairModuleId, nextX + FlowLayoutMetrics.NodeWidth, nextY)
                },
                recordHistory: false);
        }
        else
        {
            editor.MoveNode(_dragNodeId, nextX, nextY, recordHistory: false);
        }
        return true;
    }

    /// <summary>結束手勢並清除狀態。回傳是否處理了卡片手勢，以及流程是否有變更。</summary>
    public (bool Handled, bool Edited) Release(FlowEditorState? editor)
    {
        if (_dragNodeId is null || editor is null)
            return (false, false);

        bool edited = false;
        try
        {
            if (_dragging && ReferenceEquals(_editor, editor))
            {
                if (_dragPairModuleId is not null)
                {
                    var vc = FlowGraph.FindNode(editor.Document, _dragNodeId);
                    var mod = FlowGraph.FindNode(editor.Document, _dragPairModuleId);
                    if (vc is not null && mod is not null)
                    {
                        // 拖曳過程不寫歷史，結束時先還原起點再用 MoveNodes 寫入單筆 Undo 快照。
                        var vx = vc.X;
                        var vy = vc.Y;
                        vc.X = _dragOriginX;
                        vc.Y = _dragOriginY;
                        mod.X = _dragPairModuleOriginX;
                        mod.Y = _dragPairModuleOriginY;
                        editor.MoveNodes(
                            new[]
                            {
                                (_dragNodeId, vx, vy),
                                (_dragPairModuleId, vx + FlowLayoutMetrics.NodeWidth, vy)
                            },
                            recordHistory: true);
                        edited = true;
                    }
                }
                else
                {
                    var node = FlowGraph.FindNode(editor.Document, _dragNodeId);
                    if (node is not null)
                    {
                        // 拖曳過程不寫歷史，結束時再記錄一次，避免 Undo 被座標碎片填滿。
                        var x = node.X;
                        var y = node.Y;
                        node.X = _dragOriginX;
                        node.Y = _dragOriginY;
                        editor.MoveNode(_dragNodeId, x, y, recordHistory: true);
                        edited = true;
                    }
                }
            }
        }
        finally
        {
            var last = _selectedNodeId;
            Reset();
            _selectedNodeId = last;
        }
        return (true, edited);
    }

    public void Reset()
    {
        _editor = null;
        _dragNodeId = null;
        _dragPairModuleId = null;
        _selectedNodeId = null;
        _dragging = false;
    }
}
