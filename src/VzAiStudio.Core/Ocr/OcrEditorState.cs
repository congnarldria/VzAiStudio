namespace VzAiStudio.Core.Ocr;

public sealed class OcrEditorState
{
    private readonly Stack<List<OcrCharBox>> _undo = new();
    private readonly Stack<List<OcrCharBox>> _redo = new();

    public OcrEditorState(int width, int height, OcrPalette palette)
    {
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        Palette = palette;
        Ignore = new byte[Width * Height];
    }

    public int Width { get; }
    public int Height { get; }
    public OcrPalette Palette { get; }
    public List<OcrCharBox> Boxes { get; } = new();
    public byte[] Ignore { get; }
    public List<OcrCharBox> PendingQuickBoxes { get; } = new();

    public OcrCharBox AddFreeBox(double x0, double y0, double x1, double y1)
    {
        Push();
        var box = new OcrCharBox
        {
            ClassId = Palette.UseDefaultLabel ? Palette.DefaultLabelId : Palette.SelectedLabelId,
            X = Math.Min(x0, x1),
            Y = Math.Min(y0, y1),
            Width = Math.Abs(x1 - x0),
            Height = Math.Abs(y1 - y0)
        };
        box.ClampTo(Width, Height);
        var cls = Palette.Classes.FirstOrDefault(c => c.Id == box.ClassId);
        box.Text = cls?.Character ?? "";
        Boxes.Add(box);
        return box;
    }

    public OcrCharBox AddStandardBox(double cx, double cy)
    {
        return AddFreeBox(cx - Palette.StandardBoxWidth / 2, cy - Palette.StandardBoxHeight / 2,
            cx + Palette.StandardBoxWidth / 2, cy + Palette.StandardBoxHeight / 2);
    }

    public void BeginQuickBox(double x0, double y0, double x1, double y1)
    {
        var box = new OcrCharBox
        {
            X = Math.Min(x0, x1),
            Y = Math.Min(y0, y1),
            Width = Math.Abs(x1 - x0),
            Height = Math.Abs(y1 - y0)
        };
        box.ClampTo(Width, Height);
        PendingQuickBoxes.Add(box);
    }

    public List<OcrCharBox> CommitQuickLabel(string text)
    {
        Push();
        var assigned = OcrQuickAnnotator.Assign(PendingQuickBoxes, text, Palette);
        Boxes.AddRange(assigned);
        PendingQuickBoxes.Clear();
        return assigned;
    }

    public void EditBox(string id, double? x = null, double? y = null, double? w = null, double? h = null, double? angle = null, string? text = null)
    {
        var box = Boxes.FirstOrDefault(b => b.Id == id);
        if (box is null)
            return;
        Push();
        if (x is not null) box.X = x.Value;
        if (y is not null) box.Y = y.Value;
        if (w is not null) box.Width = w.Value;
        if (h is not null) box.Height = h.Value;
        if (angle is not null) box.AngleDeg = angle.Value;
        if (text is not null)
        {
            box.Text = text;
            var cls = OcrPaletteService.FindByChar(Palette, text);
            if (cls is not null)
                box.ClassId = cls.Id;
        }

        box.ClampTo(Width, Height);
    }

    public bool Undo()
    {
        if (_undo.Count == 0) return false;
        _redo.Push(Boxes.Select(b => b.Clone()).ToList());
        Boxes.Clear();
        Boxes.AddRange(_undo.Pop());
        return true;
    }

    public void Load(IEnumerable<OcrCharBox> boxes, byte[]? ignore)
    {
        Boxes.Clear();
        Boxes.AddRange(boxes.Select(b => b.Clone()));
        if (ignore is not null && ignore.Length >= Ignore.Length)
            Buffer.BlockCopy(ignore, 0, Ignore, 0, Ignore.Length);
        _undo.Clear();
        _redo.Clear();
    }

    private void Push()
    {
        _undo.Push(Boxes.Select(b => b.Clone()).ToList());
        _redo.Clear();
    }
}
