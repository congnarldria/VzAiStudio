using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.App.Views;

/// <summary>位置與聚集度繪製對話框：鋼筆、鉛筆、兩點圓、魔術棒、快速標注。</summary>
public partial class JudgmentDrawDialog : Window
{
    private readonly JudgmentDrawingEngine _engine = new();
    private readonly List<(string Name, BitmapSource Bitmap)> _images;
    private int _imageIndex;
    private bool _drawing;
    private RgbImageBuffer? _rgb;

    public JudgmentDrawDialog(
        IEnumerable<JudgmentRegionShape> existing,
        IReadOnlyList<(string Name, BitmapSource Bitmap)> images,
        int startIndex,
        bool clusterMode)
    {
        InitializeComponent();
        Title = clusterMode ? "聚集度兩點圓繪製" : "位置區域繪製";
        _images = images.ToList();
        _imageIndex = Math.Clamp(startIndex, 0, Math.Max(0, _images.Count - 1));
        _engine.Load(existing);
        if (clusterMode)
            _engine.Tool = JudgmentDrawTool.TwoPointCircle;
        LoadCurrentImage();
        RefreshRegions();
    }

    public IReadOnlyList<JudgmentRegionShape> Regions => _engine.Regions.Select(r => r.Clone()).ToList();

    private void LoadCurrentImage()
    {
        if (_images.Count == 0)
        {
            PreviewImage.Source = null;
            StatusText.Text = "目前沒有可切換的影像。";
            return;
        }

        var item = _images[_imageIndex];
        PreviewImage.Source = item.Bitmap;
        _rgb = JudgmentBitmapHelper.ToRgb(item.Bitmap);
        StatusText.Text = $"目前影像：{item.Name}（{_imageIndex + 1}/{_images.Count}）。工具：{ToolName(_engine.Tool)}。";
        RedrawOverlay();
    }

    private void RefreshRegions()
    {
        RegionList.Items.Clear();
        foreach (var region in _engine.Regions)
            RegionList.Items.Add(region.Name + (region.IsTwoPointCircle ? "（兩點圓）" : ""));
        RedrawOverlay();
    }

    private void RedrawOverlay()
    {
        OverlayCanvas.Children.Clear();
        if (PreviewImage.Source is not BitmapSource bmp || CanvasHost.ActualWidth <= 0)
            return;

        var transform = GetImageTransform(bmp);
        foreach (var region in _engine.Regions)
        {
            var polygon = JudgmentGeometry.ShapePolygon(region);
            if (polygon.Count < 2)
                continue;
            var shape = new Polygon
            {
                Stroke = region == _engine.SelectedRegion ? Brushes.Gold : Brushes.DeepSkyBlue,
                StrokeThickness = 2,
                Fill = new SolidColorBrush(Color.FromArgb(40, 52, 152, 219))
            };
            foreach (var p in polygon)
                shape.Points.Add(transform(p.X, p.Y));
            OverlayCanvas.Children.Add(shape);
        }
    }

    private Func<double, double, Point> GetImageTransform(BitmapSource bmp)
    {
        double cw = CanvasHost.ActualWidth;
        double ch = CanvasHost.ActualHeight;
        double scale = Math.Min(cw / bmp.PixelWidth, ch / bmp.PixelHeight);
        double ox = (cw - bmp.PixelWidth * scale) * 0.5;
        double oy = (ch - bmp.PixelHeight * scale) * 0.5;
        return (x, y) => new Point(ox + x * scale, oy + y * scale);
    }

    private bool TryMap(Point view, out double x, out double y)
    {
        x = y = 0;
        if (PreviewImage.Source is not BitmapSource bmp)
            return false;
        double cw = CanvasHost.ActualWidth;
        double ch = CanvasHost.ActualHeight;
        double scale = Math.Min(cw / bmp.PixelWidth, ch / bmp.PixelHeight);
        double ox = (cw - bmp.PixelWidth * scale) * 0.5;
        double oy = (ch - bmp.PixelHeight * scale) * 0.5;
        x = (view.X - ox) / scale;
        y = (view.Y - oy) / scale;
        return x >= 0 && y >= 0 && x < bmp.PixelWidth && y < bmp.PixelHeight;
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!TryMap(e.GetPosition(CanvasHost), out var x, out var y))
            return;
        _drawing = true;
        CanvasHost.CaptureMouse();
        _engine.BeginStroke(x, y);
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_drawing)
            return;
        if (!TryMap(e.GetPosition(CanvasHost), out var x, out var y))
            return;
        _engine.AddStrokePoint(x, y);
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_drawing)
            return;
        _drawing = false;
        CanvasHost.ReleaseMouseCapture();
        TryMap(e.GetPosition(CanvasHost), out var x, out var y);
        _engine.EndStroke(x, y, _rgb);
        RefreshRegions();
    }

    private void OnPen(object sender, RoutedEventArgs e) => SetTool(JudgmentDrawTool.Pen);
    private void OnPencil(object sender, RoutedEventArgs e) => SetTool(JudgmentDrawTool.Pencil);
    private void OnCircle(object sender, RoutedEventArgs e) => SetTool(JudgmentDrawTool.TwoPointCircle);
    private void OnMagic(object sender, RoutedEventArgs e) => SetTool(JudgmentDrawTool.MagicWand);
    private void OnQuick(object sender, RoutedEventArgs e) => SetTool(JudgmentDrawTool.QuickLabel);

    private void SetTool(JudgmentDrawTool tool)
    {
        _engine.Tool = tool;
        StatusText.Text = "目前工具：" + ToolName(tool);
    }

    private void OnToggleEdit(object sender, RoutedEventArgs e)
    {
        _engine.EditExisting = !_engine.EditExisting;
        StatusText.Text = _engine.EditExisting ? "再次編輯模式：新輪廓會取代目前選取區。" : "新增多區模式。";
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        _engine.DeleteSelected();
        RefreshRegions();
    }

    private void OnPrevImage(object sender, RoutedEventArgs e)
    {
        if (_images.Count == 0) return;
        _imageIndex = (_imageIndex - 1 + _images.Count) % _images.Count;
        LoadCurrentImage();
    }

    private void OnNextImage(object sender, RoutedEventArgs e)
    {
        if (_images.Count == 0) return;
        _imageIndex = (_imageIndex + 1) % _images.Count;
        LoadCurrentImage();
    }

    private void OnRegionSelected(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (RegionList.SelectedIndex < 0 || RegionList.SelectedIndex >= _engine.Regions.Count)
            return;
        _engine.Select(_engine.Regions[RegionList.SelectedIndex].Id);
        RedrawOverlay();
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private static string ToolName(JudgmentDrawTool tool) => tool switch
    {
        JudgmentDrawTool.Pen => "鋼筆",
        JudgmentDrawTool.Pencil => "鉛筆",
        JudgmentDrawTool.TwoPointCircle => "兩點圓",
        JudgmentDrawTool.MagicWand => "魔術棒",
        JudgmentDrawTool.QuickLabel => "快速標注",
        _ => tool.ToString()
    };

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        RedrawOverlay();
    }
}
