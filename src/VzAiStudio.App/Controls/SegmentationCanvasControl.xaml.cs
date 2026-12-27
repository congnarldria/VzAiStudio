using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Segmentation;

namespace VzAiStudio.App.Controls;

/// <summary>分割標注畫布工具。</summary>
public enum SegmentationCanvasTool
{
    CircleBrush,
    SquareBrush,
    LineBrush,
    SquareLineBrush,
    PenFill,
    PencilFill,
    TwoPointCircle,
    MagicWand,
    SmartForeground,
    SmartBackground,
    Eraser,
    Pan,

    /// <summary>貼邊框選：拖曳矩形後產生貼邊預覽。</summary>
    EdgeSnapBox,

    /// <summary>貼邊點選：在瑕疵內點一下產生貼邊預覽。</summary>
    EdgeSnapPoint
}

/// <summary>
/// 分割標注畫布：底圖、遮罩疊層、畫筆外框、多邊形／線段／圓形／ROI／智能筆劃預覽。
/// </summary>
public partial class SegmentationCanvasControl : System.Windows.Controls.UserControl
{
    private BitmapSource? _image;
    private WriteableBitmap? _overlay;
    private SegmentationEditorState? _editor;
    private double _zoom = 1.0;
    private double _offsetX;
    private double _offsetY;
    private bool _panning;
    private Point _lastPan;
    private bool _drawing;
    private MaskPoint _lastPixel;
    private MaskPoint _startPixel;
    private MaskPoint _hoverPixel;
    private readonly List<MaskPoint> _polyPoints = new();
    private readonly List<MaskPoint> _freehand = new();
    private AnnotationComponentInfo? _highlight;
    private MaskRect? _edgeSnapBoxPreview;

