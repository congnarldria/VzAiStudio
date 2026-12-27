using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VzAiStudio.Core.Location;

namespace VzAiStudio.App.Controls;

/// <summary>定位／裝配檢查畫布：精確點、快速定位、不學習區、選取／移動。</summary>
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

    // 「選取／移動」拖曳狀態
    private bool _dragging;
    private bool _dragMoved;
    private bool _dragUndoRecorded;
    private double _grabDx;
    private double _grabDy;

    public LocationCanvasControl()
    {
        InitializeComponent();
        Focusable = true;
        ClipToBounds = true;
        MouseWheel += OnMouseWheel;
        MouseDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeave += (_, _) => { _ignoreHover = null; InvalidateVisual(); };
        MouseUp += OnMouseUp;
        LostMouseCapture += (_, _) => EndDrag(commit: true);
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
        _dragging = false;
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
        var selected = _editor.SelectedPoint;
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
            bool rotated = Math.Abs(p.AngleDeg) > 1e-6;
            if (rotated)
                dc.PushTransform(new RotateTransform(p.AngleDeg, p.X, p.Y));
            var rect = new Rect(p.X - w / 2, p.Y - h / 2, w, h);
            dc.DrawRectangle(null, pen, rect);
            if (selected is not null && ReferenceEquals(selected, p))
                DrawSelectionHighlight(dc, p, rect);
            if (rotated)
                dc.Pop();
        }

        dc.Pop();
        dc.Pop();
    }

    /// <summary>選取高亮：黃色外框、半透明填色與中心十字，線寬不隨縮放改變。</summary>
    private void DrawSelectionHighlight(DrawingContext dc, LocationPoint p, Rect rect)
    {
        double unit = 1.0 / Math.Max(0.05, _zoom);
        var fill = new SolidColorBrush(Color.FromArgb(60, 255, 214, 0));
        fill.Freeze();
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(255, 214, 0)), 2.5 * unit);
        pen.Freeze();
        var outer = Rect.Inflate(rect, 3 * unit, 3 * unit);
        dc.DrawRectangle(fill, pen, outer);
        double arm = 5 * unit;
        dc.DrawLine(pen, new Point(p.X - arm, p.Y), new Point(p.X + arm, p.Y));
        dc.DrawLine(pen, new Point(p.X, p.Y - arm), new Point(p.X, p.Y + arm));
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
    private bool IsIgnoreBrushActive() => _editor is not null && Tool == LocationTool.IgnoreBrush;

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
        double radius = Math.Max(1, 6);
        dc.DrawEllipse(fillBrush, outline, img, radius, radius);
        dc.DrawEllipse(null, pen, img, radius, radius);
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

        if (Tool == LocationTool.Select && e.ChangedButton == MouseButton.Left)
        {
            BeginSelectOrDrag(img);
            return;
        }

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

    /// <summary>選取／移動：命中既有關鍵點就選取並準備拖曳；點空白處取消選取。</summary>
    private void BeginSelectOrDrag(Point img)
    {
        if (_editor is null)
            return;
        // 容許約 6 個畫面像素的誤差，換算成影像座標後再交給命中測試。
        double tolerance = 6.0 / Math.Max(0.05, _zoom);
        if (_editor.SelectAt(img.X, img.Y, tolerance) && _editor.SelectedPoint is { } p)
        {
            _dragging = true;
            _dragMoved = false;
            _dragUndoRecorded = false;
            _grabDx = p.X - img.X;
            _grabDy = p.Y - img.Y;
            CaptureMouse();
            bool rotated = Math.Abs(p.AngleDeg) > 1e-6 || Math.Abs(p.Width - p.Height) > 1e-6;
            StatusHint?.Invoke($"已選取{(rotated ? "快速定位旋轉框" : "關鍵點")}（類別 {p.ClassId}，x={p.X:0.0}，y={p.Y:0.0}），按住拖曳可移動，點空白處取消選取。");
        }
        else
        {
            StatusHint?.Invoke("已取消選取（點在空白處）。");
        }

        InvalidateVisual();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        _ignoreHover = e.GetPosition(this);
        if (!_dragging && !_panning && IsIgnoreBrushActive())
            InvalidateVisual();
        if (_panning)
        {
            var pos = e.GetPosition(this);
            _offsetX += pos.X - _lastPan.X;
            _offsetY += pos.Y - _lastPan.Y;
            _lastPan = pos;
            InvalidateVisual();
            return;
        }

        if (!_dragging || _editor is null)
            return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndDrag(commit: true);
            return;
        }

        var img = ToImage(e.GetPosition(this));
        // 保留按下時的抓取偏移，避免關鍵點瞬間跳到滑鼠位置。
        double nx = img.X + _grabDx;
        double ny = img.Y + _grabDy;
        var p = _editor.SelectedPoint;
        if (p is null)
        {
            EndDrag(commit: false);
            return;
        }

        if (!_dragUndoRecorded)
        {
            double cx = Math.Clamp(nx, 0, _editor.Width);
            double cy = Math.Clamp(ny, 0, _editor.Height);
            if (Math.Abs(cx - p.X) < 1e-9 && Math.Abs(cy - p.Y) < 1e-9)
                return;
            // 真正開始移動前才記錄復原快照，單純點選不會產生復原紀錄。
            _editor.RecordUndo();
            _dragUndoRecorded = true;
        }

        if (_editor.MoveSelectedTo(nx, ny))
        {
            _dragMoved = true;
            var moved = _editor.SelectedPoint;
            if (moved is not null)
                StatusHint?.Invoke($"移動中：x={moved.X:0.0}，y={moved.Y:0.0}");
            InvalidateVisual();
        }
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragging)
        {
            EndDrag(commit: true);
            return;
        }

        if (!_panning)
            return;
        _panning = false;
        ReleaseMouseCapture();
    }

    /// <summary>結束拖曳；若位置有改變，通知文件已修改（尚未保存）。</summary>
    private void EndDrag(bool commit)
    {
        if (!_dragging)
            return;
        _dragging = false;
        if (IsMouseCaptured)
            ReleaseMouseCapture();
        if (commit && _dragMoved && _editor?.SelectedPoint is { } p)
        {
            DocumentEdited?.Invoke();
            StatusHint?.Invoke($"已移動關鍵點至 x={p.X:0.0}，y={p.Y:0.0}，尚未保存，請按「保存」寫入。");
        }

        _dragMoved = false;
        InvalidateVisual();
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
