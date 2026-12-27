using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VzAiStudio.Core.Location;

namespace VzAiStudio.App.Controls;

/// <summary>定位／裝配檢查畫布：精確點、快速定位、不學習區。</summary>
public partial class LocationCanvasControl : System.Windows.Controls.UserControl
{
    private BitmapSource? _image;
    private LocationEditorState? _editor;
    private double _zoom = 1.0;
    private double _offsetX;
    private double _offsetY;
    private bool _panning;
    private Point _lastPan;
    private readonly List<Point> _quick = new();

    public LocationCanvasControl()
    {
        InitializeComponent();
        Focusable = true;
        ClipToBounds = true;
        MouseWheel += OnMouseWheel;
        MouseDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseUp += OnMouseUp;
        SizeChanged += (_, _) => InvalidateVisual();
    }

    public event Action? DocumentEdited;
    public event Action<string>? StatusHint;
    public LocationTool Tool { get; set; } = LocationTool.PrecisePoint;

    public void Bind(LocationEditorState editor, BitmapSource? image)
    {
        _editor = editor;
        _image = image;
        _quick.Clear();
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
        foreach (var p in _editor.Points)
        {
            var cls = _editor.Palette.Classes.FirstOrDefault(c => c.Id == p.ClassId);
            if (cls is { Visible: false })
                continue;
            var color = ParseColor(cls?.Color ?? _editor.Palette.DrawingColor);
            var pen = new Pen(new SolidColorBrush(color), Math.Max(0.8, _editor.Palette.StrokeWidth / Math.Max(0.2, _zoom)));
            pen.Freeze();
            // 快速定位產生的關鍵點會記錄寬、高與角度；重新載入後 Boxes 清單是空的，
            // 所以這裡直接依關鍵點資料畫旋轉框，避免重開後角度消失、只剩正方形。
            double w = Math.Max(2, p.Width);
            double h = Math.Max(2, p.Height > 0 ? p.Height : p.Width);
            if (Math.Abs(p.AngleDeg) > 1e-6)
            {
                dc.PushTransform(new RotateTransform(p.AngleDeg, p.X, p.Y));
                dc.DrawRectangle(null, pen, new Rect(p.X - w / 2, p.Y - h / 2, w, h));
                dc.Pop();
            }
            else
            {
                dc.DrawRectangle(null, pen, new Rect(p.X - w / 2, p.Y - h / 2, w, h));
            }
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
        if (e.ChangedButton == MouseButton.Middle || Tool == LocationTool.Pan || Keyboard.IsKeyDown(Key.Space))
        {
            _panning = true;
            _lastPan = e.GetPosition(this);
            CaptureMouse();
            return;
        }

        if (_editor is null || _image is null)
            return;

        if (Tool == LocationTool.PrecisePoint)
        {
            _editor.AddPoint(img.X, img.Y);
            DocumentEdited?.Invoke();
            InvalidateVisual();
            return;
        }

        if (Tool == LocationTool.QuickLocate)
        {
            _quick.Add(img);
            StatusHint?.Invoke(_quick.Count < 3 ? $"快速定位：已點 {_quick.Count}/3（先畫平行線段再拉框）" : "快速定位完成");
            if (_quick.Count >= 3)
            {
                _editor.AddQuickLocate(_quick[0].X, _quick[0].Y, _quick[1].X, _quick[1].Y, _quick[2].X, _quick[2].Y);
                _quick.Clear();
                DocumentEdited?.Invoke();
            }

            InvalidateVisual();
            return;
        }

        if (Tool == LocationTool.IgnoreBrush)
        {
            _editor.PaintIgnore((int)Math.Round(img.X), (int)Math.Round(img.Y), 6);
            DocumentEdited?.Invoke();
            InvalidateVisual();
        }
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_panning)
            return;
        var pos = e.GetPosition(this);
        _offsetX += pos.X - _lastPan.X;
        _offsetY += pos.Y - _lastPan.Y;
        _lastPan = pos;
        InvalidateVisual();
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_panning)
            return;
        _panning = false;
        ReleaseMouseCapture();
    }

    private Point ToImage(Point view) =>
        _zoom <= 1e-6 ? new Point() : new Point((view.X - _offsetX) / _zoom, (view.Y - _offsetY) / _zoom);

    private static Color ParseColor(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex) || hex.Length < 7)
            hex = "#FFFFFF";
        return Color.FromRgb(Convert.ToByte(hex.Substring(1, 2), 16), Convert.ToByte(hex.Substring(3, 2), 16), Convert.ToByte(hex.Substring(5, 2), 16));
    }
}
