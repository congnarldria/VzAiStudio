using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.App.Controls;

/// <summary>
/// 檢測標注畫布：底圖、不學習區、檢測框、智能標注筆劃預覽。
/// </summary>
public partial class DetectionCanvasControl : System.Windows.Controls.UserControl
{
    private BitmapSource? _image;
    private DetectionEditorState? _editor;
    private double _zoom = 1.0;
    private double _offsetX;
    private double _offsetY;
    private bool _panning;
    private Point _lastPan;
    private bool _drawing;
    private Point _startImage;
    private Point _currentImage;
    private readonly List<SmartAnnotationStroke> _smartStrokes = new();
    private DetectionBox? _previewBox;

    public DetectionCanvasControl()
    {
        InitializeComponent();
        Focusable = true;
        ClipToBounds = true;
        MouseWheel += OnMouseWheel;
        MouseDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseUp += OnMouseUp;
        MouseLeave += (_, _) => { _ignoreHover = null; InvalidateVisual(); };
        SizeChanged += (_, _) => InvalidateVisual();
    }

    public event Action? DocumentEdited;
    public event Action<string>? StatusHint;

    public DetectionTool Tool { get; set; } = DetectionTool.FreeBox;
    public IReadOnlyList<SmartAnnotationStroke> SmartStrokes => _smartStrokes;

    public void Bind(DetectionEditorState editor, BitmapSource? image)
    {
        _editor = editor;
        _image = image;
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

    public void ClearSmartStrokes()
    {
        _smartStrokes.Clear();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        dc.DrawRectangle((Brush)FindResource("BgCanvasBrush"), null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (_image is null || _editor is null)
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
        DrawIgnore(dc);
        DrawBoxes(dc);
        DrawSmart(dc);
        if (_previewBox is not null)
            DrawBox(dc, _previewBox, ParseColor(_editor.Palette.DrawingColor), _editor.Palette.StrokeWidth / _zoom, dashed: true);
        dc.Pop();
        dc.Pop();
    }

    /// <summary>不學習區疊加的填色不透明度（0.0～1.0）；0 為透明（純外框），仍保留輪廓。</summary>
    public double IgnoreOpacity { get; set; } = Core.Segmentation.AnnotationOverlayComposer.DefaultFillOpacity;

    private Point? _ignoreHover;

    private void DrawIgnore(DrawingContext dc)
    {
        if (_editor is null)
            return;
        // 不學習區透明度跟著「標注透明度」設定；0% 時內部透明，邊界仍畫出清楚的灰色輪廓。
        byte fillAlpha = Core.Segmentation.AnnotationOverlayComposer.ScaledIgnoreFillAlpha(IgnoreOpacity, 90);
        byte edgeAlpha = Core.Segmentation.AnnotationOverlayComposer.BoundaryAlpha(IgnoreOpacity);
        var brush = new SolidColorBrush(Color.FromArgb(fillAlpha, 130, 130, 140));
        brush.Freeze();
        var edgeBrush = new SolidColorBrush(Color.FromArgb(edgeAlpha, 150, 150, 160));
        edgeBrush.Freeze();
        int width = _editor.Width;
        int height = _editor.Height;
        for (int y = 0; y < height; y++)
        {
            int run = -1;
            for (int x = 0; x <= width; x++)
            {
                bool on = x < width && _editor.Ignore[y * width + x] != 0;
                bool boundary = on && Core.Segmentation.AnnotationOverlayComposer.IsMaskBoundary(_editor.Ignore, width, height, x, y);
                if (boundary)
                    dc.DrawRectangle(edgeBrush, null, new Rect(x, y, 1, 1));
                bool interior = on && !boundary;
                if (interior && run < 0)
                    run = x;
                if (!interior && run >= 0)
                {
                    if (fillAlpha > 0)
                        dc.DrawRectangle(brush, null, new Rect(run, y, x - run, 1));
                    run = -1;
                }
            }
        }

        DrawIgnoreBrushCursor(dc);
    }

    /// <summary>不學習區畫筆游標：外框清楚，內部依目前透明度半透明或全透明。</summary>
    private bool IsIgnoreBrushActive() => _editor is not null && Tool == DetectionTool.IgnoreBrush;

    private void DrawIgnoreBrushCursor(DrawingContext dc)
    {
        if (_ignoreHover is not { } hover || _image is null || !IsIgnoreBrushActive())
            return;
        var img = ToImage(hover);
        byte fill = Core.Segmentation.AnnotationOverlayComposer.ScaledIgnoreFillAlpha(IgnoreOpacity, 90);
        var fillBrush = new SolidColorBrush(Color.FromArgb(fill, 130, 130, 140));
        fillBrush.Freeze();
        var outline = new Pen(new SolidColorBrush(Color.FromArgb(0xC0, 0, 0, 0)), 2.6 / _zoom);
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(210, 210, 215)), 1.2 / _zoom);
        double radius = Math.Max(1, _editor!.IgnoreBrushSize);
        dc.DrawEllipse(fillBrush, outline, img, radius, radius);
        dc.DrawEllipse(null, pen, img, radius, radius);
    }

