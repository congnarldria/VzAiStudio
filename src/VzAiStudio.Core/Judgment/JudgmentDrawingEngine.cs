using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.Core.Judgment;

/// <summary>
/// 位置與聚集度繪製：鋼筆、鉛筆、兩點圓、魔術棒（純 C#）、快速標注。支援多區與再次編輯。
/// </summary>
public sealed class JudgmentDrawingEngine
{
    public JudgmentDrawTool Tool { get; set; } = JudgmentDrawTool.Pen;
    public int BrushSize { get; set; } = 6;
    public double MagicWandTolerance { get; set; } = 24;
    public bool EditExisting { get; set; }
    public List<JudgmentRegionShape> Regions { get; } = new();
    public JudgmentRegionShape? SelectedRegion { get; private set; }

    private readonly List<JudgmentPoint> _stroke = new();
    private JudgmentPoint? _circleStart;

    public void Load(IEnumerable<JudgmentRegionShape> regions)
    {
        Regions.Clear();
        Regions.AddRange(regions.Select(r => r.Clone()));
        SelectedRegion = Regions.LastOrDefault();
    }

    public void Select(string? regionId)
    {
        SelectedRegion = Regions.FirstOrDefault(r => string.Equals(r.Id, regionId, StringComparison.OrdinalIgnoreCase));
    }

    public void DeleteSelected()
    {
        if (SelectedRegion is null)
            return;
        Regions.Remove(SelectedRegion);
        SelectedRegion = Regions.LastOrDefault();
    }

    public void BeginStroke(double x, double y)
    {
        _stroke.Clear();
        _stroke.Add(new JudgmentPoint(x, y));
        if (Tool == JudgmentDrawTool.TwoPointCircle)
            _circleStart = new JudgmentPoint(x, y);
    }

    public void AddStrokePoint(double x, double y)
    {
        if (_stroke.Count == 0)
            _stroke.Add(new JudgmentPoint(x, y));
        else
            _stroke.Add(new JudgmentPoint(x, y));
    }

    public JudgmentRegionShape? EndStroke(double x, double y, RgbImageBuffer? image = null)
    {
        AddStrokePoint(x, y);
        JudgmentRegionShape? created = Tool switch
        {
            JudgmentDrawTool.Pen => FinishPolygon("鋼筆區域"),
            JudgmentDrawTool.Pencil => FinishPencil(image),
            JudgmentDrawTool.TwoPointCircle => FinishCircle(),
            JudgmentDrawTool.MagicWand => FinishMagicWand(image, (int)Math.Round(x), (int)Math.Round(y)),
            JudgmentDrawTool.QuickLabel => FinishQuickLabel(image, (int)Math.Round(x), (int)Math.Round(y)),
            _ => FinishPolygon("區域")
        };

        _stroke.Clear();
        _circleStart = null;
        if (created is not null)
        {
            if (EditExisting && SelectedRegion is not null)
            {
                // 再次編輯既有區域：以新輪廓取代選取區。
                SelectedRegion.Points = created.Points;
                SelectedRegion.IsTwoPointCircle = created.IsTwoPointCircle;
                SelectedRegion.CircleX1 = created.CircleX1;
                SelectedRegion.CircleY1 = created.CircleY1;
                SelectedRegion.CircleX2 = created.CircleX2;
                SelectedRegion.CircleY2 = created.CircleY2;
                return SelectedRegion;
            }

            Regions.Add(created);
            SelectedRegion = created;
        }

        return created;
    }

    public JudgmentRegionShape CreateTwoPointCircle(double x1, double y1, double x2, double y2, string name = "兩點圓")
    {
        var shape = new JudgmentRegionShape
        {
            Name = name,
            IsTwoPointCircle = true,
            CircleX1 = x1,
            CircleY1 = y1,
            CircleX2 = x2,
            CircleY2 = y2,
            Points = JudgmentGeometry.ShapePolygon(new JudgmentRegionShape
            {
                IsTwoPointCircle = true,
                CircleX1 = x1,
                CircleY1 = y1,
                CircleX2 = x2,
                CircleY2 = y2
            })
        };
        Regions.Add(shape);
        SelectedRegion = shape;
        return shape;
    }

    private JudgmentRegionShape? FinishPolygon(string name)
    {
        if (_stroke.Count < 3)
            return null;
        return new JudgmentRegionShape { Name = name, Points = Simplify(_stroke) };
    }

