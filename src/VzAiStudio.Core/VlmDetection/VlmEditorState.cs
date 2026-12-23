namespace VzAiStudio.Core.VlmDetection;

/// <summary>VLM 標注編輯狀態：框選、不學習區與 Undo。</summary>
public sealed class VlmEditorState
{
    private readonly Stack<Snapshot> _undo = new();
    private readonly Stack<Snapshot> _redo = new();

    public VlmEditorState(int width, int height, VlmPalette palette)
    {
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        Palette = palette;
        Ignore = new byte[Width * Height];
    }

    public int Width { get; }
    public int Height { get; }
    public VlmPalette Palette { get; }
    public List<VlmBox> Boxes { get; } = [];
    public byte[] Ignore { get; }
    public int IgnoreBrushSize { get; set; } = 8;
    public VlmBox? Selected { get; set; }

    public void PushUndo()
    {
        _undo.Push(Take());
        _redo.Clear();
    }

    public bool Undo()
    {
        if (_undo.Count == 0) return false;
        _redo.Push(Take());
        Restore(_undo.Pop());
        return true;
    }

    public bool Redo()
    {
        if (_redo.Count == 0) return false;
        _undo.Push(Take());
        Restore(_redo.Pop());
        return true;
    }

    public VlmBox AddFreeBox(double x0, double y0, double x1, double y1)
    {
        PushUndo();
        var box = new VlmBox
        {
            ClassId = CurrentClassId(),
            ClassName = Palette.Classes.FirstOrDefault(c => c.Id == CurrentClassId())?.Name ?? "",
            X = Math.Min(x0, x1),
            Y = Math.Min(y0, y1),
            Width = Math.Abs(x1 - x0),
            Height = Math.Abs(y1 - y0),
            Score = 1
        };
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

    public void Load(IEnumerable<VlmBox> boxes, byte[]? ignore)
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

    private Snapshot Take() => new()
    {
        Boxes = Boxes.Select(b => b.Clone()).ToList(),
        Ignore = (byte[])Ignore.Clone()
    };

    private void Restore(Snapshot snap)
    {
        Boxes.Clear();
        Boxes.AddRange(snap.Boxes.Select(b => b.Clone()));
        Buffer.BlockCopy(snap.Ignore, 0, Ignore, 0, Ignore.Length);
        Selected = null;
    }

    private sealed class Snapshot
    {
        public List<VlmBox> Boxes { get; set; } = new();
        public byte[] Ignore { get; set; } = [];
    }
}
