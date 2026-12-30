using System.Windows.Controls;
using System.Windows;
using System.Windows.Input;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>第 13 階段 VLM 檢測工作視窗。</summary>
public partial class VlmDetectionWindow : UserControl
{
    private readonly VlmDetectionViewModel _vm;

    public VlmDetectionWindow(StudioSession session, string nodeId)
    {
        InitializeComponent();
        _vm = new VlmDetectionViewModel(session, nodeId);
        DataContext = _vm;
        _vm.RequestRefresh += RefreshCanvas;
        _vm.RequestFit += () => Canvas.FitToWindow();
        _vm.RequestClose += () => RequestCloseView?.Invoke();
        _vm.RequestNotice += (title, message) => new NoticeDialog(title, message, isError: true) { Owner = OwnerWindow() }.ShowDialog();
        Canvas.DocumentEdited += () => _vm.NotifyCanvasEdited();
        Canvas.StatusHint += hint => _vm.StatusText = hint;
        Loaded += (_, _) => RefreshCanvas();
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private void RefreshCanvas()
    {
        Canvas.Tool = _vm.CurrentTool;
        Canvas.IgnoreOpacity = _vm.IgnoreOpacity;
        Canvas.Bind(_vm.Editor, _vm.CurrentBitmap, _vm.Predictions);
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
