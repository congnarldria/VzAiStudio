namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 差異區塊 Undo／Redo。只保存 dirty-rect 內的三層像素，最多 30 步，避免大圖爆記憶體。
/// </summary>
public sealed class MaskUndoStack
{
    private readonly int _maxSteps;
    private readonly List<MaskDelta> _undo = new();
    private readonly List<MaskDelta> _redo = new();

    public MaskUndoStack(int maxSteps = MaskLimits.MaxUndoSteps)
    {
        _maxSteps = Math.Max(1, maxSteps);
    }

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public int UndoCount => _undo.Count;

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
    }

    public void Push(MaskCanvas before, MaskCanvas after)
    {
        var rect = after.ComputeDirtyBounds(before);
        if (rect.Width <= 0 || rect.Height <= 0)
            return;

        _undo.Add(Capture(before, after, rect));
        if (_undo.Count > _maxSteps)
            _undo.RemoveAt(0);
        _redo.Clear();
    }

    public bool Undo(MaskCanvas canvas)
    {
        if (_undo.Count == 0)
            return false;
        var delta = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        Apply(canvas, delta, useBefore: true);
        _redo.Add(delta);
        return true;
    }

    public bool Redo(MaskCanvas canvas)
    {
        if (_redo.Count == 0)
            return false;
        var delta = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        Apply(canvas, delta, useBefore: false);
        _undo.Add(delta);
        return true;
    }

    private static MaskDelta Capture(MaskCanvas before, MaskCanvas after, MaskRect rect)
    {
        int n = rect.Width * rect.Height;
        var delta = new MaskDelta
        {
            Rect = rect,
            BeforeDefect = new ushort[n],
            AfterDefect = new ushort[n],
            BeforeFocus = new byte[n],
            AfterFocus = new byte[n],
            BeforeIgnore = new byte[n],
            AfterIgnore = new byte[n]
        };
        int k = 0;
        for (int y = rect.Y; y < rect.Bottom; y++)
        {
            for (int x = rect.X; x < rect.Right; x++)
            {
                int i = before.Index(x, y);
                delta.BeforeDefect[k] = before.Defect[i];
                delta.AfterDefect[k] = after.Defect[i];
                delta.BeforeFocus[k] = before.Focus[i];
                delta.AfterFocus[k] = after.Focus[i];
                delta.BeforeIgnore[k] = before.Ignore[i];
                delta.AfterIgnore[k] = after.Ignore[i];
                k++;
            }
        }

        return delta;
    }

    private static void Apply(MaskCanvas canvas, MaskDelta delta, bool useBefore)
    {
        var defect = useBefore ? delta.BeforeDefect : delta.AfterDefect;
        var focus = useBefore ? delta.BeforeFocus : delta.AfterFocus;
        var ignore = useBefore ? delta.BeforeIgnore : delta.AfterIgnore;
        int k = 0;
        var rect = delta.Rect;
        for (int y = rect.Y; y < rect.Bottom; y++)
        {
            for (int x = rect.X; x < rect.Right; x++)
            {
                if (!canvas.InBounds(x, y))
                    continue;
                int i = canvas.Index(x, y);
                canvas.Defect[i] = defect[k];
                canvas.Focus[i] = focus[k];
                canvas.Ignore[i] = ignore[k];
                k++;
            }
        }
    }

    private sealed class MaskDelta
    {
        public MaskRect Rect { get; init; }
        public ushort[] BeforeDefect { get; init; } = [];
        public ushort[] AfterDefect { get; init; } = [];
        public byte[] BeforeFocus { get; init; } = [];
        public byte[] AfterFocus { get; init; } = [];
        public byte[] BeforeIgnore { get; init; } = [];
        public byte[] AfterIgnore { get; init; } = [];
    }
}
