using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.App.Views;

/// <summary>第 7 階段分割訓練、推理、閾值與評估視窗。</summary>
public partial class SegmentationTrainingWindow : Window
{
    private readonly SegmentationTrainingViewModel _vm;

    public SegmentationTrainingWindow(StudioSession session, string nodeId)
    {
        InitializeComponent();
        _vm = new SegmentationTrainingViewModel(session, nodeId);
        DataContext = _vm;
        _vm.RequestClose += Close;
        _vm.RequestNotice += (title, message) =>
        {
            new NoticeDialog(title, message, isError: false) { Owner = this }.ShowDialog();
        };
        _vm.RequestRefreshCurves += DrawCurves;
        _vm.RequestRefreshPrCurve += DrawPrCurve;
        Loaded += (_, _) => { DrawCurves(); DrawPrCurve(); };
        CurveCanvas.SizeChanged += (_, _) => DrawCurves();
        PrCurveCanvas.SizeChanged += (_, _) => DrawPrCurve();
    }

    private void OnMatrixSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: ConfusionCellItem item })
            _vm.SelectMatrixCell(item);
    }

    private void DrawCurves()
    {
        CurveCanvas.Children.Clear();
        var points = _vm.CurvePoints.ToList();
        if (points.Count == 0 || CurveCanvas.ActualWidth < 10 || CurveCanvas.ActualHeight < 10)
            return;

        DrawSeries(points, p => p.Loss, Brushes.OrangeRed, NormalizeLoss(points));
        DrawSeries(points, p => p.PixelRecall, Brushes.LimeGreen, 1);
        DrawSeries(points, p => p.PixelPrecision, Brushes.DeepSkyBlue, 1);
    }

    private static double NormalizeLoss(List<TrainingCurvePoint> points)
    {
        double max = points.Max(p => p.Loss);
        return max <= 1e-9 ? 1 : max;
    }

    private void DrawSeries(List<TrainingCurvePoint> points, Func<TrainingCurvePoint, double> selector, Brush brush, double max)
    {
        var poly = new Polyline { Stroke = brush, StrokeThickness = 1.6 };
        double w = CurveCanvas.ActualWidth;
        double h = CurveCanvas.ActualHeight;
        for (int i = 0; i < points.Count; i++)
        {
            double x = points.Count == 1 ? w / 2 : i * (w - 8) / (points.Count - 1) + 4;
            double y = h - 4 - Math.Clamp(selector(points[i]) / max, 0, 1) * (h - 8);
            poly.Points.Add(new Point(x, y));
        }

        CurveCanvas.Children.Add(poly);
    }

    /// <summary>
    /// P1-3：以真實閾值掃描點繪製 PR 曲線（橫軸召回率、縱軸精確率），並標出最佳 F1 與零漏檢建議點。
    /// 沒有評估資料時清空畫布，由 XAML 顯示「尚無評估資料」，不畫任何假曲線。
    /// </summary>
    private void DrawPrCurve()
    {
        PrCurveCanvas.Children.Clear();
        var points = _vm.PrPoints.ToList();
        double w = PrCurveCanvas.ActualWidth;
        double h = PrCurveCanvas.ActualHeight;
        if (!_vm.HasPrCurve || points.Count == 0 || w < 40 || h < 40)
            return;

        const double left = 40, bottom = 26, top = 10, right = 12;
        double plotW = w - left - right;
        double plotH = h - top - bottom;
        double X(double recall) => left + Math.Clamp(recall, 0, 1) * plotW;
        double Y(double precision) => top + (1 - Math.Clamp(precision, 0, 1)) * plotH;

        var axisBrush = Brushes.Gray;
        for (int i = 0; i <= 5; i++)
        {
            double v = i / 5.0;
            PrCurveCanvas.Children.Add(new Line { X1 = X(v), X2 = X(v), Y1 = top, Y2 = top + plotH, Stroke = axisBrush, StrokeThickness = 0.4, Opacity = 0.4 });
            PrCurveCanvas.Children.Add(new Line { X1 = left, X2 = left + plotW, Y1 = Y(v), Y2 = Y(v), Stroke = axisBrush, StrokeThickness = 0.4, Opacity = 0.4 });
            var xt = new TextBlock { Text = v.ToString("0.0"), Foreground = axisBrush, FontSize = 10 };
            Canvas.SetLeft(xt, X(v) - 8);
            Canvas.SetTop(xt, top + plotH + 3);
            PrCurveCanvas.Children.Add(xt);
            var yt = new TextBlock { Text = v.ToString("0.0"), Foreground = axisBrush, FontSize = 10 };
            Canvas.SetLeft(yt, 6);
            Canvas.SetTop(yt, Y(v) - 7);
            PrCurveCanvas.Children.Add(yt);
        }

        PrCurveCanvas.Children.Add(new Line { X1 = left, X2 = left + plotW, Y1 = top + plotH, Y2 = top + plotH, Stroke = Brushes.LightGray, StrokeThickness = 1 });
        PrCurveCanvas.Children.Add(new Line { X1 = left, X2 = left, Y1 = top, Y2 = top + plotH, Stroke = Brushes.LightGray, StrokeThickness = 1 });
        var xl = new TextBlock { Text = "召回率", Foreground = Brushes.LightGray, FontSize = 10 };
        Canvas.SetLeft(xl, left + plotW - 36);
        Canvas.SetTop(xl, top + plotH + 12);
        PrCurveCanvas.Children.Add(xl);
        var yl = new TextBlock { Text = "精確率", Foreground = Brushes.LightGray, FontSize = 10 };
        Canvas.SetLeft(yl, 2);
        Canvas.SetTop(yl, top - 2);
        PrCurveCanvas.Children.Add(yl);

        var ordered = points.OrderBy(p => p.Recall).ThenBy(p => p.Precision).ToList();
        var poly = new Polyline { Stroke = Brushes.DeepSkyBlue, StrokeThickness = 1.8 };
        foreach (var p in ordered)
            poly.Points.Add(new Point(X(p.Recall), Y(p.Precision)));
        PrCurveCanvas.Children.Add(poly);

        foreach (var p in points)
        {
            bool isBest = _vm.PrBestF1Threshold is { } b && Math.Abs(p.Threshold - b) < 1e-9;
            bool isZero = _vm.PrZeroMissThreshold is { } z && Math.Abs(p.Threshold - z) < 1e-9;
            bool isCurrent = Math.Abs(p.Threshold - _vm.CurrentPixelThreshold) < 0.025 + 1e-9 &&
                             Math.Abs(p.Threshold - _vm.CurrentPixelThreshold) <= points.Min(q => Math.Abs(q.Threshold - _vm.CurrentPixelThreshold)) + 1e-9;
            double size = isBest || isZero ? 9 : 5;
            var dot = new Ellipse
            {
                Width = size,
                Height = size,
                Fill = isBest ? Brushes.Orange : isZero ? Brushes.LimeGreen : Brushes.DeepSkyBlue,
                Stroke = isCurrent ? Brushes.White : null,
                StrokeThickness = isCurrent ? 1.5 : 0,
                ToolTip = $"閾值 {p.Threshold:0.00}：精確率 {p.Precision:P1}、召回率 {p.Recall:P1}、F1 {p.F1:P1}、漏檢率 {p.MissRate:P1}、過殺率 {p.OverkillRate:P1}"
            };
            Canvas.SetLeft(dot, X(p.Recall) - size / 2);
            Canvas.SetTop(dot, Y(p.Precision) - size / 2);
            PrCurveCanvas.Children.Add(dot);
            var label = new TextBlock { Text = p.Threshold.ToString("0.00"), Foreground = Brushes.LightGray, FontSize = 9 };
            Canvas.SetLeft(label, X(p.Recall) + 4);
            Canvas.SetTop(label, Y(p.Precision) - 12);
            PrCurveCanvas.Children.Add(label);
        }

        var legend = new TextBlock
        {
            Text = "橘點＝最佳 F1 建議閾值；綠點＝零漏檢下最低過殺閾值；白框＝最接近目前閾值的掃描點",
            Foreground = Brushes.LightGray,
            FontSize = 9
        };
        Canvas.SetLeft(legend, left + 6);
        Canvas.SetTop(legend, top + 2);
        PrCurveCanvas.Children.Add(legend);
    }
}
