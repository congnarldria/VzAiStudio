using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.App.Controls;

/// <summary>
/// 視圖轉換器畫布：分層繪製底圖、視圖框、旋轉把手、遮罩與自動切分預覽。
/// 幾何計算交給 Core，此控制項只負責座標轉換與滑鼠互動。
/// </summary>
public partial class ViewConverterCanvasControl : System.Windows.Controls.UserControl
{
    private BitmapSource? _image;
    private ViewConverterEditorState? _editor;
    private IReadOnlyList<AutoSplitTile> _previewTiles = Array.Empty<AutoSplitTile>();
    private double _zoom = 1.0;
    private double _offsetX;
    private double _offsetY;
    private bool _panning;
    private Point _lastPan;
    private Point _dragStartImage;
    private ViewHandleKind _activeHandle = ViewHandleKind.None;
    private ViewItem? _activeView;
    private bool _drawing;
    private Point _drawStart;
    private Point _drawCurrent;
    private readonly List<ViewPoint> _polygonPoints = new();

    public ViewConverterCanvasControl()
    {
        InitializeComponent();
        Focusable = true;
        ClipToBounds = true;
        MouseWheel += OnMouseWheel;
        MouseDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseUp += OnMouseUp;
        MouseRightButtonUp += OnRightClick;
        SizeChanged += (_, _) => InvalidateVisual();
    }

    public event Action? DocumentEdited;
    public event Action<string>? StatusHint;
    public event Action<ViewItem?>? ViewContextRequested;

    public CanvasTool Tool { get; set; } = CanvasTool.Select;
    public ViewMaskMode MaskDrawMode { get; set; } = ViewMaskMode.Exclude;

    public void Bind(ViewConverterEditorState editor, BitmapSource? image, IReadOnlyList<AutoSplitTile>? previewTiles = null)
    {
        _editor = editor;
        _image = image;
        _previewTiles = previewTiles ?? Array.Empty<AutoSplitTile>();
        InvalidateVisual();
    }

    public void FitToWindow()
    {
        if (_image is null || ActualWidth <= 1 || ActualHeight <= 1)
            return;
        var zx = ActualWidth / _image.PixelWidth;
        var zy = ActualHeight / _image.PixelHeight;
        _zoom = Math.Clamp(Math.Min(zx, zy) * 0.96, 0.05, 32);
        _offsetX = (ActualWidth - _image.PixelWidth * _zoom) / 2.0;
        _offsetY = (ActualHeight - _image.PixelHeight * _zoom) / 2.0;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        dc.DrawRectangle((Brush)FindResource("BgCanvasBrush"), null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (_image is null)
        {
            var text = new FormattedText("尚未載入影像", System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, new Typeface("Microsoft JhengHei UI"), 14,
                (Brush)FindResource("TextMutedBrush"), VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(text, new Point(24, 24));
            return;
        }

        dc.PushTransform(new TranslateTransform(_offsetX, _offsetY));
        dc.PushTransform(new ScaleTransform(_zoom, _zoom));
        dc.DrawImage(_image, new Rect(0, 0, _image.PixelWidth, _image.PixelHeight));

        if (_editor is not null && !string.IsNullOrWhiteSpace(_editor.CurrentImageId) &&
            _editor.Document.Images.TryGetValue(_editor.CurrentImageId, out var state))
        {
            DrawMasks(dc, state);
            DrawTiles(dc);
            DrawViews(dc, state);
        }

        if (_drawing)
        {
            var pen = new Pen((Brush)FindResource("AccentBlueBrush"), 1.0 / _zoom) { DashStyle = DashStyles.Dash };
            dc.DrawRectangle(null, pen, new Rect(_drawStart, _drawCurrent));
        }

        if (_polygonPoints.Count > 0)
        {
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(new Point(_polygonPoints[0].X, _polygonPoints[0].Y), false, false);
                for (int i = 1; i < _polygonPoints.Count; i++)
                    ctx.LineTo(new Point(_polygonPoints[i].X, _polygonPoints[i].Y), true, false);
            }

            dc.DrawGeometry(null, new Pen((Brush)FindResource("StatusNgBrush"), 1.2 / _zoom), geo);
        }

        dc.Pop();
        dc.Pop();
    }

    private void DrawMasks(DrawingContext dc, ImageViewState state)
    {
        var fill = new SolidColorBrush(state.InvertMask ? Color.FromArgb(70, 46, 204, 113) : Color.FromArgb(70, 231, 76, 60));
        fill.Freeze();
        foreach (var mask in state.Masks)
        {
            if (mask.Points.Count < 2)
                continue;
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(new Point(mask.Points[0].X, mask.Points[0].Y), true, true);
                for (int i = 1; i < mask.Points.Count; i++)
                    ctx.LineTo(new Point(mask.Points[i].X, mask.Points[i].Y), true, false);
            }

            geo.Freeze();
            dc.DrawGeometry(fill, new Pen((Brush)FindResource("StatusNgBrush"), 1.0 / _zoom), geo);
        }
    }

