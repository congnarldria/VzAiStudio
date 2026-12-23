using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using VzAiStudio.Core.Anomaly;

namespace VzAiStudio.App.Controls;

/// <summary>互動式得分分布圖：OK 綠、NG 紅、未標注灰，可拖曳閾值線並點選區間。</summary>
public partial class ScoreDistributionChartControl : UserControl
{
    public static readonly DependencyProperty ResultProperty = DependencyProperty.Register(
        nameof(Result), typeof(ScoreDistributionResult), typeof(ScoreDistributionChartControl),
        new PropertyMetadata(null, (_, _) => { }));

    public static readonly DependencyProperty ThresholdProperty = DependencyProperty.Register(
        nameof(Threshold), typeof(double), typeof(ScoreDistributionChartControl),
        new FrameworkPropertyMetadata(0.5, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnThresholdChanged));

    private bool _dragging;

    public ScoreDistributionChartControl()
    {
        InitializeComponent();
        Loaded += (_, _) => Redraw();
        SizeChanged += (_, _) => Redraw();
    }

    public ScoreDistributionResult? Result
    {
        get => (ScoreDistributionResult?)GetValue(ResultProperty);
        set { SetValue(ResultProperty, value); Redraw(); }
    }

    public double Threshold
    {
        get => (double)GetValue(ThresholdProperty);
        set => SetValue(ThresholdProperty, value);
    }

    public event Action<int>? BinClicked;
    public event Action<double>? ThresholdDragged;

    private static void OnThresholdChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ScoreDistributionChartControl c)
            c.Redraw();
    }

    public void Redraw()
    {
        if (ChartCanvas is null)
            return;
        ChartCanvas.Children.Clear();
        var result = Result;
        if (result is null || result.Bins.Count == 0 || ChartCanvas.ActualWidth < 10 || ChartCanvas.ActualHeight < 10)
            return;

        double w = ChartCanvas.ActualWidth;
        double h = ChartCanvas.ActualHeight;
        int max = Math.Max(1, result.Bins.Max(b => b.Total));
        double slot = w / result.Bins.Count;
        for (int i = 0; i < result.Bins.Count; i++)
        {
            var bin = result.Bins[i];
            double x = i * slot + 2;
            double bw = Math.Max(2, slot - 4);
            double okH = (h - 18) * bin.OkCount / max;
            double ngH = (h - 18) * bin.NgCount / max;
            double unH = (h - 18) * bin.UnlabeledCount / max;
            double y = h - 16;
            AddBar(x, y - unH, bw, unH, Color.FromRgb(0x7D, 0x87, 0x98), i);
            y -= unH;
            AddBar(x, y - okH, bw, okH, Color.FromRgb(0x2E, 0xCC, 0x71), i);
            y -= okH;
            AddBar(x, y - ngH, bw, ngH, Color.FromRgb(0xE7, 0x4C, 0x3C), i);
        }

        double tx = result.ScoreMax <= 0 ? 0 : Threshold / result.ScoreMax * w;
        var line = new Line
        {
            X1 = tx, X2 = tx, Y1 = 0, Y2 = h - 14,
            Stroke = new SolidColorBrush(Color.FromRgb(0x3B, 0x9E, 0xFF)),
            StrokeThickness = 2
        };
        ChartCanvas.Children.Add(line);
        var label = new TextBlock
        {
            Text = $"閾值 {Threshold:0.###} ／上限 {result.ScoreMax:0}",
            Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xEC, 0xF2)),
            FontSize = 11
        };
        Canvas.SetLeft(label, 4);
        Canvas.SetTop(label, 2);
        ChartCanvas.Children.Add(label);
    }

    private void AddBar(double x, double y, double w, double h, Color color, int index)
    {
        if (h <= 0) return;
        var rect = new Rectangle
        {
            Width = w,
            Height = h,
            Fill = new SolidColorBrush(color),
            Tag = index,
            Cursor = Cursors.Hand
        };
        Canvas.SetLeft(rect, x);
        Canvas.SetTop(rect, y);
        ChartCanvas.Children.Add(rect);
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        var p = e.GetPosition(ChartCanvas);
        if (Result is null) return;
        double tx = Result.ScoreMax <= 0 ? 0 : Threshold / Result.ScoreMax * ChartCanvas.ActualWidth;
        if (Math.Abs(p.X - tx) <= 6)
        {
            _dragging = true;
            ChartCanvas.CaptureMouse();
            return;
        }

        if (e.OriginalSource is Rectangle rect && rect.Tag is int idx)
            BinClicked?.Invoke(idx);
        else
        {
            int bin = (int)(p.X / Math.Max(1, ChartCanvas.ActualWidth) * Result.Bins.Count);
            BinClicked?.Invoke(Math.Clamp(bin, 0, Result.Bins.Count - 1));
        }
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging || Result is null) return;
        var p = e.GetPosition(ChartCanvas);
        double t = Math.Clamp(p.X / Math.Max(1, ChartCanvas.ActualWidth) * Result.ScoreMax, 0, Result.ScoreMax);
        Threshold = t;
        ThresholdDragged?.Invoke(t);
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        _dragging = false;
        ChartCanvas.ReleaseMouseCapture();
    }
}
