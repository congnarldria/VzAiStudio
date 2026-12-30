using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using VzAiStudio.Core.Training;

namespace VzAiStudio.App.Controls;

/// <summary>
/// 分割訓練曲線：Loss 與百分比指標上下分圖、可點選圖例、真實數據、滑鼠停留顯示該輪數值。
/// 自繪 WPF Canvas，不引入第三方圖表套件。
/// </summary>
public partial class TrainingCurveChart : UserControl
{
    private static readonly Brush LossBrush = Freeze(Color.FromRgb(255, 140, 66));
    private static readonly Brush ValLossBrush = Freeze(Color.FromRgb(255, 209, 102));
    private static readonly Brush PrecisionBrush = Freeze(Color.FromRgb(59, 158, 255));
    private static readonly Brush RecallBrush = Freeze(Color.FromRgb(46, 204, 113));
    private static readonly Brush AxisBrush = Freeze(Color.FromRgb(154, 164, 181));
    private static readonly Brush GridBrush = Freeze(Color.FromRgb(68, 76, 92));
    private static readonly Brush BestBrush = Freeze(Color.FromRgb(232, 236, 242));
    private static readonly Brush HoverBrush = Freeze(Color.FromRgb(232, 236, 242));

    private IReadOnlyList<TrainingCurvePoint> _points = [];
    private int? _bestEpoch;
    private int? _hoverIndex;

    public TrainingCurveChart()
    {
        InitializeComponent();
    }

    /// <summary>以真實曲線點重繪。bestEpoch 有值時標出最佳輪。</summary>
    public void SetData(IReadOnlyList<TrainingCurvePoint> points, int? bestEpoch)
    {
        _points = points ?? [];
        _bestEpoch = bestEpoch;
        Redraw();
    }