    private void DrawTiles(DrawingContext dc)
    {
        if (_previewTiles.Count == 0)
            return;
        var pen = new Pen((Brush)FindResource("FlowCatElBrush"), 1.0 / _zoom) { DashStyle = DashStyles.Dot };
        foreach (var tile in _previewTiles)
            dc.DrawRectangle(null, pen, new Rect(tile.X, tile.Y, tile.Width, tile.Height));
    }

    private void DrawViews(DrawingContext dc, ImageViewState state)
    {
        foreach (var view in state.Views)
        {
            var selected = _editor!.SelectedViewIds.Contains(view.ViewId);
            var pen = new Pen(selected ? (Brush)FindResource("AccentBlueBrush") : (Brush)FindResource("StatusOkBrush"), (selected ? 2.0 : 1.2) / _zoom);
            var corners = ViewGeometry.GetCorners(view);
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(new Point(corners[0].X, corners[0].Y), false, true);
                for (int i = 1; i < corners.Length; i++)
                    ctx.LineTo(new Point(corners[i].X, corners[i].Y), true, false);
            }

            dc.DrawGeometry(null, pen, geo);
            if (!selected)
                continue;

            foreach (var handle in ViewGeometry.GetHandles(view))
            {
                var r = 4.0 / _zoom;
                dc.DrawEllipse((Brush)FindResource("BgDeepBrush"), pen, new Point(handle.Value.X, handle.Value.Y), r, r);
            }
        }
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var pos = e.GetPosition(this);
        var img = ScreenToImage(pos);
        var factor = e.Delta > 0 ? 1.15 : 1 / 1.15;
        _zoom = Math.Clamp(_zoom * factor, 0.05, 32);
        _offsetX = pos.X - img.X * _zoom;
        _offsetY = pos.Y - img.Y * _zoom;
        InvalidateVisual();
        e.Handled = true;
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        Focus();
        var screen = e.GetPosition(this);
        if (e.ChangedButton == MouseButton.Middle || (e.ChangedButton == MouseButton.Left && Keyboard.IsKeyDown(Key.Space)))
        {
            _panning = true;
            _lastPan = screen;
            CaptureMouse();
            return;
        }

        if (_editor is null || e.ChangedButton != MouseButton.Left)
            return;

        var img = ScreenToImage(screen);
        if (Tool == CanvasTool.DrawView || Tool == CanvasTool.DrawMaskRect)
        {
            _drawing = true;
            _drawStart = img;
            _drawCurrent = img;
            CaptureMouse();
            return;
        }

        if (Tool == CanvasTool.DrawMaskPolygon)
        {
            _polygonPoints.Add(new ViewPoint(img.X, img.Y));
            if (e.ClickCount >= 2 && _polygonPoints.Count >= 3)
                FinishPolygon();
            InvalidateVisual();
            return;
        }

