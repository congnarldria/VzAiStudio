using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Detection;

/// <summary>檢測標注編輯狀態：自由框、標準框、不學習區、智能標注與 Undo。</summary>
public sealed class DetectionEditorState
{
    private readonly Stack<EditorSnapshot> _undo = new();
    private readonly Stack<EditorSnapshot> _redo = new();

    public DetectionEditorState(int width, int height, DetectionPalette palette)
    {
        Width = width;
        Height = height;
        Palette = palette;
        Ignore = new byte[width * height];
        Boxes = [];
    }

    public int Width { get; }
    public int Height { get; }
    public DetectionPalette Palette { get; }
    public List<DetectionBox> Boxes { get; }
    public byte[] Ignore { get; }
    public DetectionTool Tool { get; set; } = DetectionTool.FreeBox;
    public int IgnoreBrushSize { get; set; } = 8;
    public DetectionBox? Selected { get; set; }

    public void PushUndo()
    {
        _undo.Push(Snapshot());
        _redo.Clear();
    }

    public bool Undo()
    {
        if (_undo.Count == 0)
            return false;
        _redo.Push(Snapshot());
        Restore(_undo.Pop());
        return true;
    }

    public bool Redo()
    {
        if (_redo.Count == 0)
            return false;
        _undo.Push(Snapshot());
        Restore(_redo.Pop());
        return true;
    }

    public DetectionBox AddFreeBox(double x0, double y0, double x1, double y1)
    {
        PushUndo();
        var box = DetectionBoxGeometry.FromDrag(x0, y0, x1, y1, CurrentClassId());
        box.ClampTo(Width, Height);
        Boxes.Add(box);
        Selected = box;
        return box;
    }

    public DetectionBox AddStandardBox(double cx, double cy)
    {
        PushUndo();
        var box = DetectionBoxGeometry.PlaceStandard(cx, cy, Palette.StandardBoxWidth, Palette.StandardBoxHeight, CurrentClassId());
        box.ClampTo(Width, Height);
        Boxes.Add(box);
        Selected = box;
        return box;
    }

    public void PaintIgnore(int x, int y)
    {
        int r = Math.Max(1, IgnoreBrushSize);
        for (int yy = y - r; yy <= y + r; yy++)
        {
            for (int xx = x - r; xx <= x + r; xx++)
            {
                if ((uint)xx >= (uint)Width || (uint)yy >= (uint)Height)
                    continue;
                if ((xx - x) * (xx - x) + (yy - y) * (yy - y) <= r * r)
                    Ignore[yy * Width + xx] = 1;
            }
        }
    }

    public bool ApplySmart(RgbImageBuffer image, IReadOnlyList<SmartAnnotationStroke> strokes)
    {
        var proposal = DetectionSmartAnnotator.Propose(image, strokes, CurrentClassId());
        if (!proposal.Success || proposal.Box is null)
            return false;
        PushUndo();
        proposal.Box.ClampTo(Width, Height);
        Boxes.Add(proposal.Box);
        Selected = proposal.Box;
        return true;
    }

    public void Load(IEnumerable<DetectionBox> boxes, byte[]? ignore)
    {
        Boxes.Clear();
        Boxes.AddRange(boxes.Select(b => b.Clone()));
        Array.Clear(Ignore);
        if (ignore is not null && ignore.Length == Ignore.Length)
            Buffer.BlockCopy(ignore, 0, Ignore, 0, Ignore.Length);
        _undo.Clear();
        _redo.Clear();
    }

    private byte CurrentClassId() =>
        Palette.UseDefaultLabel ? Palette.DefaultLabelId : Palette.SelectedLabelId;

    private EditorSnapshot Snapshot() => new()
    {
        Boxes = Boxes.Select(b => b.Clone()).ToList(),
        Ignore = (byte[])Ignore.Clone()
    };

    private void Restore(EditorSnapshot snap)
    {
        Boxes.Clear();
        Boxes.AddRange(snap.Boxes.Select(b => b.Clone()));
        Buffer.BlockCopy(snap.Ignore, 0, Ignore, 0, Ignore.Length);
        Selected = null;
    }

    private sealed class EditorSnapshot
    {
        public List<DetectionBox> Boxes { get; set; } = new();
        public byte[] Ignore { get; set; } = [];
    }
}
