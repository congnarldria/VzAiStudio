using System.Windows;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>第 8 階段分類標注與樣本分佈視窗。</summary>
public partial class ClassificationWindow : Window
{
    private readonly ClassificationViewModel _vm;

    public ClassificationWindow(StudioSession session, string nodeId)
    {
        InitializeComponent();
        _vm = new ClassificationViewModel(session, nodeId);
        DataContext = _vm;
        _vm.RequestRefresh += RefreshCanvas;
        _vm.RequestFit += () => Canvas.FitToWindow();
        _vm.RequestClose += Close;
        _vm.RequestNotice += (title, message) => new NoticeDialog(title, message, isError: false) { Owner = this }.ShowDialog();
        _vm.RequestOpenTraining += () =>
        {
            var train = new ClassificationTrainingWindow(session, nodeId) { Owner = this };
            train.ShowDialog();
            RefreshCanvas();
        };
        Canvas.IgnoreEdited += () => _vm.NotifyIgnoreEdited(Canvas.IgnoreMask);
        Loaded += (_, _) => RefreshCanvas();
    }

    private void RefreshCanvas()
    {
        Canvas.PaintIgnore = _vm.PaintIgnore;
        Canvas.BrushSize = _vm.BrushSize;
        Canvas.IgnoreOpacity = _vm.IgnoreOpacity;
        Canvas.Bind(_vm.CurrentBitmap, _vm.IgnoreMask, _vm.Heatmap, 0.45);
    }
}