    private JudgmentRegionShape? FinishPencil(RgbImageBuffer? image)
    {
        if (_stroke.Count == 0)
            return null;
        int radius = Math.Max(1, BrushSize / 2);
        var points = new List<JudgmentPoint>();
        foreach (var p in _stroke)
        {
            for (int a = 0; a < 12; a++)
            {
                double ang = a * Math.PI * 2 / 12.0;
                points.Add(new JudgmentPoint(p.X + Math.Cos(ang) * radius, p.Y + Math.Sin(ang) * radius));
            }
        }

        _ = image;
        return new JudgmentRegionShape { Name = "鉛筆區域", Points = ConvexHull(points) };
    }

    private JudgmentRegionShape? FinishCircle()
    {
        if (_circleStart is null || _stroke.Count == 0)
            return null;
        var end = _stroke[^1];
        return new JudgmentRegionShape
        {
            Name = "兩點圓",
            IsTwoPointCircle = true,
            CircleX1 = _circleStart.Value.X,
            CircleY1 = _circleStart.Value.Y,
            CircleX2 = end.X,
            CircleY2 = end.Y,
            Points = JudgmentGeometry.ShapePolygon(new JudgmentRegionShape
            {
                IsTwoPointCircle = true,
                CircleX1 = _circleStart.Value.X,
                CircleY1 = _circleStart.Value.Y,
                CircleX2 = end.X,
                CircleY2 = end.Y
            })
        };
    }

    private JudgmentRegionShape? FinishMagicWand(RgbImageBuffer? image, int x, int y)
    {
        if (image is null)
            return null;
        var mask = MagicWandEngine.Select(image, x, y, MagicWandTolerance, roi: null, fillHoles: true);
        return MaskToShape(mask, image.Width, image.Height, "魔術棒區域");
    }

    private JudgmentRegionShape? FinishQuickLabel(RgbImageBuffer? image, int x, int y)
    {
        if (image is null)
            return FinishCircle() ?? FinishPolygon("快速標注");

        var mask = MagicWandEngine.Select(image, x, y, Math.Max(MagicWandTolerance, 18), roi: null, fillHoles: true);
        return MaskToShape(mask, image.Width, image.Height, "快速標注");
    }

    private static JudgmentRegionShape? MaskToShape(byte[] mask, int width, int height, string name)
    {
        var points = new List<JudgmentPoint>();
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (mask[y * width + x] == 0)
                    continue;
                bool edge = x == 0 || y == 0 || x == width - 1 || y == height - 1 ||
                            mask[y * width + x - 1] == 0 || mask[y * width + x + 1] == 0 ||
                            mask[(y - 1) * width + x] == 0 || mask[(y + 1) * width + x] == 0;
                if (edge)
                    points.Add(new JudgmentPoint(x, y));
            }
        }

        if (points.Count < 3)
            return null;
        return new JudgmentRegionShape { Name = name, Points = ConvexHull(points) };
    }

    private static List<JudgmentPoint> Simplify(List<JudgmentPoint> points)
    {
        if (points.Count <= 64)
            return points.ToList();
        int step = Math.Max(1, points.Count / 64);
        var simplified = new List<JudgmentPoint>();
        for (int i = 0; i < points.Count; i += step)
            simplified.Add(points[i]);
        return simplified;
    }

    private static List<JudgmentPoint> ConvexHull(List<JudgmentPoint> points)
    {
        var pts = points.Distinct().OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
        if (pts.Count <= 3)
            return pts;

        static double Cross(JudgmentPoint o, JudgmentPoint a, JudgmentPoint b) =>
            (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

        var lower = new List<JudgmentPoint>();
        foreach (var p in pts)
        {
            while (lower.Count >= 2 && Cross(lower[^2], lower[^1], p) <= 0)
                lower.RemoveAt(lower.Count - 1);
            lower.Add(p);
        }

        var upper = new List<JudgmentPoint>();
        for (int i = pts.Count - 1; i >= 0; i--)
        {
            var p = pts[i];
            while (upper.Count >= 2 && Cross(upper[^2], upper[^1], p) <= 0)
                upper.RemoveAt(upper.Count - 1);
            upper.Add(p);
        }

        lower.RemoveAt(lower.Count - 1);
        upper.RemoveAt(upper.Count - 1);
        lower.AddRange(upper);
        return lower;
    }
}
