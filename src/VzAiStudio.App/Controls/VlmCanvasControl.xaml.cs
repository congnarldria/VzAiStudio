using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VzAiStudio.Core.VlmDetection;

namespace VzAiStudio.App.Controls;

/// <summary>VLM 檢測畫布：底圖、不學習區、標注框與推理框。</summary>
public partial class VlmCanvasControl : System.Windows.Controls.UserControl
{
    private BitmapSource? _image;
    private VlmEditorState? _editor;
    private IReadOnlyList<VlmBox> _predictions = [];
    private double _zoom = 1.0;
    private double _offsetX;
    private double _offsetY;
    private bool _panning;
    private Point _lastPan;
    private bool _drawing;
    private Point _startImage;
    private Point _currentImage;

    public VlmCanvasControl()
    {
        InitializeComponent();
        Focusable = true;
        ClipToBounds = true;
        MouseWheel += OnMouseWheel;
        MouseDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseUp += OnMouseUp;
        MouseLeave += (_, _) => InvalidateVisual();
        SizeChanged += (_, _) => InvalidateVisual();
    }

    public event Action? DocumentEdited;
    public event Action<string>? StatusHint;

    public VlmTool Tool { get; set; } = VlmTool.FreeBox;

    public void Bind(VlmEditorState editor, BitmapSource? image, IReadOnlyList<VlmBox>? predictions = null)
    {
        _editor = editor;
        _image = image;
        _predictions = predictions ?? [];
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
        foreach (var box in _editor.Boxes.Where(b => b.Visible))
            DrawBox(dc, box, ClassColor(box.ClassId), _editor.Palette.StrokeWidth / _zoom, dashed: false);
        foreach (var box in _predictions)
            DrawBox(dc, box, Colors.Lime, 1.5 / _zoom, dashed: true);
        if (_drawing && Tool == VlmTool.FreeBox)
        {
            var preview = new VlmBox
            {
                X = Math.Min(_startImage.X, _currentImage.X),
                Y = Math.Min(_startImage.Y, _currentImage.Y),
                Width = Math.Abs(_currentImage.X - _startImage.X),
                Height = Math.Abs(_currentImage.Y - _startImage.Y)
            };
            DrawBox(dc, preview, ParseColor(_editor.Palette.DrawingColor), _editor.Palette.StrokeWidth / _zoom, dashed: true);
        }

        dc.Pop();
        dc.Pop();
    }

    private void DrawIgnore(DrawingContext dc)
    {
        if (_editor is null)
            return;
        var brush = new SolidColorBrush(Color.FromArgb(90, 130, 130, 140));
        brush.Freeze();
        for (int y = 0; y < _editor.Height; y++)
        {
            int run = -1;
            for (int x = 0; x <= _editor.Width; x++)
            {
                bool on = x < _editor.Width && _editor.Ignore[y * _editor.Width + x] != 0;
                if (on && run < 0) run = x;
                if (!on && run >= 0)
                {
                    dc.DrawRectangle(brush, null, new Rect(run, y, x - run, 1));
                    run = -1;
                }
            }
        }
    }

    private void DrawBox(DrawingContext dc, VlmBox box, Color color, double thickness, bool dashed)
    {
        var pen = new Pen(new SolidColorBrush(color), Math.Max(1, thickness));
        if (dashed)
            pen.DashStyle = DashStyles.Dash;
        pen.Freeze();
        dc.DrawRectangle(null, pen, new Rect(box.X, box.Y, Math.Max(1, box.Width), Math.Max(1, box.Height)));
        var label = string.IsNullOrWhiteSpace(box.ClassName) ? $"類別{box.ClassId}" : box.ClassName;
        if (box.Score < 0.999)
            label += $" {box.Score:0.00}";
        var text = new FormattedText(label, System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, new Typeface("Microsoft JhengHei UI"), Math.Max(10, 12 / _zoom),
            new SolidColorBrush(color), VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(text, new Point(box.X, Math.Max(0, box.Y - text.Height)));
    }

    private Color ClassColor(byte id)
    {
        var hex = _editor?.Palette.Classes.FirstOrDefault(c => c.Id == id)?.Color ?? "#E74C3C";
        return ParseColor(hex);
    }

    private static Color ParseColor(string hex)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex)!; }
        catch { return Colors.OrangeRed; }
    }

    private Point ToImage(Point p) => new((p.X - _offsetX) / _zoom, (p.Y - _offsetY) / _zoom);

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var pos = e.GetPosition(this);
        double factor = e.Delta > 0 ? 1.1 : 1 / 1.1;
        double next = Math.Clamp(_zoom * factor, 0.05, 32);
        _offsetX = pos.X - (pos.X - _offsetX) * (next / _zoom);
        _offsetY = pos.Y - (pos.Y - _offsetY) * (next / _zoom);
        _zoom = next;
        InvalidateVisual();
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        Focus();
        if (_editor is null || _image is null)
            return;
        var p = e.GetPosition(this);
        if (e.ChangedButton == MouseButton.Middle || Tool == VlmTool.Pan)
        {
            _panning = true;
            _lastPan = p;
            CaptureMouse();
            return;
        }

        if (e.ChangedButton != MouseButton.Left)
            return;
        var img = ToImage(p);
        if (Tool == VlmTool.IgnoreBrush)
        {
            _editor.PushUndo();
            _editor.PaintIgnore((int)img.X, (int)img.Y);
            DocumentEdited?.Invoke();
            InvalidateVisual();
            CaptureMouse();
            _drawing = true;
            return;
        }

        if (Tool == VlmTool.Select)
        {
            _editor.Selected = _editor.Boxes.LastOrDefault(b =>
                img.X >= b.X && img.X <= b.Right && img.Y >= b.Y && img.Y <= b.Bottom);
            StatusHint?.Invoke(_editor.Selected is null ? "未選取框。" : $"已選取 {_editor.Selected.ClassName}");
            InvalidateVisual();
            return;
        }

        _drawing = true;
        _startImage = img;
        _currentImage = img;
        CaptureMouse();
        InvalidateVisual();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_panning)
        {
            _offsetX += p.X - _lastPan.X;
            _offsetY += p.Y - _lastPan.Y;
            _lastPan = p;
            InvalidateVisual();
            return;
        }

        if (!_drawing || _editor is null)
            return;
        var img = ToImage(p);
        if (Tool == VlmTool.IgnoreBrush)
        {
            _editor.PaintIgnore((int)img.X, (int)img.Y);
            InvalidateVisual();
            return;
        }

        _currentImage = img;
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
        if (Tool == VlmTool.IgnoreBrush)
        {
            DocumentEdited?.Invoke();
            return;
        }

        if (Tool == VlmTool.FreeBox)
        {
            _editor.AddFreeBox(_startImage.X, _startImage.Y, _currentImage.X, _currentImage.Y);
            DocumentEdited?.Invoke();
            InvalidateVisual();
        }
    }
}