        var hit = _editor.HitView(img.X, img.Y);
        if (hit is not null)
        {
            var additive = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            if (!_editor.SelectedViewIds.Contains(hit.ViewId))
                _editor.SelectView(hit.ViewId, additive);
            _activeView = hit;
            _activeHandle = ViewGeometry.HitHandle(hit, img.X, img.Y, 8 / _zoom);
            if (_activeHandle == ViewHandleKind.None)
                _activeHandle = ViewHandleKind.Move;
            _dragStartImage = img;
            CaptureMouse();
        }
        else
        {
            _editor.SelectView(null, additive: false);
        }

        DocumentEdited?.Invoke();
        InvalidateVisual();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        var screen = e.GetPosition(this);
        if (_panning)
        {
            _offsetX += screen.X - _lastPan.X;
            _offsetY += screen.Y - _lastPan.Y;
            _lastPan = screen;
            InvalidateVisual();
            return;
        }

        var img = ScreenToImage(screen);
        StatusHint?.Invoke($"X: {img.X:0.0}  Y: {img.Y:0.0}  縮放: {_zoom * 100:0}%");
        if (_drawing)
        {
            _drawCurrent = img;
            InvalidateVisual();
            return;
        }

        if (_activeView is null || e.LeftButton != MouseButtonState.Pressed || _editor is null)
            return;

        if (_activeHandle == ViewHandleKind.Move)
        {
            _editor.MoveSelected(img.X - _dragStartImage.X, img.Y - _dragStartImage.Y, recordHistory: false);
            _dragStartImage = img;
        }
        else
        {
            ViewGeometry.ApplyHandleDrag(_activeView, _activeHandle, _dragStartImage.X, _dragStartImage.Y, img.X, img.Y);
            _dragStartImage = img;
        }

        InvalidateVisual();
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_panning)
        {
            _panning = false;
            ReleaseMouseCapture();
            return;
        }

        if (_drawing && _editor is not null)
        {
            _drawing = false;
            ReleaseMouseCapture();
            if (Tool == CanvasTool.DrawView)
            {
                var result = _editor.AddManualView(_drawStart.X, _drawStart.Y, _drawCurrent.X, _drawCurrent.Y);
                StatusHint?.Invoke(result.Message);
            }
            else if (Tool == CanvasTool.DrawMaskRect)
            {
                try
                {
                    var mask = ViewMaskEngine.CreateRectangle(_drawStart.X, _drawStart.Y, _drawCurrent.X, _drawCurrent.Y, MaskDrawMode);
                    var result = _editor.AddManualMask(mask);
                    StatusHint?.Invoke(result.Message);
                }
                catch (Exception ex)
                {
                    StatusHint?.Invoke(ex.Message);
                }
            }

            DocumentEdited?.Invoke();
            InvalidateVisual();
            return;
        }

        if (_activeView is not null)
        {
            _activeView = null;
            _activeHandle = ViewHandleKind.None;
            ReleaseMouseCapture();
            DocumentEdited?.Invoke();
        }
    }

    private void OnRightClick(object sender, MouseButtonEventArgs e)
    {
        if (_editor is null)
            return;
        var img = ScreenToImage(e.GetPosition(this));
        var hit = _editor.HitView(img.X, img.Y);
        if (hit is not null)
            _editor.SelectView(hit.ViewId, Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
        ViewContextRequested?.Invoke(hit);
        InvalidateVisual();
    }

    private void FinishPolygon()
    {
        if (_editor is null)
            return;
        try
        {
            var mask = ViewMaskEngine.CreatePolygon(_polygonPoints, MaskDrawMode);
            var result = _editor.AddManualMask(mask);
            StatusHint?.Invoke(result.Message);
            DocumentEdited?.Invoke();
        }
        catch (Exception ex)
        {
            StatusHint?.Invoke(ex.Message);
        }

        _polygonPoints.Clear();
        InvalidateVisual();
    }

    private Point ScreenToImage(Point screen) => new((screen.X - _offsetX) / _zoom, (screen.Y - _offsetY) / _zoom);
}

public enum CanvasTool
{
    Select,
    DrawView,
    DrawMaskRect,
    DrawMaskPolygon
}
