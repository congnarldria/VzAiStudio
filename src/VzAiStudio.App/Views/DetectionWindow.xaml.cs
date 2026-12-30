using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>第 8 階段檢測標注工作視窗。</summary>
public partial class DetectionWindow : UserControl
{
    private readonly DetectionViewModel _vm;

    public DetectionWindow(StudioSession session, string nodeId)
    {
        InitializeComponent();
        _vm = new DetectionViewModel(session, nodeId);
        DataContext = _vm;
        _vm.RequestRefresh += RefreshCanvas;
        _vm.RequestFit += () => Canvas.FitToWindow();
        _vm.RequestClose += () => RequestCloseView?.Invoke();
        _vm.RequestNotice += (title, message) => new NoticeDialog(title, message, isError: false) { Owner = OwnerWindow() }.ShowDialog();
        _vm.RequestOpenTraining += () =>
        {
            RequestOpenTrainingView?.Invoke();
        };
        _vm.RequestCollectSmart += () => _vm.SmartStrokes = Canvas.SmartStrokes;
        Canvas.DocumentEdited += () => _vm.NotifyCanvasEdited();
        Canvas.StatusHint += hint => _vm.StatusText = hint;
        Loaded += (_, _) => RefreshCanvas();
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private void RefreshCanvas()
    {
        Canvas.Tool = _vm.CurrentTool;
        Canvas.IgnoreOpacity = _vm.IgnoreOpacity;
        _vm.SmartStrokes = Canvas.SmartStrokes;
        Canvas.Bind(_vm.Editor, _vm.CurrentBitmap);
    }

    private void OnLabelDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox { SelectedItem: DetectionLabelItem item })
            _vm.ToggleVisibleCommand.Execute(item);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Z)
        {
            _vm.UndoCommand.Execute(null);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Y)
        {
            _vm.RedoCommand.Execute(null);
            e.Handled = true;
        }
    }
}