    private void OnLegendClick(object sender, RoutedEventArgs e) => Redraw();

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => Redraw();

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        _hoverIndex = null;
        HoverCard.Visibility = Visibility.Collapsed;
        Redraw();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_points.Count == 0 || PlotCanvas.ActualWidth < 40)
            return;
        var layout = MeasureLayout();
        var pos = e.GetPosition(PlotCanvas);
        int index = NearestIndex(pos.X, layout);
        if (_hoverIndex != index)
        {
            _hoverIndex = index;
            Redraw();
        }

        var p = _points[index];
        HoverText.Text = FormatHover(p);
        HoverCard.Visibility = Visibility.Visible;
        double left = Math.Min(Math.Max(8, pos.X + 12), Math.Max(8, PlotCanvas.ActualWidth - 220));
        double top = Math.Min(Math.Max(8, pos.Y + 12), Math.Max(8, PlotCanvas.ActualHeight - 120));
        HoverCard.Margin = new Thickness(left, top, 0, 0);
    }

    private void Redraw()
    {
        PlotCanvas.Children.Clear();
        double w = PlotCanvas.ActualWidth;
        double h = PlotCanvas.ActualHeight;
        if (w < 40 || h < 80)
            return;

        if (_points.Count == 0)
        {
            AddText("尚無訓練曲線。", 12, 12, AxisBrush, 12);
            return;
        }

        var layout = MeasureLayout();
        DrawPlotBackground(layout.Loss, "Loss", layout.LossMin, layout.LossMax, "0.###");
        DrawPlotBackground(layout.Pct, "百分比", 0, 100, "0");
        DrawEpochAxis(layout);

        bool smooth = SmoothToggle.IsChecked == true;
        if (LossToggle.IsChecked == true)
            DrawSeries(layout.Loss, SelectLoss(p => p.Loss), layout.LossMin, layout.LossMax, LossBrush, smooth);
        if (ValLossToggle.IsChecked == true && _points.Any(p => p.ValLoss.HasValue))
            DrawSeries(layout.Loss, SelectLoss(p => p.ValLoss), layout.LossMin, layout.LossMax, ValLossBrush, smooth);
        if (PrecisionToggle.IsChecked == true)
            DrawSeries(layout.Pct, p => p.PixelPrecisionAvailable ? p.PixelPrecision * 100.0 : null, 0, 100, PrecisionBrush, smooth);
        if (RecallToggle.IsChecked == true)
            DrawSeries(layout.Pct, p => p.PixelRecallAvailable ? p.PixelRecall * 100.0 : null, 0, 100, RecallBrush, smooth);

        if (_bestEpoch is int best)
            DrawBestMarker(layout, best);
        if (_hoverIndex is int hi && hi >= 0 && hi < _points.Count)
            DrawHoverLine(layout, hi);

        if (smooth)
            AddText("目前顯示為平滑曲線，原始數據未改寫。", layout.Left, h - 16, ValLossBrush, 10);
    }

    private Layout MeasureLayout()
    {
        double w = PlotCanvas.ActualWidth;
        double h = PlotCanvas.ActualHeight;
        const double left = 46;
        const double right = 10;
        const double top = 8;
        const double bottom = 22;
        const double gap = 18;
        double plotW = Math.Max(10, w - left - right);
        double remain = Math.Max(40, h - top - bottom - gap);
        double lossH = remain * 0.48;
        double pctH = remain - lossH;
        var loss = new PlotRect(left, top, plotW, lossH);
        var pct = new PlotRect(left, top + lossH + gap, plotW, pctH);

        var lossValues = new List<double>();
        foreach (var p in _points)
        {
            if (LossToggle.IsChecked == true)
                lossValues.Add(p.Loss);
            if (ValLossToggle.IsChecked == true && p.ValLoss is double vl)
                lossValues.Add(vl);
        }

        double min = lossValues.Count == 0 ? 0 : lossValues.Min();
        double max = lossValues.Count == 0 ? 1 : lossValues.Max();
        if (Math.Abs(max - min) < 1e-9)
        {
            min -= 0.01;
            max += 0.01;
        }
        else
        {
            double pad = (max - min) * 0.12;
            min -= pad;
            max += pad;
        }

        return new Layout(loss, pct, min, max, left, plotW, _points.Count);
    }

    private void DrawPlotBackground(PlotRect plot, string title, double min, double max, string format)
    {
        PlotCanvas.Children.Add(new Rectangle
        {
            Width = plot.W,
            Height = plot.H,
            Stroke = GridBrush,
            StrokeThickness = 1,
            Fill = Brushes.Transparent
        });
        Canvas.SetLeft(PlotCanvas.Children[^1], plot.X);
        Canvas.SetTop(PlotCanvas.Children[^1], plot.Y);

        AddText(title, 4, plot.Y, AxisBrush, 11);
        for (int i = 0; i <= 4; i++)
        {
            double t = i / 4.0;
            double y = plot.Y + plot.H - t * plot.H;
            PlotCanvas.Children.Add(new Line
            {
                X1 = plot.X,
                X2 = plot.X + plot.W,
                Y1 = y,
                Y2 = y,
                Stroke = GridBrush,
                StrokeThickness = 0.6,
                Opacity = 0.7
            });
            double value = min + (max - min) * t;
            AddText(value.ToString(format, CultureInfo.InvariantCulture), 2, y - 7, AxisBrush, 10);
        }
    }

    private void DrawEpochAxis(Layout layout)
    {
        int n = _points.Count;
        int ticks = Math.Min(6, Math.Max(2, n));
        for (int i = 0; i < ticks; i++)
        {
            int idx = n == 1 ? 0 : (int)Math.Round(i * (n - 1) / (double)(ticks - 1));
            double x = XOf(idx, layout);
            AddText(_points[idx].Epoch.ToString(CultureInfo.InvariantCulture), x - 6, layout.Pct.Y + layout.Pct.H + 3, AxisBrush, 10);
        }

        AddText("輪次", layout.Left + layout.PlotW - 28, layout.Pct.Y + layout.Pct.H + 3, AxisBrush, 10);
    }

    private void DrawSeries(PlotRect plot, Func<TrainingCurvePoint, double?> selector, double min, double max, Brush brush, bool smooth)
    {
        var raw = new List<(int Index, double Value)>();
        for (int i = 0; i < _points.Count; i++)
        {
            if (selector(_points[i]) is double v && double.IsFinite(v))
                raw.Add((i, v));
        }

        if (raw.Count == 0)
            return;

        var values = smooth ? Smooth(raw) : raw;
        var poly = new Polyline { Stroke = brush, StrokeThickness = 1.8 };
        var layout = MeasureLayout();
        foreach (var item in values)
        {
            double x = XOf(item.Index, layout);
            double y = YOf(item.Value, min, max, plot);
            poly.Points.Add(new Point(x, y));
        }

        PlotCanvas.Children.Add(poly);
        foreach (var item in raw)
        {
            var dot = new Ellipse { Width = 5, Height = 5, Fill = brush };
            Canvas.SetLeft(dot, XOf(item.Index, layout) - 2.5);
            Canvas.SetTop(dot, YOf(item.Value, min, max, plot) - 2.5);
            PlotCanvas.Children.Add(dot);
        }
    }

    private void DrawBestMarker(Layout layout, int bestEpoch)
    {
        int idx = -1;
        for (int i = 0; i < _points.Count; i++)
        {
            if (_points[i].Epoch == bestEpoch)
            {
                idx = i;
                break;
            }
        }

        if (idx < 0)
            return;
        double x = XOf(idx, layout);
        PlotCanvas.Children.Add(new Line
        {
            X1 = x,
            X2 = x,
            Y1 = layout.Loss.Y,
            Y2 = layout.Pct.Y + layout.Pct.H,
            Stroke = BestBrush,
            StrokeThickness = 1,
            StrokeDashArray = new DoubleCollection { 3, 3 },
            Opacity = 0.85
        });
        AddText("最佳", x + 3, layout.Loss.Y + 2, BestBrush, 10);
    }

    private void DrawHoverLine(Layout layout, int index)
    {
        double x = XOf(index, layout);
        PlotCanvas.Children.Add(new Line
        {
            X1 = x,
            X2 = x,
            Y1 = layout.Loss.Y,
            Y2 = layout.Pct.Y + layout.Pct.H,
            Stroke = HoverBrush,
            StrokeThickness = 1,
            Opacity = 0.7
        });
    }

    private int NearestIndex(double x, Layout layout)
    {
        if (_points.Count == 1)
            return 0;
        double t = (x - layout.Left) / Math.Max(1, layout.PlotW);
        int idx = (int)Math.Round(Math.Clamp(t, 0, 1) * (_points.Count - 1));
        return Math.Clamp(idx, 0, _points.Count - 1);
    }

    private static double XOf(int index, Layout layout)
    {
        if (layout.Count <= 1)
            return layout.Left + layout.PlotW / 2;
        return layout.Left + index * layout.PlotW / (layout.Count - 1);
    }

    private static double YOf(double value, double min, double max, PlotRect plot)
    {
        double t = (value - min) / Math.Max(1e-12, max - min);
        return plot.Y + plot.H - Math.Clamp(t, 0, 1) * plot.H;
    }

    private Func<TrainingCurvePoint, double?> SelectLoss(Func<TrainingCurvePoint, double?> selector) => selector;

    private static List<(int Index, double Value)> Smooth(List<(int Index, double Value)> raw)
    {
        if (raw.Count < 3)
            return raw;
        var smoothed = new List<(int Index, double Value)>(raw.Count);
        for (int i = 0; i < raw.Count; i++)
        {
            double sum = raw[i].Value;
            int n = 1;
            if (i > 0) { sum += raw[i - 1].Value; n++; }
            if (i + 1 < raw.Count) { sum += raw[i + 1].Value; n++; }
            smoothed.Add((raw[i].Index, sum / n));
        }

        return smoothed;
    }

    private string FormatHover(TrainingCurvePoint p)
    {
        string recall = p.PixelRecallAvailable
            ? (p.PixelRecall * 100).ToString("0.00", CultureInfo.InvariantCulture) + "%"
            : "無法計算：" + (string.IsNullOrWhiteSpace(p.PixelRecallUnavailableReason) ? "分母為 0" : p.PixelRecallUnavailableReason);
        string precision = p.PixelPrecisionAvailable
            ? (p.PixelPrecision * 100).ToString("0.00", CultureInfo.InvariantCulture) + "%"
            : "無法計算：" + (string.IsNullOrWhiteSpace(p.PixelPrecisionUnavailableReason) ? "分母為 0" : p.PixelPrecisionUnavailableReason);
        string lr = p.LearningRate is double l ? l.ToString("0.######", CultureInfo.InvariantCulture) : "—";
        string elapsed = p.ElapsedMs > 0 ? p.ElapsedMs.ToString("0", CultureInfo.InvariantCulture) + " ms" : "—";
        string val = p.ValLoss is double vl ? vl.ToString("0.####", CultureInfo.InvariantCulture) : "無驗證集";
        return $"第 {p.Epoch} 輪\nLoss {p.Loss:0.####}\n驗證 Loss {val}\n精確率 {precision}\n召回率 {recall}\n學習率 {lr}\n該輪耗時 {elapsed}";
    }

    private void AddText(string text, double x, double y, Brush brush, double size)
    {
        var tb = new TextBlock { Text = text, Foreground = brush, FontSize = size };
        Canvas.SetLeft(tb, x);
        Canvas.SetTop(tb, y);
        PlotCanvas.Children.Add(tb);
    }

    private static SolidColorBrush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private readonly record struct PlotRect(double X, double Y, double W, double H);

    private readonly record struct Layout(PlotRect Loss, PlotRect Pct, double LossMin, double LossMax, double Left, double PlotW, int Count);
}