    // 智能標注筆劃顏色約定（與紅色缺陷遮罩明顯區分）：
    // 「增加筆」（前景）＝亮綠色 #00E676 實線；「刪除筆」（背景）＝琥珀色 #F1C40F 虛線。
    // 兩者都先畫一層半透明深色外框，讓筆劃在螺絲的亮面反光上仍然清楚。
    private static readonly Brush SmartForegroundBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x00, 0xE6, 0x76)));
    private static readonly Brush SmartBackgroundBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xF1, 0xC4, 0x0F)));
    private static readonly Brush EdgeSnapBoxBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x00, 0xD8, 0xFF)));
    private static readonly Brush SmartOutlineBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xB0, 0x00, 0x00, 0x00)));

    private static Brush Freeze(Brush brush)
    {
        brush.Freeze();
        return brush;
    }

    public SegmentationCanvasControl()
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

    /// <summary>貼邊框選完成拖曳時觸發，參數為影像像素座標的矩形。</summary>
    public event Action<MaskRect>? EdgeSnapBoxSelected;

    /// <summary>貼邊點選按下時觸發，參數為影像像素座標。</summary>
    public event Action<MaskPoint>? EdgeSnapPointClicked;

    public SegmentationCanvasTool Tool { get; set; } = SegmentationCanvasTool.CircleBrush;
    public double OverlayOpacity { get; set; } = 0.45;
    public MaskRect? RoiPreview { get; set; }
    public bool RoiSelecting { get; set; }

    public void Bind(SegmentationEditorState editor, BitmapSource? image, AnnotationComponentInfo? highlight = null)
    {
        if (!ReferenceEquals(_editor, editor))
            _edgeSnapBoxPreview = null;
        _editor = editor;
        _image = image;
        _highlight = highlight;
        RebuildOverlay();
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

    public void FocusComponent(AnnotationComponentInfo component)
    {
        _highlight = component;
        if (_image is null)
            return;
        _zoom = Math.Clamp(Math.Min(ActualWidth / Math.Max(8, component.Width + 16), ActualHeight / Math.Max(8, component.Height + 16)), 0.2, 16);
        _offsetX = ActualWidth / 2.0 - component.CenterX * _zoom;
        _offsetY = ActualHeight / 2.0 - component.CenterY * _zoom;
        InvalidateVisual();
    }

    public void RefreshOverlay()
    {
        RebuildOverlay();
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
        if (_overlay is not null)
            dc.DrawImage(_overlay, new Rect(0, 0, _overlay.PixelWidth, _overlay.PixelHeight));

        if (_highlight is not null)
        {
            var pen = new Pen((Brush)FindResource("AccentBlueBrush"), 1.6 / _zoom);
            dc.DrawRectangle(null, pen, new Rect(_highlight.X, _highlight.Y, _highlight.Width, _highlight.Height));
        }

        DrawSmartStrokes(dc);
        DrawPreview(dc);
        DrawBrushCursor(dc);
        dc.Pop();
        dc.Pop();
    }

    private void DrawPreview(DrawingContext dc)
    {
        var previewPen = new Pen((Brush)FindResource("AccentBlueBrush"), 1.2 / _zoom) { DashStyle = DashStyles.Dash };
        if (_polyPoints.Count > 0)
        {
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(new Point(_polyPoints[0].X + 0.5, _polyPoints[0].Y + 0.5), false, false);
                for (int i = 1; i < _polyPoints.Count; i++)
                    ctx.LineTo(new Point(_polyPoints[i].X + 0.5, _polyPoints[i].Y + 0.5), true, false);
            }

            dc.DrawGeometry(null, previewPen, geo);
        }

        if (_freehand.Count > 0)
        {
            if (Tool is SegmentationCanvasTool.SmartForeground or SegmentationCanvasTool.SmartBackground)
            {
                // 拖曳中的智能標注筆劃預覽，顏色與放開後保留的筆劃一致。
                bool foreground = Tool == SegmentationCanvasTool.SmartForeground;
                DrawSmartStroke(dc, _freehand, Math.Max(1, _editor?.BrushSize / 2 ?? 1), foreground);
            }
            else if (_freehand.Count > 1)
            {
                var geo = new StreamGeometry();
                using (var ctx = geo.Open())
                {
                    ctx.BeginFigure(new Point(_freehand[0].X + 0.5, _freehand[0].Y + 0.5), false, false);
                    for (int i = 1; i < _freehand.Count; i++)
                        ctx.LineTo(new Point(_freehand[i].X + 0.5, _freehand[i].Y + 0.5), true, false);
                }

                dc.DrawGeometry(null, previewPen, geo);
            }
        }

        if (_drawing && Tool == SegmentationCanvasTool.TwoPointCircle)
        {
            double r = Distance(_startPixel, _hoverPixel);
            dc.DrawEllipse(null, previewPen, new Point(_startPixel.X + 0.5, _startPixel.Y + 0.5), r, r);
        }

        if (_edgeSnapBoxPreview is { } snapBox && snapBox.Width > 0 && snapBox.Height > 0)
        {
            // 貼邊框選的使用者框：青色虛線，和綠色 ROI 框區隔。
            var snapPen = new Pen(EdgeSnapBoxBrush, 1.4 / _zoom) { DashStyle = DashStyles.Dash };
            dc.DrawRectangle(null, snapPen, new Rect(snapBox.X, snapBox.Y, snapBox.Width, snapBox.Height));
        }

        if (RoiPreview is { } roi && roi.Width > 0 && roi.Height > 0)
        {
            dc.DrawRectangle(null, new Pen((Brush)FindResource("StatusOkBrush"), 1.2 / _zoom),
                new Rect(roi.X, roi.Y, roi.Width, roi.Height));
        }
    }

    /// <summary>
    /// 持續畫出已完成的智能標注筆劃，直到清除筆劃、套用智能標注或切換影像／視圖
    /// （這些操作都會清空 <see cref="SegmentationEditorState.SmartStrokes"/> 並重新繫結畫布）。
    /// </summary>
    private void DrawSmartStrokes(DrawingContext dc)
    {
        if (_editor is null || _editor.SmartStrokes.Count == 0)
            return;
        foreach (var stroke in _editor.SmartStrokes)
            DrawSmartStroke(dc, stroke.Points, Math.Max(1, stroke.Radius), stroke.Kind == SmartStrokeKind.Foreground);
    }

    private void DrawSmartStroke(DrawingContext dc, IReadOnlyList<MaskPoint> points, int radius, bool foreground)
    {
        if (points.Count == 0)
            return;

        // 線寬約等於筆劃實際影響範圍，並保證在畫面上至少約 2.5 像素，縮小檢視時也看得到。
        double thickness = Math.Max(radius * 2.0, 2.5 / _zoom);
        double outlineExtra = Math.Max(2.0 / _zoom, thickness * 0.35);
        var colorBrush = foreground ? SmartForegroundBrush : SmartBackgroundBrush;

        var outlinePen = new Pen(SmartOutlineBrush, thickness + outlineExtra)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        var colorPen = new Pen(colorBrush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        if (!foreground)
        {
            // 刪除筆用虛線，和實線的增加筆、紅色缺陷遮罩區隔。
            var dash = new DashStyle([2.0, 1.5], 0);
            outlinePen.DashStyle = dash;
            colorPen.DashStyle = dash;
        }

        if (points.Count == 1)
        {
            var center = new Point(points[0].X + 0.5, points[0].Y + 0.5);
            double r = thickness / 2.0;
            dc.DrawEllipse(null, outlinePen, center, r + outlineExtra / 2.0, r + outlineExtra / 2.0);
            dc.DrawEllipse(colorBrush, null, center, r, r);
            return;
        }

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(points[0].X + 0.5, points[0].Y + 0.5), false, false);
            for (int i = 1; i < points.Count; i++)
                ctx.LineTo(new Point(points[i].X + 0.5, points[i].Y + 0.5), true, false);
        }

        geo.Freeze();
        dc.DrawGeometry(null, outlinePen, geo);
        dc.DrawGeometry(null, colorPen, geo);
    }

    private void DrawBrushCursor(DrawingContext dc)
    {
        if (_editor is null)
            return;
        int size = _editor.BrushSize;
        BrushStampEngine.GetSquareBounds(size, out int halfLow, out int halfHigh);

        // 筆刷游標預覽連動：內部填色使用目前類別顏色，並依標注透明度半透明；
        // 0% 純外框時內部完全透明。外框先畫一圈深色底線，再疊上不透明的類別顏色線，
        // 讓游標在亮面反光或與類別相近的底色上仍然清楚。
        var (cr, cg, cb) = AnnotationOverlayComposer.ResolveBrushColor(_editor.Document.Palette, _editor.Layer);
        byte fillAlpha = Tool == SegmentationCanvasTool.Eraser ? (byte)0 : AnnotationOverlayComposer.FillAlpha(OverlayOpacity);
        var fillBrush = new SolidColorBrush(Color.FromArgb(fillAlpha, cr, cg, cb));
        fillBrush.Freeze();
        var outlineBrush = new SolidColorBrush(Color.FromArgb(0xC0, 0x00, 0x00, 0x00));
        outlineBrush.Freeze();
        var colorBrush = Tool == SegmentationCanvasTool.Eraser
            ? (Brush)FindResource("TextPrimaryBrush")
            : new SolidColorBrush(Color.FromRgb(cr, cg, cb));
        if (colorBrush.CanFreeze)
            colorBrush.Freeze();
        var outlinePen = new Pen(outlineBrush, 2.6 / _zoom);
        var pen = new Pen(colorBrush, 1.2 / _zoom);
        bool square = Tool is SegmentationCanvasTool.SquareBrush or SegmentationCanvasTool.SquareLineBrush
                      || (_editor.EraserShape == EraserShape.Square && Tool == SegmentationCanvasTool.Eraser);
        if (square)
        {
            var rect = new Rect(_hoverPixel.X - halfLow, _hoverPixel.Y - halfLow, halfLow + halfHigh + 1, halfLow + halfHigh + 1);
            dc.DrawRectangle(fillBrush, outlinePen, rect);
            dc.DrawRectangle(null, pen, rect);
        }
        else
        {
            double r = size / 2.0;
            var center = new Point(_hoverPixel.X + 0.5, _hoverPixel.Y + 0.5);
            dc.DrawEllipse(fillBrush, outlinePen, center, r, r);
            dc.DrawEllipse(null, pen, center, r, r);
        }
    }

    private void RebuildOverlay()
    {
        if (_editor is null)
        {
            _overlay = null;
            return;
        }

        // 疊加層同時顯示智能標注預覽或半自動貼邊預覽（兩者都只是預覽，不會寫入正式標注）。
        _overlay = RgbImageBufferConverter.BuildOverlay(_editor.Canvas, _editor.Document.Palette, OverlayOpacity, _editor.CombinedPreviewMask);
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
        var pixel = ToPixel(e.GetPosition(this));
        _hoverPixel = pixel;
        if (e.ChangedButton == MouseButton.Middle || Keyboard.IsKeyDown(Key.Space) || Tool == SegmentationCanvasTool.Pan)
        {
            _panning = true;
            _lastPan = e.GetPosition(this);
            CaptureMouse();
            return;
        }

        if (_editor is null || e.ChangedButton != MouseButton.Left)
            return;

        if (RoiSelecting)
        {
            _drawing = true;
            _startPixel = pixel;
            CaptureMouse();
            return;
        }

        if (e.ClickCount >= 2 && (Tool is SegmentationCanvasTool.PenFill or SegmentationCanvasTool.LineBrush or SegmentationCanvasTool.SquareLineBrush))
        {
            FinishPolyline();
            return;
        }

        if (Tool == SegmentationCanvasTool.EdgeSnapPoint)
        {
            EdgeSnapPointClicked?.Invoke(pixel);
            InvalidateVisual();
            return;
        }

        _drawing = true;
        _startPixel = pixel;
        _lastPixel = pixel;
        CaptureMouse();

        switch (Tool)
        {
            case SegmentationCanvasTool.EdgeSnapBox:
                _edgeSnapBoxPreview = new MaskRect(pixel.X, pixel.Y, 1, 1);
                InvalidateVisual();
                break;
            case SegmentationCanvasTool.CircleBrush:
            case SegmentationCanvasTool.SquareBrush:
                _editor.BrushShape = Tool == SegmentationCanvasTool.SquareBrush ? BrushShape.Square : BrushShape.Circle;
                _editor.BeginStroke();
                _editor.PaintStamp(pixel.X, pixel.Y);
                RefreshOverlay();
                break;
            case SegmentationCanvasTool.Eraser:
                _editor.BeginStroke();
                _editor.EraseStamp(pixel.X, pixel.Y);
                RefreshOverlay();
                break;
            case SegmentationCanvasTool.PencilFill:
                _freehand.Clear();
                _freehand.Add(pixel);
                break;
            case SegmentationCanvasTool.PenFill:
            case SegmentationCanvasTool.LineBrush:
            case SegmentationCanvasTool.SquareLineBrush:
                if (_polyPoints.Count == 0)
                    _polyPoints.Add(pixel);
                else
                    _polyPoints.Add(pixel);
                InvalidateVisual();
                break;
            case SegmentationCanvasTool.MagicWand:
                _editor.MagicWand(pixel.X, pixel.Y);
                RefreshOverlay();
                DocumentEdited?.Invoke();
                _drawing = false;
                break;
            case SegmentationCanvasTool.SmartForeground:
            case SegmentationCanvasTool.SmartBackground:
                _freehand.Clear();
                _freehand.Add(pixel);
                break;
        }
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(this);
        _hoverPixel = ToPixel(pos);
        if (_panning)
        {
            _offsetX += pos.X - _lastPan.X;
            _offsetY += pos.Y - _lastPan.Y;
            _lastPan = pos;
            InvalidateVisual();
            return;
        }

        if (!_drawing || _editor is null)
        {
            InvalidateVisual();
            return;
        }

        var pixel = _hoverPixel;
        if (RoiSelecting)
        {
            int x = Math.Min(_startPixel.X, pixel.X);
            int y = Math.Min(_startPixel.Y, pixel.Y);
            RoiPreview = new MaskRect(x, y, Math.Abs(pixel.X - _startPixel.X) + 1, Math.Abs(pixel.Y - _startPixel.Y) + 1);
            InvalidateVisual();
            return;
        }

        if (Tool == SegmentationCanvasTool.EdgeSnapBox)
        {
            int x = Math.Min(_startPixel.X, pixel.X);
            int y = Math.Min(_startPixel.Y, pixel.Y);
            _edgeSnapBoxPreview = new MaskRect(x, y, Math.Abs(pixel.X - _startPixel.X) + 1, Math.Abs(pixel.Y - _startPixel.Y) + 1);
            InvalidateVisual();
            return;
        }

        switch (Tool)
        {
            case SegmentationCanvasTool.CircleBrush:
            case SegmentationCanvasTool.SquareBrush:
                _editor.PaintLine(_lastPixel.X, _lastPixel.Y, pixel.X, pixel.Y, Tool == SegmentationCanvasTool.SquareBrush);
                _lastPixel = pixel;
                RefreshOverlay();
                break;
            case SegmentationCanvasTool.Eraser:
                if (_editor.EraserShape == EraserShape.Line)
                    _editor.EraseLine(_lastPixel.X, _lastPixel.Y, pixel.X, pixel.Y);
                else
                    _editor.EraseLine(_lastPixel.X, _lastPixel.Y, pixel.X, pixel.Y);
                _lastPixel = pixel;
                RefreshOverlay();
                break;
            case SegmentationCanvasTool.PencilFill:
            case SegmentationCanvasTool.SmartForeground:
            case SegmentationCanvasTool.SmartBackground:
                if (_freehand.Count == 0 || _freehand[^1] != pixel)
                    _freehand.Add(pixel);
                InvalidateVisual();
                break;
            default:
                InvalidateVisual();
                break;
        }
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

        var pixel = ToPixel(e.GetPosition(this));
        if (RoiSelecting)
        {
            int x = Math.Min(_startPixel.X, pixel.X);
            int y = Math.Min(_startPixel.Y, pixel.Y);
            RoiPreview = new MaskRect(x, y, Math.Abs(pixel.X - _startPixel.X) + 1, Math.Abs(pixel.Y - _startPixel.Y) + 1);
            _editor.MagicRoi = RoiPreview;
            RoiSelecting = false;
            StatusHint?.Invoke($"已設定魔術棒／智能標注 ROI：{RoiPreview.Value.Width}×{RoiPreview.Value.Height}");
            _drawing = false;
            ReleaseMouseCapture();
            InvalidateVisual();
            return;
        }

        switch (Tool)
        {
            case SegmentationCanvasTool.EdgeSnapBox:
            {
                int x = Math.Min(_startPixel.X, pixel.X);
                int y = Math.Min(_startPixel.Y, pixel.Y);
                var rect = new MaskRect(x, y, Math.Abs(pixel.X - _startPixel.X) + 1, Math.Abs(pixel.Y - _startPixel.Y) + 1);
                _edgeSnapBoxPreview = rect;
                _drawing = false;
                ReleaseMouseCapture();
                EdgeSnapBoxSelected?.Invoke(rect);
                RefreshOverlay();
                return;
            }
            case SegmentationCanvasTool.CircleBrush:
            case SegmentationCanvasTool.SquareBrush:
            case SegmentationCanvasTool.Eraser:
                _editor.EndStroke();
                DocumentEdited?.Invoke();
                break;
            case SegmentationCanvasTool.PencilFill:
                if (_freehand.Count >= 3)
                {
                    _editor.FillPolygon(_freehand);
                    DocumentEdited?.Invoke();
                    RefreshOverlay();
                }

                _freehand.Clear();
                break;
            case SegmentationCanvasTool.TwoPointCircle:
                _editor.FillCircle(_startPixel.X, _startPixel.Y, Distance(_startPixel, pixel));
                DocumentEdited?.Invoke();
                RefreshOverlay();
                break;
            case SegmentationCanvasTool.SmartForeground:
            case SegmentationCanvasTool.SmartBackground:
                if (_freehand.Count > 0)
                {
                    _editor.AddSmartStroke(
                        Tool == SegmentationCanvasTool.SmartForeground ? SmartStrokeKind.Foreground : SmartStrokeKind.Background,
                        _freehand,
                        Math.Max(1, _editor.BrushSize / 2));
                    StatusHint?.Invoke(Tool == SegmentationCanvasTool.SmartForeground
                        ? "已加入「增加筆」筆劃（綠色實線），請按「預覽智能標注」查看結果。"
                        : "已加入「刪除筆」筆劃（琥珀色虛線），請按「預覽智能標注」查看結果。");
                }

                _freehand.Clear();
                break;
        }

        _drawing = false;
        ReleaseMouseCapture();
        RefreshOverlay();
    }

    public void FinishPolyline()
    {
        if (_editor is null || _polyPoints.Count == 0)
            return;
        if (Tool == SegmentationCanvasTool.PenFill)
        {
            _editor.FillPolygon(_polyPoints);
        }
        else
        {
            _editor.BeginStroke();
            bool square = Tool == SegmentationCanvasTool.SquareLineBrush;
            for (int i = 1; i < _polyPoints.Count; i++)
                _editor.PaintLine(_polyPoints[i - 1].X, _polyPoints[i - 1].Y, _polyPoints[i].X, _polyPoints[i].Y, square);
            if (_polyPoints.Count == 1)
                _editor.PaintStamp(_polyPoints[0].X, _polyPoints[0].Y);
            _editor.EndStroke();
        }

        _polyPoints.Clear();
        DocumentEdited?.Invoke();
        RefreshOverlay();
    }

    public void CancelPreview()
    {
        _polyPoints.Clear();
        _freehand.Clear();
        _edgeSnapBoxPreview = null;
        InvalidateVisual();
    }

    private MaskPoint ToPixel(Point screen)
    {
        var img = ScreenToImage(screen);
        int x = (int)Math.Floor(img.X);
        int y = (int)Math.Floor(img.Y);
        if (_image is not null)
        {
            x = Math.Clamp(x, 0, _image.PixelWidth - 1);
            y = Math.Clamp(y, 0, _image.PixelHeight - 1);
        }

        return new MaskPoint(x, y);
    }

    private Point ScreenToImage(Point screen) => new((screen.X - _offsetX) / _zoom, (screen.Y - _offsetY) / _zoom);

    private static double Distance(MaskPoint a, MaskPoint b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }
}
