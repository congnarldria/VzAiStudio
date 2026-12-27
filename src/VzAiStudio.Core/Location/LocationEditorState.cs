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

    /// <summary>目前以「選取／移動」工具選取的關鍵點識別碼；null 表示未選取。</summary>
    public string? SelectedId { get; private set; }

    /// <summary>目前選取的關鍵點；若已被復原或刪除則回傳 null。</summary>
    public LocationPoint? SelectedPoint =>
        SelectedId is null ? null : Points.FirstOrDefault(p => string.Equals(p.Id, SelectedId, StringComparison.Ordinal));

    /// <summary>清除選取狀態。</summary>
    public void ClearSelection() => SelectedId = null;

    /// <summary>
    /// 命中測試：回傳座標 (x, y) 落在哪一個關鍵點（含快速定位旋轉框）內。
    /// 旋轉框會先把座標轉回框的局部座標再判斷；tolerance 為額外容許距離（影像像素），方便點選很小的點。
    /// 多個重疊時取中心最近者；隱藏的關鍵點或隱藏類別不參與命中。
    /// </summary>
    public LocationPoint? HitTest(double x, double y, double tolerance = 0)
    {
        LocationPoint? best = null;
        double bestDist = double.MaxValue;
        foreach (var p in Points)
        {
            if (!p.Visible)
                continue;
            var cls = Palette.Classes.FirstOrDefault(c => c.Id == p.ClassId);
            if (cls is { Visible: false })
                continue;
            if (!ContainsPoint(p, x, y, Math.Max(0, tolerance)))
                continue;
            double dx = p.X - x, dy = p.Y - y;
            double d = dx * dx + dy * dy;
            if (d <= bestDist)
            {
                best = p;
                bestDist = d;
            }
        }

        return best;
    }

    /// <summary>在座標處選取關鍵點；點到空白處則取消選取。回傳是否有選到。</summary>
    public bool SelectAt(double x, double y, double tolerance = 0)
    {
        var hit = HitTest(x, y, tolerance);
        SelectedId = hit?.Id;
        return hit is not null;
    }

    /// <summary>記錄一次可復原的快照（拖曳開始、實際移動前呼叫）。</summary>
    public void RecordUndo() => PushUndo();

    /// <summary>
    /// 把目前選取的關鍵點中心移到 (x, y)，並限制在影像範圍內。
    /// 回傳座標是否真的改變。呼叫端負責在拖曳開始前記錄復原快照。
    /// </summary>
    public bool MoveSelectedTo(double x, double y)
    {
        var p = SelectedPoint;
        if (p is null)
            return false;
        double nx = Math.Clamp(x, 0, Width);
        double ny = Math.Clamp(y, 0, Height);
        if (Math.Abs(nx - p.X) < 1e-9 && Math.Abs(ny - p.Y) < 1e-9)
            return false;
        p.X = nx;
        p.Y = ny;
        return true;
    }

    /// <summary>
    /// 以測試／推理結果取代目前關鍵點（可復原）。旋轉框的寬、高、角度一併保留在關鍵點資料中，
    /// 與既有存檔格式相容。
    /// </summary>
    public void ReplacePointsFromTestResult(IEnumerable<LocationPoint> points)
    {
        PushUndo();
        Points.Clear();
        Points.AddRange(points.Select(p =>
        {
            var c = p.Clone();
            c.ClampTo(Width, Height);
            return c;
        }));
        Boxes.Clear();
        SelectedId = null;
    }

    private static bool ContainsPoint(LocationPoint p, double x, double y, double tolerance)
    {
        double w = Math.Max(2, p.Width);
        double h = Math.Max(2, p.Height > 0 ? p.Height : p.Width);
        double dx = x - p.X, dy = y - p.Y;
        if (Math.Abs(p.AngleDeg) > 1e-6)
        {
            double rad = -p.AngleDeg * Math.PI / 180.0;
            double cos = Math.Cos(rad), sin = Math.Sin(rad);
            double lx = dx * cos - dy * sin;
            double ly = dx * sin + dy * cos;
            dx = lx;
            dy = ly;
        }

        return Math.Abs(dx) <= w / 2 + tolerance && Math.Abs(dy) <= h / 2 + tolerance;
    }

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
