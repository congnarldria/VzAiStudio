namespace VzAiStudio.Core.Location;

/// <summary>定位標注編輯狀態：精確點、快速定位、複製貼上、不學習區。</summary>
public sealed class LocationEditorState
{
    private readonly Stack<Snapshot> _undo = new();
    private readonly Stack<Snapshot> _redo = new();
    private List<LocationPoint> _clipboard = new();

    public LocationEditorState(int width, int height, LocationPalette palette)
    {
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        Palette = palette;
        Ignore = new byte[Width * Height];
    }

    public int Width { get; }
    public int Height { get; }
    public LocationPalette Palette { get; }
    public List<LocationPoint> Points { get; } = new();
    public List<LocationRotatedBox> Boxes { get; } = new();
    public byte[] Ignore { get; }
    public LocationTool Tool { get; set; } = LocationTool.PrecisePoint;

    public LocationPoint AddPoint(double x, double y)
    {
        PushUndo();
        var cls = Palette.UseDefaultLabel ? Palette.DefaultLabelId : Palette.SelectedLabelId;
        var p = new LocationPoint
        {
            ClassId = cls,
            X = x,
            Y = y,
            Width = Palette.PointSize,
            Height = Palette.PointSize
        };
        p.ClampTo(Width, Height);
        Points.Add(p);
        return p;
    }

    public LocationRotatedBox AddQuickLocate(double x0, double y0, double x1, double y1, double x2, double y2)
    {
        PushUndo();
        double dx = x1 - x0, dy = y1 - y0;
        double angle = Math.Atan2(dy, dx) * 180.0 / Math.PI;
        double width = Math.Max(2, Math.Sqrt(dx * dx + dy * dy));
        double nx = -dy, ny = dx;
        double nlen = Math.Max(1e-6, Math.Sqrt(nx * nx + ny * ny));
        double height = Math.Max(2, Math.Abs((x2 - x0) * nx / nlen + (y2 - y0) * ny / nlen));
        var box = new LocationRotatedBox
        {
            ClassId = Palette.UseDefaultLabel ? Palette.DefaultLabelId : Palette.SelectedLabelId,
            Cx = (x0 + x1) * 0.5,
            Cy = (y0 + y1) * 0.5,
            Width = width,
            Height = height,
            AngleDeg = angle
        };
        Boxes.Add(box);
        var p = new LocationPoint
        {
            ClassId = box.ClassId,
            X = box.Cx,
            Y = box.Cy,
            Width = box.Width,
            Height = box.Height,
            AngleDeg = box.AngleDeg
        };
        p.ClampTo(Width, Height);
        Points.Add(p);
        return box;
    }

    public void PaintIgnore(int x, int y, int radius)
    {
        PushUndo();
        for (int yy = y - radius; yy <= y + radius; yy++)
        for (int xx = x - radius; xx <= x + radius; xx++)
        {
            if (xx < 0 || yy < 0 || xx >= Width || yy >= Height)
                continue;
            if ((xx - x) * (xx - x) + (yy - y) * (yy - y) <= radius * radius)
                Ignore[yy * Width + xx] = 1;
        }
    }

    public void CopySelected(IEnumerable<string>? ids = null)
    {
        var set = ids?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _clipboard = Points.Where(p => set is null || set.Contains(p.Id)).Select(p => p.Clone()).ToList();
    }

    public void PasteClipboard(double dx = 8, double dy = 8)
    {
        if (_clipboard.Count == 0)
            return;
        PushUndo();
        foreach (var src in _clipboard)
        {
            var p = src.Clone();
            p.Id = Guid.NewGuid().ToString("N");
            p.X += dx;
            p.Y += dy;
            p.ClampTo(Width, Height);
            Points.Add(p);
        }
    }

    public bool Undo()
    {
        if (_undo.Count == 0)
            return false;
        _redo.Push(Capture());
        Restore(_undo.Pop());
        return true;
    }

    public bool Redo()
    {
        if (_redo.Count == 0)
            return false;
        _undo.Push(Capture());
        Restore(_redo.Pop());
        return true;
    }

    public void Load(IEnumerable<LocationPoint> points, IEnumerable<LocationRotatedBox>? boxes, byte[]? ignore)
    {
        Points.Clear();
        Points.AddRange(points.Select(p => p.Clone()));
        Boxes.Clear();
        if (boxes is not null)
            Boxes.AddRange(boxes);
        if (ignore is not null && ignore.Length >= Ignore.Length)
            Buffer.BlockCopy(ignore, 0, Ignore, 0, Ignore.Length);
        _undo.Clear();
        _redo.Clear();
    }

    private void PushUndo()
    {
        _undo.Push(Capture());
        _redo.Clear();
    }

    private Snapshot Capture() => new(Points.Select(p => p.Clone()).ToList(), Boxes.ToList(), (byte[])Ignore.Clone());

    private void Restore(Snapshot s)
    {
        Points.Clear();
        Points.AddRange(s.Points);
        Boxes.Clear();
        Boxes.AddRange(s.Boxes);
        Buffer.BlockCopy(s.Ignore, 0, Ignore, 0, Ignore.Length);
    }

    private sealed record Snapshot(List<LocationPoint> Points, List<LocationRotatedBox> Boxes, byte[] Ignore);
}
