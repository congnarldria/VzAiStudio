using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;

namespace VzAiStudio.App.Controls;

/// <summary>
/// 工業視覺影像畫布控制項：支援滑鼠游標為中心縮放、拖曳平移、十字線、像素座標與灰階/RGB 讀值、標尺與中心輔助線。
/// </summary>
public partial class ImageCanvasControl : UserControl
{
    public static readonly DependencyProperty ImageSourceProperty =
        DependencyProperty.Register(
            nameof(ImageSource),
            typeof(BitmapSource),
            typeof(ImageCanvasControl),
            new PropertyMetadata(null, OnImageSourceChanged));

    public static readonly DependencyProperty ShowCrosshairProperty =
        DependencyProperty.Register(
            nameof(ShowCrosshair),
            typeof(bool),
            typeof(ImageCanvasControl),
            new PropertyMetadata(true, OnOverlayOptionChanged));

    public static readonly DependencyProperty ShowRulersProperty =
        DependencyProperty.Register(
            nameof(ShowRulers),
            typeof(bool),
            typeof(ImageCanvasControl),
            new PropertyMetadata(true, OnOverlayOptionChanged));

    public static readonly DependencyProperty ShowGuideLinesProperty =
        DependencyProperty.Register(
            nameof(ShowGuideLines),
            typeof(bool),
            typeof(ImageCanvasControl),
            new PropertyMetadata(false, OnOverlayOptionChanged));

    public static readonly DependencyProperty ShowCoordinatesProperty =
        DependencyProperty.Register(
            nameof(ShowCoordinates),
            typeof(bool),
            typeof(ImageCanvasControl),
            new PropertyMetadata(true, OnOverlayOptionChanged));

    public BitmapSource? ImageSource
    {
        get => (BitmapSource?)GetValue(ImageSourceProperty);
        set => SetValue(ImageSourceProperty, value);
    }

    public bool ShowCrosshair
    {
        get => (bool)GetValue(ShowCrosshairProperty);
        set => SetValue(ShowCrosshairProperty, value);
    }

    public bool ShowRulers
    {
        get => (bool)GetValue(ShowRulersProperty);
        set => SetValue(ShowRulersProperty, value);
    }

    public bool ShowGuideLines
    {
        get => (bool)GetValue(ShowGuideLinesProperty);
        set => SetValue(ShowGuideLinesProperty, value);
    }

    public bool ShowCoordinates
    {
        get => (bool)GetValue(ShowCoordinatesProperty);
        set => SetValue(ShowCoordinatesProperty, value);
    }

    public event Action<double>? ZoomChanged;
    public event Action<int?, int?, string>? CursorPixelChanged;
    public event Action<string[]>? FilesDropped;

    public ImageCanvasControl()
    {
        InitializeComponent();
        Surface.ZoomChanged += z => ZoomChanged?.Invoke(z);
        Surface.CursorPixelChanged += (x, y, val) => CursorPixelChanged?.Invoke(x, y, val);
        DragOver += OnCanvasDragOver;
        Drop += OnCanvasDrop;
    }

    public void FitToWindow() => Surface.FitToWindow();
    public void ZoomActualSize() => Surface.SetZoomCentered(1.0);
    public void ZoomIn() => Surface.MultiplyZoomCentered(1.25);
    public void ZoomOut() => Surface.MultiplyZoomCentered(0.8);

    private static void OnImageSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var ctrl = (ImageCanvasControl)d;
        var bmp = e.NewValue as BitmapSource;
        ctrl.EmptyStateOverlay.Visibility = bmp is null ? Visibility.Visible : Visibility.Collapsed;
        ctrl.Surface.SetImage(bmp);
    }

    private static void OnOverlayOptionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var ctrl = (ImageCanvasControl)d;
        ctrl.Surface.UpdateOptions(ctrl.ShowCrosshair, ctrl.ShowRulers, ctrl.ShowGuideLines, ctrl.ShowCoordinates);
    }

    private void OnCanvasDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
    }

    private void OnCanvasDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Length > 0)
        {
            FilesDropped?.Invoke(files);
            e.Handled = true;
        }
    }
}

