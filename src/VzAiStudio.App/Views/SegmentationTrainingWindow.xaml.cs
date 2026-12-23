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
        Loaded += (_, _) => DrawCurves();
        CurveCanvas.SizeChanged += (_, _) => DrawCurves();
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
}
