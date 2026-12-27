using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VzAiStudio.Core.Ocr;

namespace VzAiStudio.App.Controls;

/// <summary>OCR 畫布：自由框、標準框、快速標注。</summary>
public partial class OcrCanvasControl : System.Windows.Controls.UserControl
{
    private BitmapSource? _image;
    private OcrEditorState? _editor;
    private double _zoom = 1.0, _offsetX, _offsetY;
    private bool _panning, _drawing;
    private Point _lastPan, _start, _current;

    public OcrCanvasControl()
    {
        InitializeComponent();
        Focusable = true;
        ClipToBounds = true;
        MouseWheel += (_, e) =>
        {
            var pos = e.GetPosition(this);
            double old = _zoom;
            _zoom = Math.Clamp(_zoom * (e.Delta > 0 ? 1.12 : 0.89), 0.05, 32);
            _offsetX = pos.X - (pos.X - _offsetX) * (_zoom / old);
            _offsetY = pos.Y - (pos.Y - _offsetY) * (_zoom / old);
            InvalidateVisual();
        };
        MouseDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseUp += OnMouseUp;
        SizeChanged += (_, _) => InvalidateVisual();
    }

    public event Action? DocumentEdited;

    /// <summary>「編輯」工具點到某個字元框時觸發，參數為字元框 Id。</summary>
    public event Action<string>? EditBoxRequested;

    /// <summary>「編輯」工具點在空白處時的提示。</summary>
    public event Action<string>? StatusHint;
    public OcrTool Tool { get; set; } = OcrTool.FreeBox;

    public void Bind(OcrEditorState editor, BitmapSource? image)
    {
        _editor = editor;
        _image = image;
        InvalidateVisual();
    }

    public void FitToWindow()
    {
        if (_image is null || ActualWidth <= 1 || ActualHeight <= 1)
            return;
        _zoom = Math.Clamp(Math.Min(ActualWidth / _image.PixelWidth, ActualHeight / _image.PixelHeight) * 0.96, 0.05, 32);
        _offsetX = (ActualWidth - _image.PixelWidth * _zoom) / 2.0;
        _offsetY = (ActualHeight - _image.PixelHeight * _zoom) / 2.0;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        dc.DrawRectangle((Brush)FindResource("BgCanvasBrush"), null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (_image is null || _editor is null)
            return;
        dc.PushTransform(new TranslateTransform(_offsetX, _offsetY));
        dc.PushTransform(new ScaleTransform(_zoom, _zoom));
        dc.DrawImage(_image, new Rect(0, 0, _image.PixelWidth, _image.PixelHeight));
        foreach (var box in _editor.Boxes.Concat(_editor.PendingQuickBoxes))
        {
            var cls = _editor.Palette.Classes.FirstOrDefault(c => c.Id == box.ClassId);
            if (cls is { Visible: false })
                continue;
            var pen = new Pen(new SolidColorBrush(Parse(cls?.Color ?? "#FFFFFF")), Math.Max(0.8, _editor.Palette.StrokeWidth / Math.Max(0.2, _zoom)));
            pen.Freeze();
            dc.DrawRectangle(null, pen, new Rect(box.X, box.Y, box.Width, box.Height));
            if (!string.IsNullOrEmpty(box.Text))
            {
                var ft = new FormattedText(box.Text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    new Typeface("Consolas"), 10, new SolidColorBrush(Parse(cls?.Color ?? "#FFFFFF")), VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.DrawText(ft, new Point(box.X, Math.Max(0, box.Y - 12)));
            }
        }

        if (_drawing)
        {
            var pen = new Pen(Brushes.White, 1) { DashStyle = DashStyles.Dash };
            dc.DrawRectangle(null, pen, new Rect(Math.Min(_start.X, _current.X), Math.Min(_start.Y, _current.Y), Math.Abs(_current.X - _start.X), Math.Abs(_current.Y - _start.Y)));
        }

        dc.Pop();
        dc.Pop();
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        Focus();
        var img = ToImage(e.GetPosition(this));
        if (e.ChangedButton == MouseButton.Middle || Tool == OcrTool.Pan || Keyboard.IsKeyDown(Key.Space))
        {
            _panning = true;
            _lastPan = e.GetPosition(this);
            CaptureMouse();
            return;
        }

        if (_editor is null)
            return;
        if (Tool == OcrTool.Edit)
        {
            // 編輯工具只選取既有字元框，不會再新增框。
            var hit = _editor.Boxes.LastOrDefault(b => img.X >= b.X && img.X <= b.X + b.Width && img.Y >= b.Y && img.Y <= b.Y + b.Height);
            if (hit is null)
                StatusHint?.Invoke("編輯：請點選要修改的字元框。");
            else
                EditBoxRequested?.Invoke(hit.Id);
            return;
        }

        if (Tool == OcrTool.StandardBox)
        {
            _editor.AddStandardBox(img.X, img.Y);
            DocumentEdited?.Invoke();
            InvalidateVisual();
            return;
        }

        _drawing = true;
        _start = img;
        _current = img;
        CaptureMouse();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_panning)
        {
            var pos = e.GetPosition(this);
            _offsetX += pos.X - _lastPan.X;
            _offsetY += pos.Y - _lastPan.Y;
            _lastPan = pos;
            InvalidateVisual();
            return;
        }

        if (!_drawing)
            return;
        _current = ToImage(e.GetPosition(this));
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
        var img = ToImage(e.GetPosition(this));
        if (Tool == OcrTool.QuickLabel)
            _editor.BeginQuickBox(_start.X, _start.Y, img.X, img.Y);
        else if (Tool == OcrTool.FreeBox)
            _editor.AddFreeBox(_start.X, _start.Y, img.X, img.Y);
        else
            return; // 其他工具拖曳不新增字元框
        DocumentEdited?.Invoke();
        InvalidateVisual();
    }

    private Point ToImage(Point view) => _zoom <= 1e-6 ? new Point() : new Point((view.X - _offsetX) / _zoom, (view.Y - _offsetY) / _zoom);

    private static Color Parse(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex) || hex.Length < 7) hex = "#FFFFFF";
        return Color.FromRgb(Convert.ToByte(hex[1..3], 16), Convert.ToByte(hex[3..5], 16), Convert.ToByte(hex[5..7], 16));
    }
}
