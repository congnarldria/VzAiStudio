using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VzAiStudio.App.Controls;

/// <summary>
/// 分類畫布：底圖、不學習區與真實 CAM 熱力圖疊層。點標籤在右側清單完成，不做像素標注。
/// </summary>
public partial class ClassificationCanvasControl : System.Windows.Controls.UserControl
{
    private BitmapSource? _image;
    private WriteableBitmap? _overlay;
    private byte[] _ignore = [];
    private int _width;
    private int _height;
    private int _brush = 8;
    private double _zoom = 1;
    private double _offsetX;
    private double _offsetY;
    private bool _panning;
    private Point _lastPan;
    private bool _painting;

    public ClassificationCanvasControl()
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

    public event Action? IgnoreEdited;
    public bool PaintIgnore { get; set; }
    public int BrushSize { get => _brush; set => _brush = Math.Clamp(value, 1, 512); }
    public byte[] IgnoreMask => _ignore;

    public void Bind(BitmapSource? image, byte[] ignore, float[]? heatmap, double heatmapOpacity)
    {
        _image = image;
        _width = image?.PixelWidth ?? 0;
        _height = image?.PixelHeight ?? 0;
        _ignore = ignore.Length == _width * _height ? ignore : new byte[Math.Max(0, _width * _height)];
        RebuildOverlay(heatmap, heatmapOpacity);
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
            return;
        dc.PushTransform(new TranslateTransform(_offsetX, _offsetY));
        dc.PushTransform(new ScaleTransform(_zoom, _zoom));
        dc.DrawImage(_image, new Rect(0, 0, _image.PixelWidth, _image.PixelHeight));
        if (_overlay is not null)
            dc.DrawImage(_overlay, new Rect(0, 0, _overlay.PixelWidth, _overlay.PixelHeight));
        dc.Pop();
        dc.Pop();
    }

    private void RebuildOverlay(float[]? heatmap, double heatmapOpacity)
    {
        if (_width <= 0 || _height <= 0)
        {
            _overlay = null;
            return;
        }

        var bmp = new WriteableBitmap(_width, _height, 96, 96, PixelFormats.Bgra32, null);
        var pixels = new byte[_width * _height * 4];
        byte heatA = (byte)Math.Clamp((int)Math.Round(heatmapOpacity * 255), 0, 220);
        for (int i = 0; i < _width * _height; i++)
        {
            int p = i * 4;
            if (heatmap is not null && i < heatmap.Length)
            {
                float v = Math.Clamp(heatmap[i], 0, 1);
                pixels[p] = 0;
                pixels[p + 1] = (byte)(40 + v * 80);
                pixels[p + 2] = (byte)(40 + v * 215);
                pixels[p + 3] = (byte)(v * heatA);
            }

            if (_ignore[i] != 0)
            {
                pixels[p] = 120;
                pixels[p + 1] = 120;
                pixels[p + 2] = 130;
                pixels[p + 3] = 140;
            }
        }

        bmp.WritePixels(new Int32Rect(0, 0, _width, _height), pixels, _width * 4, 0);
        bmp.Freeze();
        _overlay = bmp;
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
        if (e.ChangedButton == MouseButton.Middle || Keyboard.IsKeyDown(Key.Space) || !PaintIgnore)
        {
            _panning = true;
            _lastPan = e.GetPosition(this);
            CaptureMouse();
            return;
        }

        _painting = true;
        Paint(e.GetPosition(this));
        CaptureMouse();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(this);
        if (_panning)
        {
            _offsetX += pos.X - _lastPan.X;
            _offsetY += pos.Y - _lastPan.Y;
            _lastPan = pos;
            InvalidateVisual();
            return;
        }

        if (_painting)
            Paint(pos);
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        _panning = false;
        if (_painting)
        {
            _painting = false;
            IgnoreEdited?.Invoke();
        }

        ReleaseMouseCapture();
    }

    private void Paint(Point view)
    {
        if (_width <= 0)
            return;
        int x = (int)Math.Round((view.X - _offsetX) / _zoom);
        int y = (int)Math.Round((view.Y - _offsetY) / _zoom);
        int r = _brush;
        for (int yy = y - r; yy <= y + r; yy++)
        {
            for (int xx = x - r; xx <= x + r; xx++)
            {
                if ((uint)xx >= (uint)_width || (uint)yy >= (uint)_height)
                    continue;
                if ((xx - x) * (xx - x) + (yy - y) * (yy - y) <= r * r)
                    _ignore[yy * _width + xx] = 1;
            }
        }

        RebuildOverlay(null, 0);
        InvalidateVisual();
    }
}