    private void DrawBoxes(DrawingContext dc)
    {
        if (_editor is null)
            return;
        foreach (var box in _editor.Boxes)
        {
            var cls = _editor.Palette.Classes.FirstOrDefault(c => c.Id == box.ClassId);
            if (cls is { Visible: false })
                continue;
            var color = ParseColor(cls?.Color ?? _editor.Palette.DrawingColor);
            DrawBox(dc, box, color, _editor.Palette.StrokeWidth / Math.Max(0.2, _zoom), dashed: false);
        }
    }

    private void DrawBox(DrawingContext dc, DetectionBox box, Color color, double thickness, bool dashed)
    {
        var pen = new Pen(new SolidColorBrush(color), Math.Max(0.8, thickness));
        if (dashed)
            pen.DashStyle = DashStyles.Dash;
        pen.Freeze();
        dc.DrawRectangle(null, pen, new Rect(box.X, box.Y, box.Width, box.Height));
    }

    private void DrawSmart(DrawingContext dc)
    {
        foreach (var stroke in _smartStrokes)
        {
            var color = stroke.Kind == SmartStrokeKind.Foreground ? Colors.LimeGreen : Colors.OrangeRed;
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            foreach (var p in stroke.Points)
                dc.DrawEllipse(brush, null, new Point(p.X + 0.5, p.Y + 0.5), Math.Max(1, stroke.Radius), Math.Max(1, stroke.Radius));
        }
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var pos = e.GetPosition(this);
        double old = _zoom;
        _zoom = Math.Clamp(_zoom * (e.Delta > 0 ? 1.12 : 0.89), 0.05, 32);
        _offsetX = pos.X - (pos.X - _offsetX) * (_zoom / old);
        _offsetY = pos.Y - (pos.Y - _offsetY) * (_zoom / old);
        InvalidateVisual();
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        Focus();
        var img = ToImage(e.GetPosition(this));
        if (e.ChangedButton == MouseButton.Middle || Tool == DetectionTool.Pan || Keyboard.IsKeyDown(Key.Space))
        {
            _panning = true;
            _lastPan = e.GetPosition(this);
            CaptureMouse();
            return;
        }

        if (_editor is null || _image is null)
            return;

        if (Tool == DetectionTool.StandardBox)
        {
            _editor.AddStandardBox(img.X, img.Y);
            DocumentEdited?.Invoke();
            InvalidateVisual();
            return;
        }

        if (Tool == DetectionTool.IgnoreBrush)
        {
            _editor.PushUndo();
            _drawing = true;
            _editor.PaintIgnore((int)Math.Round(img.X), (int)Math.Round(img.Y));
            CaptureMouse();
            InvalidateVisual();
            return;
        }

        if (Tool is DetectionTool.SmartForeground or DetectionTool.SmartBackground)
        {
            _smartStrokes.Add(new SmartAnnotationStroke
            {
                Kind = Tool == DetectionTool.SmartForeground ? SmartStrokeKind.Foreground : SmartStrokeKind.Background,
                Radius = 3,
                Points = [new MaskPoint((int)Math.Round(img.X), (int)Math.Round(img.Y))]
            });
            StatusHint?.Invoke(DetectionSmartAnnotator.AlgorithmDescription);
            InvalidateVisual();
            return;
        }

        if (Tool == DetectionTool.Select)
        {
            _editor.Selected = _editor.Boxes.LastOrDefault(b =>
                img.X >= b.X && img.X <= b.Right && img.Y >= b.Y && img.Y <= b.Bottom);
            InvalidateVisual();
            return;
        }

        _drawing = true;
        _startImage = img;
        _currentImage = img;
        CaptureMouse();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(this);
        _ignoreHover = pos;
        if (!_drawing && !_panning)
            InvalidateVisual();
        if (_panning)
        {
            _offsetX += pos.X - _lastPan.X;
            _offsetY += pos.Y - _lastPan.Y;
            _lastPan = pos;
            InvalidateVisual();
            return;
        }

        if (!_drawing || _editor is null)
            return;
        var img = ToImage(pos);
        if (Tool == DetectionTool.IgnoreBrush)
        {
            _editor.PaintIgnore((int)Math.Round(img.X), (int)Math.Round(img.Y));
            InvalidateVisual();
            return;
        }

        _currentImage = img;
        _previewBox = DetectionBoxGeometry.FromDrag(_startImage.X, _startImage.Y, img.X, img.Y, _editor.Palette.SelectedLabelId);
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

        if (!_drawing || _editor is null)
            return;
        _drawing = false;
        ReleaseMouseCapture();
        if (Tool == DetectionTool.FreeBox)
        {
            var img = ToImage(e.GetPosition(this));
            _editor.AddFreeBox(_startImage.X, _startImage.Y, img.X, img.Y);
            DocumentEdited?.Invoke();
        }
        else if (Tool == DetectionTool.IgnoreBrush)
        {
            DocumentEdited?.Invoke();
        }

        _previewBox = null;
        InvalidateVisual();
    }

    private Point ToImage(Point view)
    {
        if (_zoom <= 1e-6)
            return new Point();
        return new Point((view.X - _offsetX) / _zoom, (view.Y - _offsetY) / _zoom);
    }

    private static Color ParseColor(string hex)
    {
        hex = DetectionPaletteService.NormalizeColor(hex, "#FFFFFF");
        return Color.FromRgb(
            Convert.ToByte(hex.Substring(1, 2), 16),
            Convert.ToByte(hex.Substring(3, 2), 16),
            Convert.ToByte(hex.Substring(5, 2), 16));
    }
}