/// <summary>
/// 高效能 OnRender 影像繪製與覆蓋層（標尺、十字線、輔助線）。
/// </summary>
public sealed class ImageSurface : FrameworkElement
{
    private const double MinZoom = 0.05;
    private const double MaxZoom = 32.0;
    private const double RulerThickness = 24.0;

    private static readonly Brush BgBrush = CreateFrozenBrush("#16181D");
    private static readonly Brush RulerBgBrush = CreateFrozenBrush("#1E2128");
    private static readonly Brush RulerTextBrush = CreateFrozenBrush("#9AA4B5");
    private static readonly Brush HudBgBrush = CreateFrozenBrush("#D81E2128");
    private static readonly Brush HudTextBrush = CreateFrozenBrush("#E8ECF2");
    private static readonly Brush ImageBorderBrush = CreateFrozenBrush("#3A4152");

    private static readonly Pen RulerBorderPen = CreateFrozenPen("#303540", 1.0);
    private static readonly Pen RulerTickPen = CreateFrozenPen("#6C7587", 1.0);
    private static readonly Pen RulerMinorTickPen = CreateFrozenPen("#444C5C", 1.0);
    private static readonly Pen RulerMousePen = CreateFrozenPen("#3B9EFF", 1.5);
    private static readonly Pen CrosshairHaloPen = CreateFrozenPen("#99000000", 2.5);
    private static readonly Pen CrosshairPen = CreateFrozenPen("#D03B9EFF", 1.0);
    private static readonly Pen GuidePen = CreateFrozenDashedPen("#B0F39C12", 1.0);
    private static readonly Pen ImageBorderPen = CreateFrozenPen("#444C5C", 1.0);
    private static readonly Typeface RulerTypeface = new(new FontFamily("Consolas, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private readonly byte[] _pixelScratch = new byte[16];

    private BitmapSource? _image;
    private double _zoom = 1.0;
    private double _offsetX;
    private double _offsetY;
    private bool _pendingAutoFit;

    private bool _showCrosshair = true;
    private bool _showRulers = true;
    private bool _showGuideLines;
    private bool _showCoordinates = true;

    private bool _isPanning;
    private Point _lastDragPos;
    private bool _isMouseInViewport;
    private Point _mousePos;
    private int? _cursorImgX;
    private int? _cursorImgY;
    private string _cursorPixelText = "--";

    public event Action<double>? ZoomChanged;
    public event Action<int?, int?, string>? CursorPixelChanged;

    public ImageSurface()
    {
        SnapsToDevicePixels = true;
        ClipToBounds = true;
        Cursor = Cursors.Cross;
    }

    private double RulerSize => _showRulers ? RulerThickness : 0.0;

    public void SetImage(BitmapSource? bitmap)
    {
        _image = bitmap;
        _cursorImgX = null;
        _cursorImgY = null;
        _cursorPixelText = "--";
        CursorPixelChanged?.Invoke(null, null, "--");

        if (_image is null)
        {
            _zoom = 1.0;
            _offsetX = 0;
            _offsetY = 0;
            ZoomChanged?.Invoke(_zoom);
            InvalidateVisual();
            return;
        }

        if (ActualWidth > 40 && ActualHeight > 40)
            FitToWindow();
        else
            _pendingAutoFit = true;
    }

    public void UpdateOptions(bool crosshair, bool rulers, bool guides, bool coordinates)
    {
        _showCrosshair = crosshair;
        _showRulers = rulers;
        _showGuideLines = guides;
        _showCoordinates = coordinates;
        InvalidateVisual();
    }

    public void FitToWindow()
    {
        if (_image is null) return;
        double r = RulerSize;
        double viewW = Math.Max(1, ActualWidth - r);
        double viewH = Math.Max(1, ActualHeight - r);
        double margin = 20.0;
        double availW = Math.Max(10, viewW - margin * 2);
        double availH = Math.Max(10, viewH - margin * 2);

        double scale = Math.Min(availW / _image.PixelWidth, availH / _image.PixelHeight);
        _zoom = Math.Clamp(scale, MinZoom, MaxZoom);
        _offsetX = (viewW - _image.PixelWidth * _zoom) / 2.0;
        _offsetY = (viewH - _image.PixelHeight * _zoom) / 2.0;
        ZoomChanged?.Invoke(_zoom);
        InvalidateVisual();
    }

    public void SetZoomCentered(double newZoom)
    {
        double r = RulerSize;
        double cx = r + Math.Max(0, ActualWidth - r) / 2.0;
        double cy = r + Math.Max(0, ActualHeight - r) / 2.0;
        SetZoomAtPoint(newZoom, new Point(cx, cy));
    }

    public void MultiplyZoomCentered(double factor)
    {
        SetZoomCentered(_zoom * factor);
    }

    private void SetZoomAtPoint(double targetZoom, Point screenPoint)
    {
        if (_image is null) return;
        double clamped = Math.Clamp(targetZoom, MinZoom, MaxZoom);
        if (Math.Abs(clamped - _zoom) < 1e-6) return;

        double r = RulerSize;
        double imgX = (screenPoint.X - r - _offsetX) / _zoom;
        double imgY = (screenPoint.Y - r - _offsetY) / _zoom;

        _zoom = clamped;
        _offsetX = screenPoint.X - r - imgX * _zoom;
        _offsetY = screenPoint.Y - r - imgY * _zoom;

        ZoomChanged?.Invoke(_zoom);
        UpdateCursorPixel(screenPoint);
        InvalidateVisual();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (_pendingAutoFit && _image is not null && ActualWidth > 40 && ActualHeight > 40)
        {
            _pendingAutoFit = false;
            FitToWindow();
        }
        else
        {
            InvalidateVisual();
        }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_image is null) return;
        double factor = e.Delta > 0 ? 1.18 : 1.0 / 1.18;
        SetZoomAtPoint(_zoom * factor, e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (_image is null) return;
        if (e.ChangedButton == MouseButton.Left || e.ChangedButton == MouseButton.Middle)
        {
            _isPanning = true;
            _lastDragPos = e.GetPosition(this);
            CaptureMouse();
            Cursor = Cursors.SizeAll;
            e.Handled = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pos = e.GetPosition(this);
        _mousePos = pos;

        double r = RulerSize;
        _isMouseInViewport = pos.X >= r && pos.Y >= r && pos.X <= ActualWidth && pos.Y <= ActualHeight;

        if (_isPanning)
        {
            _offsetX += pos.X - _lastDragPos.X;
            _offsetY += pos.Y - _lastDragPos.Y;
            _lastDragPos = pos;
        }

        UpdateCursorPixel(pos);
        InvalidateVisual();
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (_isPanning && (e.ChangedButton == MouseButton.Left || e.ChangedButton == MouseButton.Middle))
        {
            _isPanning = false;
            ReleaseMouseCapture();
            Cursor = Cursors.Cross;
            e.Handled = true;
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _isPanning = false;
        Cursor = Cursors.Cross;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _isMouseInViewport = false;
        _cursorImgX = null;
        _cursorImgY = null;
        _cursorPixelText = "--";
        CursorPixelChanged?.Invoke(null, null, "--");
        InvalidateVisual();
    }

    private void UpdateCursorPixel(Point pos)
    {
        if (_image is null || !_isMouseInViewport)
        {
            if (_cursorImgX is not null || _cursorImgY is not null)
            {
                _cursorImgX = null;
                _cursorImgY = null;
                _cursorPixelText = "--";
                CursorPixelChanged?.Invoke(null, null, "--");
            }
            return;
        }

        double r = RulerSize;
        int ix = (int)Math.Floor((pos.X - r - _offsetX) / _zoom);
        int iy = (int)Math.Floor((pos.Y - r - _offsetY) / _zoom);

        if (ix >= 0 && iy >= 0 && ix < _image.PixelWidth && iy < _image.PixelHeight)
        {
            _cursorImgX = ix;
            _cursorImgY = iy;
            _cursorPixelText = ImageLoaderService.ReadPixelValueText(_image, ix, iy, _pixelScratch);
            CursorPixelChanged?.Invoke(ix, iy, _cursorPixelText);
        }
        else
        {
            _cursorImgX = null;
            _cursorImgY = null;
            _cursorPixelText = "--";
            CursorPixelChanged?.Invoke(null, null, "--");
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        // 背景
        dc.DrawRectangle(BgBrush, null, new Rect(0, 0, w, h));

        double r = RulerSize;
        var viewportRect = new Rect(r, r, Math.Max(0, w - r), Math.Max(0, h - r));

        // 裁切至影像視口區域
        dc.PushClip(new RectangleGeometry(viewportRect));

        if (_image is not null)
        {
            double drawX = r + _offsetX;
            double drawY = r + _offsetY;
            double drawW = _image.PixelWidth * _zoom;
            double drawH = _image.PixelHeight * _zoom;
            var imgRect = new Rect(drawX, drawY, drawW, drawH);

            // 高倍率檢視使用最近鄰以看清個別像素，低倍率使用高品質插值
            RenderOptions.SetBitmapScalingMode(
                this,
                _zoom >= 2.0 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.Fant);

            dc.DrawImage(_image, imgRect);
            dc.DrawRectangle(null, ImageBorderPen, imgRect);

            // 影像中心輔助線
            if (_showGuideLines)
            {
                double cx = drawX + drawW / 2.0;
                double cy = drawY + drawH / 2.0;
                dc.DrawLine(GuidePen, new Point(r, cy), new Point(w, cy));
                dc.DrawLine(GuidePen, new Point(cx, r), new Point(cx, h));
            }
        }

        // 即時十字線
        if (_showCrosshair && _isMouseInViewport)
        {
            double mx = Math.Round(_mousePos.X) + 0.5;
            double my = Math.Round(_mousePos.Y) + 0.5;
            dc.DrawLine(CrosshairHaloPen, new Point(r, my), new Point(w, my));
            dc.DrawLine(CrosshairHaloPen, new Point(mx, r), new Point(mx, h));
            dc.DrawLine(CrosshairPen, new Point(r, my), new Point(w, my));
            dc.DrawLine(CrosshairPen, new Point(mx, r), new Point(mx, h));
        }

        // 游標旁精簡座標 HUD（開啟座標顯示且在影像範圍內）
        if (_showCoordinates && _isMouseInViewport && _cursorImgX is int px && _cursorImgY is int py)
        {
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            string label = $"({px}, {py})  {_cursorPixelText}";
            var ft = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, RulerTypeface, 11.0, HudTextBrush, dpi);
            double padX = 6, padY = 3;
            double boxW = ft.Width + padX * 2;
            double boxH = ft.Height + padY * 2;
            double bx = _mousePos.X + 14;
            double by = _mousePos.Y + 14;
            if (bx + boxW > w - 6) bx = _mousePos.X - boxW - 14;
            if (by + boxH > h - 6) by = _mousePos.Y - boxH - 14;

            dc.DrawRoundedRectangle(HudBgBrush, RulerBorderPen, new Rect(bx, by, boxW, boxH), 3, 3);
            dc.DrawText(ft, new Point(bx + padX, by + padY));
        }

        dc.Pop(); // 結束視口裁切

        // 頂部與左側像素標尺
        if (_showRulers)
        {
            DrawRulers(dc, w, h, r);
        }
    }

    private void DrawRulers(DrawingContext dc, double w, double h, double r)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // 標尺背景
        dc.DrawRectangle(RulerBgBrush, null, new Rect(0, 0, w, r));
        dc.DrawRectangle(RulerBgBrush, null, new Rect(0, r, r, Math.Max(0, h - r)));

        double step = ChooseRulerStep(_zoom);
        double minorStep = step / 5.0;

        // 水平標尺
        dc.PushClip(new RectangleGeometry(new Rect(r, 0, Math.Max(0, w - r), r)));
        double startImgX = Math.Floor((- _offsetX) / _zoom / step) * step;
        double endImgX = Math.Ceiling((w - r - _offsetX) / _zoom / step) * step;
        for (double ix = startImgX; ix <= endImgX; ix += step)
        {
            double sx = Math.Round(r + _offsetX + ix * _zoom) + 0.5;
            dc.DrawLine(RulerTickPen, new Point(sx, r - 9), new Point(sx, r));
            var ft = new FormattedText(((int)Math.Round(ix)).ToString(CultureInfo.InvariantCulture),
                CultureInfo.InvariantCulture, FlowDirection.LeftToRight, RulerTypeface, 9.5, RulerTextBrush, dpi);
            dc.DrawText(ft, new Point(sx + 3, 2));

            if (minorStep * _zoom >= 8)
            {
                for (int m = 1; m < 5; m++)
                {
                    double msx = Math.Round(r + _offsetX + (ix + minorStep * m) * _zoom) + 0.5;
                    dc.DrawLine(RulerMinorTickPen, new Point(msx, r - 5), new Point(msx, r));
                }
            }
        }
        if (_isMouseInViewport)
            dc.DrawLine(RulerMousePen, new Point(_mousePos.X, 0), new Point(_mousePos.X, r));
        dc.Pop();

        // 垂直標尺
        dc.PushClip(new RectangleGeometry(new Rect(0, r, r, Math.Max(0, h - r))));
        double startImgY = Math.Floor((-_offsetY) / _zoom / step) * step;
        double endImgY = Math.Ceiling((h - r - _offsetY) / _zoom / step) * step;
        for (double iy = startImgY; iy <= endImgY; iy += step)
        {
            double sy = Math.Round(r + _offsetY + iy * _zoom) + 0.5;
            dc.DrawLine(RulerTickPen, new Point(r - 9, sy), new Point(r, sy));
            var ft = new FormattedText(((int)Math.Round(iy)).ToString(CultureInfo.InvariantCulture),
                CultureInfo.InvariantCulture, FlowDirection.LeftToRight, RulerTypeface, 9.5, RulerTextBrush, dpi);
            dc.PushTransform(new RotateTransform(-90, 2, sy + ft.Width + 3));
            dc.DrawText(ft, new Point(2, sy + ft.Width + 3));
            dc.Pop();

            if (minorStep * _zoom >= 8)
            {
                for (int m = 1; m < 5; m++)
                {
                    double msy = Math.Round(r + _offsetY + (iy + minorStep * m) * _zoom) + 0.5;
                    dc.DrawLine(RulerMinorTickPen, new Point(r - 5, msy), new Point(r, msy));
                }
            }
        }
        if (_isMouseInViewport)
            dc.DrawLine(RulerMousePen, new Point(0, _mousePos.Y), new Point(r, _mousePos.Y));
        dc.Pop();

        // 左上角原點方格與分界線
        dc.DrawRectangle(RulerBgBrush, null, new Rect(0, 0, r, r));
        var pxLabel = new FormattedText("px", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, RulerTypeface, 9.5, RulerTextBrush, dpi);
        dc.DrawText(pxLabel, new Point((r - pxLabel.Width) / 2.0, (r - pxLabel.Height) / 2.0));

        dc.DrawLine(RulerBorderPen, new Point(0, r - 0.5), new Point(w, r - 0.5));
        dc.DrawLine(RulerBorderPen, new Point(r - 0.5, 0), new Point(r - 0.5, h));
    }

    private static double ChooseRulerStep(double zoom)
    {
        double[] steps = { 1, 2, 5, 10, 20, 50, 100, 200, 500, 1000, 2000, 5000, 10000 };
        foreach (double s in steps)
        {
            if (s * zoom >= 60.0)
                return s;
        }
        return 10000;
    }

    private static SolidColorBrush CreateFrozenBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private static Pen CreateFrozenPen(string hex, double thickness)
    {
        var pen = new Pen(CreateFrozenBrush(hex), thickness);
        pen.Freeze();
        return pen;
    }

    private static Pen CreateFrozenDashedPen(string hex, double thickness)
    {
        var pen = new Pen(CreateFrozenBrush(hex), thickness)
        {
            DashStyle = new DashStyle(new[] { 6.0, 4.0 }, 0)
        };
        pen.Freeze();
        return pen;
    }
}
