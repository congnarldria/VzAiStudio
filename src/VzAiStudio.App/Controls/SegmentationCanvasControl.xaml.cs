using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Training;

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
    EdgeSnapPoint,

    /// <summary>SAM 智能標注：正點、負點或拉框產生遮罩草稿。</summary>
    Sam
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

    /// <summary>正在拖曳畫筆或平移時為 true，此時圖庫上下鍵不應切換影像。</summary>
    public bool IsStrokeInProgress => _drawing || _panning;

    /// <summary>
    /// 切換工作區或套用模板前，先結束或取消尚未放開的這一筆。
    /// 筆刷／橡皮擦會正常結束；未完成的折線、手繪與預覽會取消，不留下半筆。
    /// </summary>
    public void FinishOrCancelInProgressStroke()
    {
        if (_panning)
        {
            _panning = false;
            ReleaseMouseCapture();
        }

        if (!_drawing && _editor?.HasOpenStroke != true && _polyPoints.Count == 0 && _freehand.Count == 0)
            return;

        if (_editor is not null &&
            Tool is SegmentationCanvasTool.CircleBrush or SegmentationCanvasTool.SquareBrush or SegmentationCanvasTool.Eraser)
        {
            if (_editor.HasOpenStroke)
                _editor.EndStroke();
            DocumentEdited?.Invoke();
        }
        else if (_editor?.HasOpenStroke == true)
        {
            _editor.CancelStroke();
        }

        _polyPoints.Clear();
        _freehand.Clear();
        _edgeSnapBoxPreview = null;
        _samBoxPreview = null;
        _drawing = false;
        ReleaseMouseCapture();
        RefreshOverlay();
    }
    private MaskPoint _lastPixel;
    private MaskPoint _startPixel;
    private MaskPoint _hoverPixel;
    private readonly List<MaskPoint> _polyPoints = new();
    private readonly List<MaskPoint> _freehand = new();
    private AnnotationComponentInfo? _highlight;
    private MaskRect? _edgeSnapBoxPreview;
    private MaskRect? _samBoxPreview;
    private bool _isPointerInImage;
    private Point _hoverScreenPos;
    private List<AnnotationComponentInfo> _cachedDefectComponents = new();

    /// <summary>最高支援 40× 像素級放大。</summary>
    public const double MaxZoom = 40.0;

    /// <summary>超過此縮放倍率時啟用 NearestNeighbor 像素級銳利繪製。</summary>
    public const double CrispScalingThreshold = 1.5;

    private static readonly Pen CrosshairPen = FreezePen(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF))), 1.0) { DashStyle = DashStyles.Dash });
    private static readonly Pen CrosshairShadowPen = FreezePen(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(0x90, 0x00, 0x00, 0x00))), 2.0) { DashStyle = DashStyles.Dash });
    private static readonly Brush TagBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xC8, 0x16, 0x1B, 0x22)));
    private static readonly Brush PredScoreBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xD8, 0x00, 0x5B, 0x70)));
    private static readonly Brush TagTextBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)));
    private static readonly Typeface UiTypeface = new("Microsoft JhengHei UI");

    private static Pen FreezePen(Pen pen)
    {
        pen.Freeze();
        return pen;
    }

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
        MouseRightButtonUp += OnMouseRightButtonUp;
        MouseLeave += (_, _) =>
        {
            _isPointerInImage = false;
            HoverPixelChanged?.Invoke(null, 0, 0, 0, false);
            InvalidateVisual();
        };
        SizeChanged += (_, _) => InvalidateVisual();
    }

    public event Action? DocumentEdited;
    public event Action<string>? StatusHint;

    /// <summary>縮放倍率變更時觸發。</summary>
    public event Action<double>? ZoomChanged;

    /// <summary>滑鼠於影像區內移動或離開時觸發（pixel 為 null 表示離開影像區）。</summary>
    public event Action<MaskPoint?, byte, byte, byte, bool>? HoverPixelChanged;

    /// <summary>貼邊框選完成拖曳時觸發，參數為影像像素座標的矩形。</summary>
    public event Action<MaskRect>? EdgeSnapBoxSelected;

    /// <summary>SAM 正點或負點。第二個參數 true 為正點。</summary>
    public event Action<MaskPoint, bool>? SamPointClicked;

    /// <summary>SAM 拉框完成。</summary>
    public event Action<MaskRect>? SamBoxSelected;

    /// <summary>貼邊點選按下時觸發，參數為影像像素座標。</summary>
    public event Action<MaskPoint>? EdgeSnapPointClicked;

    /// <summary>預設為平移／檢視，避免一進入分割標注就因誤點而畫出筆刷點。</summary>
    public SegmentationCanvasTool Tool { get; set; } = SegmentationCanvasTool.Pan;
    public double OverlayOpacity { get; set; } = 0.45;
    public OverlayVisibilityOptions LayerVisibility { get; set; } = new();
    public bool ShowLabelNames { get; set; } = true;
    public bool ShowDefectScores { get; set; } = true;
    public byte[]? PredictionMask { get; set; }
    public IReadOnlyList<PredictedRegion>? PredictionRegions { get; set; }
    public double CurrentZoom => _zoom;
    public MaskRect? RoiPreview { get; set; }
    public bool RoiSelecting { get; set; }

    private void UpdateBitmapScalingMode()
    {
        var mode = _zoom > CrispScalingThreshold
            ? BitmapScalingMode.NearestNeighbor
            : BitmapScalingMode.Linear;
        if (RenderOptions.GetBitmapScalingMode(this) != mode)
            RenderOptions.SetBitmapScalingMode(this, mode);
    }

    public void Bind(SegmentationEditorState editor, BitmapSource? image, AnnotationComponentInfo? highlight = null)
    {
        if (!ReferenceEquals(_editor, editor))
            _edgeSnapBoxPreview = null;
        // 切換影像時先視為滑鼠不在影像內，等下一次滑鼠移動再重新判斷。
        if (!ReferenceEquals(_image, image))
            _isPointerInImage = false;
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
        _zoom = Math.Clamp(Math.Min(zx, zy) * 0.96, 0.05, MaxZoom);
        _offsetX = (ActualWidth - _image.PixelWidth * _zoom) / 2.0;
        _offsetY = (ActualHeight - _image.PixelHeight * _zoom) / 2.0;
        UpdateBitmapScalingMode();
        ZoomChanged?.Invoke(_zoom);
        InvalidateVisual();
    }

    /// <summary>以 100% 原始像素比例置中顯示。</summary>
    public void ZoomActualSize()
    {
        if (_image is null || ActualWidth <= 1 || ActualHeight <= 1)
            return;
        _zoom = 1.0;
        _offsetX = (ActualWidth - _image.PixelWidth * _zoom) / 2.0;
        _offsetY = (ActualHeight - _image.PixelHeight * _zoom) / 2.0;
        UpdateBitmapScalingMode();
        ZoomChanged?.Invoke(_zoom);
        InvalidateVisual();
    }

    public void FocusComponent(AnnotationComponentInfo component)
    {
        _highlight = component;
        if (_image is null)
            return;
        _zoom = Math.Clamp(Math.Min(ActualWidth / Math.Max(8, component.Width + 16), ActualHeight / Math.Max(8, component.Height + 16)), 0.2, MaxZoom);
        _offsetX = ActualWidth / 2.0 - component.CenterX * _zoom;
        _offsetY = ActualHeight / 2.0 - component.CenterY * _zoom;
        UpdateBitmapScalingMode();
        ZoomChanged?.Invoke(_zoom);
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

        UpdateBitmapScalingMode();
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

        // 在螢幕座標繪製銳利文字標籤、推論置信度分數與跟隨滑鼠的十字虛線準星
        DrawRegionAnnotations(dc);
        DrawCrosshair(dc);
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

        DrawSamPrompts(dc);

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
        // 滑鼠已離開影像（例如移到工具列或切換圖片）時不畫筆刷預覽圈，避免圓圈卡在邊緣。
        if (!_isPointerInImage || _editor is null)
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

        // 疊加層同時套用頂部圖層勾選開關、測試推論結果遮罩與智能／貼邊預覽。
        _overlay = RgbImageBufferConverter.BuildOverlay(
            _editor.Canvas,
            _editor.Document.Palette,
            OverlayOpacity,
            _editor.CombinedPreviewMask,
            LayerVisibility,
            PredictionMask);

        _cachedDefectComponents = ShowLabelNames && LayerVisibility.ShowDefect
            ? ConnectedComponentEngine.Extract(
                _editor.Canvas,
                _editor.CurrentImageId,
                _editor.CurrentViewId,
                _editor.Document.Palette,
                includeFocus: false,
                includeIgnore: false)
            : new List<AnnotationComponentInfo>();
    }

    private void DrawRegionAnnotations(DrawingContext dc)
    {
        if (_image is null)
            return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        if (ShowLabelNames && LayerVisibility.ShowDefect && _cachedDefectComponents.Count > 0)
        {
            foreach (var comp in _cachedDefectComponents)
            {
                if (string.IsNullOrWhiteSpace(comp.ClassName))
                    continue;
                double sx = _offsetX + comp.X * _zoom;
                double sy = _offsetY + comp.Y * _zoom - 18;
                if (sy < 4) sy = _offsetY + comp.Y * _zoom + 2;
                if (sx < -120 || sx > ActualWidth + 120 || sy < -30 || sy > ActualHeight + 30)
                    continue;
                DrawTagPill(dc, comp.ClassName, sx, sy, TagBgBrush, dpi);
            }
        }

        if (ShowDefectScores && LayerVisibility.ShowPrediction && PredictionRegions is { Count: > 0 })
        {
            foreach (var region in PredictionRegions)
            {
                string label = $"得分 {region.Score:0.00}";
                double sx = _offsetX + region.MinX * _zoom;
                double sy = _offsetY + (region.MaxY + 1) * _zoom + 2;
                if (sy > ActualHeight - 22) sy = _offsetY + region.MinY * _zoom - 18;
                if (sx < -120 || sx > ActualWidth + 120 || sy < -30 || sy > ActualHeight + 30)
                    continue;
                DrawTagPill(dc, label, sx, sy, PredScoreBgBrush, dpi);
            }
        }
    }

    private static void DrawTagPill(DrawingContext dc, string text, double x, double y, Brush bg, double dpi)
    {
        var ft = new FormattedText(
            text,
            System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            UiTypeface,
            11,
            TagTextBrush,
            dpi);
        var rect = new Rect(x, y, ft.Width + 8, ft.Height + 2);
        dc.DrawRoundedRectangle(bg, null, rect, 3, 3);
        dc.DrawText(ft, new Point(x + 4, y + 1));
    }

    private void DrawCrosshair(DrawingContext dc)
    {
        if (!_isPointerInImage || _image is null)
            return;

        double left = Math.Max(0, _offsetX);
        double top = Math.Max(0, _offsetY);
        double right = Math.Min(ActualWidth, _offsetX + _image.PixelWidth * _zoom);
        double bottom = Math.Min(ActualHeight, _offsetY + _image.PixelHeight * _zoom);
        if (right <= left || bottom <= top)
            return;

        double cx = Math.Clamp(_hoverScreenPos.X, left, right);
        double cy = Math.Clamp(_hoverScreenPos.Y, top, bottom);

        dc.DrawLine(CrosshairShadowPen, new Point(left, cy), new Point(right, cy));
        dc.DrawLine(CrosshairShadowPen, new Point(cx, top), new Point(cx, bottom));
        dc.DrawLine(CrosshairPen, new Point(left, cy), new Point(right, cy));
        dc.DrawLine(CrosshairPen, new Point(cx, top), new Point(cx, bottom));
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var pos = e.GetPosition(this);
        var img = ScreenToImage(pos);
        var factor = e.Delta > 0 ? 1.15 : 1 / 1.15;
        _zoom = Math.Clamp(_zoom * factor, 0.05, MaxZoom);
        _offsetX = pos.X - img.X * _zoom;
        _offsetY = pos.Y - img.Y * _zoom;
        UpdateBitmapScalingMode();
        ZoomChanged?.Invoke(_zoom);
        InvalidateVisual();
        e.Handled = true;
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        Focus();
        // SAM 的右鍵仍是負樣本；其他工具的右鍵留給畫布選單，不開始平移或繪製。
        if (e.ChangedButton == MouseButton.Right && Tool != SegmentationCanvasTool.Sam)
            return;

        var pixel = ToPixel(e.GetPosition(this));
        _hoverPixel = pixel;
        if (e.ChangedButton == MouseButton.Middle || Keyboard.IsKeyDown(Key.Space) || Tool == SegmentationCanvasTool.Pan)
        {
            _panning = true;
            _lastPan = e.GetPosition(this);
            CaptureMouse();
            return;
        }

        if (_editor is null)
            return;

        if (Tool == SegmentationCanvasTool.Sam && e.ChangedButton == MouseButton.Right)
        {
            SamPointClicked?.Invoke(pixel, false);
            InvalidateVisual();
            return;
        }

        if (e.ChangedButton != MouseButton.Left)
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

        if (Tool == SegmentationCanvasTool.Sam)
        {
            _drawing = true;
            _startPixel = pixel;
            _lastPixel = pixel;
            CaptureMouse();
            _samBoxPreview = new MaskRect(pixel.X, pixel.Y, 1, 1);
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
                if (_editor.HasSamPreview)
                {
                    _editor.StampSamDraft(pixel.X, pixel.Y, erase: false);
                    RefreshOverlay();
                    break;
                }
                _editor.BeginStroke();
                _editor.PaintStamp(pixel.X, pixel.Y);
                RefreshOverlay();
                break;
            case SegmentationCanvasTool.Eraser:
                if (_editor.HasSamPreview)
                {
                    _editor.StampSamDraft(pixel.X, pixel.Y, erase: true);
                    RefreshOverlay();
                    break;
                }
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
        _hoverScreenPos = pos;
        var imgPt = ScreenToImage(pos);
        bool inImage = _image is not null
            && imgPt.X >= 0 && imgPt.Y >= 0
            && imgPt.X < _image.PixelWidth && imgPt.Y < _image.PixelHeight;
        _isPointerInImage = inImage;
        _hoverPixel = ToPixel(pos);

        if (inImage && _editor?.CurrentImage is { } buf
            && _hoverPixel.X >= 0 && _hoverPixel.X < buf.Width
            && _hoverPixel.Y >= 0 && _hoverPixel.Y < buf.Height)
        {
            buf.GetPixel(_hoverPixel.X, _hoverPixel.Y, out byte r, out byte g, out byte b);
            HoverPixelChanged?.Invoke(_hoverPixel, r, g, b, buf.IsGrayscale);
        }
        else
        {
            HoverPixelChanged?.Invoke(null, 0, 0, 0, false);
        }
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

        if (Tool == SegmentationCanvasTool.Sam)
        {
            int x = Math.Min(_startPixel.X, pixel.X);
            int y = Math.Min(_startPixel.Y, pixel.Y);
            _samBoxPreview = new MaskRect(x, y, Math.Abs(pixel.X - _startPixel.X) + 1, Math.Abs(pixel.Y - _startPixel.Y) + 1);
            InvalidateVisual();
            return;
        }

        switch (Tool)
        {
            case SegmentationCanvasTool.CircleBrush:
            case SegmentationCanvasTool.SquareBrush:
                if (_editor.HasSamPreview)
                    _editor.StampSamDraftLine(_lastPixel.X, _lastPixel.Y, pixel.X, pixel.Y, erase: false);
                else
                    _editor.PaintLine(_lastPixel.X, _lastPixel.Y, pixel.X, pixel.Y, Tool == SegmentationCanvasTool.SquareBrush);
                _lastPixel = pixel;
                RefreshOverlay();
                break;
            case SegmentationCanvasTool.Eraser:
                if (_editor.HasSamPreview)
                    _editor.StampSamDraftLine(_lastPixel.X, _lastPixel.Y, pixel.X, pixel.Y, erase: true);
                else if (_editor.EraserShape == EraserShape.Line)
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

    /// <summary>非 SAM 工具時，右鍵放開通知宿主開啟畫布選單。</summary>
    public event Action? ContextMenuRequested;

    private void OnMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (Tool == SegmentationCanvasTool.Sam)
            return;
        ContextMenuRequested?.Invoke();
        e.Handled = true;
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
            case SegmentationCanvasTool.Sam:
            {
                int dx = Math.Abs(pixel.X - _startPixel.X);
                int dy = Math.Abs(pixel.Y - _startPixel.Y);
                _drawing = false;
                ReleaseMouseCapture();
                if (dx < 3 && dy < 3)
                {
                    bool positive = Keyboard.Modifiers != ModifierKeys.Shift;
                    SamPointClicked?.Invoke(_startPixel, positive);
                }
                else
                {
                    int x = Math.Min(_startPixel.X, pixel.X);
                    int y = Math.Min(_startPixel.Y, pixel.Y);
                    var rect = new MaskRect(x, y, Math.Abs(pixel.X - _startPixel.X) + 1, Math.Abs(pixel.Y - _startPixel.Y) + 1);
                    _samBoxPreview = rect;
                    SamBoxSelected?.Invoke(rect);
                }
                InvalidateVisual();
                return;
            }
            case SegmentationCanvasTool.CircleBrush:
            case SegmentationCanvasTool.SquareBrush:
            case SegmentationCanvasTool.Eraser:
                if (_editor.HasSamPreview)
                {
                    StatusHint?.Invoke("已修正 SAM 草稿，接受後才會寫入標注。");
                    break;
                }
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
        _samBoxPreview = null;
        InvalidateVisual();
    }

    private void DrawSamPrompts(DrawingContext dc)
    {
        if (_editor is null)
            return;
        var box = _samBoxPreview ?? _editor.SamPrompts.Box;
        if (box is { } samBox && samBox.Width > 0 && samBox.Height > 0)
        {
            var pen = new Pen(EdgeSnapBoxBrush, 1.4 / _zoom) { DashStyle = DashStyles.Dash };
            dc.DrawRectangle(null, pen, new Rect(samBox.X, samBox.Y, samBox.Width, samBox.Height));
        }

        foreach (var p in _editor.SamPrompts.Points)
        {
            var fill = p.Positive ? SmartForegroundBrush : Freeze(new SolidColorBrush(Color.FromRgb(0xE7, 0x4C, 0x3C)));
            double r = Math.Max(3.0, 4.0 / _zoom);
            dc.DrawEllipse(fill, new Pen(SmartOutlineBrush, 1.0 / _zoom), new Point(p.X + 0.5, p.Y + 0.5), r, r);
        }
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
