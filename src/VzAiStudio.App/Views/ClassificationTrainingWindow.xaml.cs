using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.App.Views;

/// <summary>第 8 階段分類訓練、推理、CAM 熱力圖與評估視窗。</summary>
public partial class ClassificationTrainingWindow : UserControl
{
    private readonly ClassificationTrainingViewModel _vm;

    public ClassificationTrainingWindow(StudioSession session, string nodeId)
    {
        InitializeComponent();
        _vm = new ClassificationTrainingViewModel(session, nodeId);
        DataContext = _vm;
        _vm.RequestClose += () => RequestCloseView?.Invoke();
        _vm.RequestNotice += (title, message) => new NoticeDialog(title, message, isError: false) { Owner = OwnerWindow() }.ShowDialog();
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
        DrawSeries(points, p => p.Loss, Brushes.OrangeRed, Math.Max(1e-6, points.Max(p => p.Loss)));
        DrawSeries(points, p => p.PixelRecall, Brushes.LimeGreen, 1);
        DrawSeries(points, p => p.PixelPrecision, Brushes.DeepSkyBlue, 1);
    }

    private void DrawSeries(List<TrainingCurvePoint> points, Func<TrainingCurvePoint, double> sel, Brush brush, double max)
    {
        var poly = new Polyline { Stroke = brush, StrokeThickness = 1.6 };
        double w = CurveCanvas.ActualWidth;
        double h = CurveCanvas.ActualHeight;
        for (int i = 0; i < points.Count; i++)
        {
            double x = points.Count == 1 ? 0 : i * (w - 8) / (points.Count - 1);
            double y = h - 8 - Math.Clamp(sel(points[i]) / Math.Max(1e-9, max), 0, 1) * (h - 16);
            poly.Points.Add(new Point(4 + x, y));
        }

        CurveCanvas.Children.Add(poly);
    }
}
