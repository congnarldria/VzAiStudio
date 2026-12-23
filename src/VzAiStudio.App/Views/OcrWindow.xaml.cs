using System.Windows;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>第 9 階段 OCR 標注工作視窗。</summary>
public partial class OcrWindow : Window
{
    private readonly OcrViewModel _vm;
    public OcrWindow(StudioSession session, string nodeId)
    {
        InitializeComponent();
        _vm = new OcrViewModel(session, nodeId);
        DataContext = _vm;
        _vm.RequestRefresh += () => { Canvas.Tool = _vm.CurrentTool; Canvas.Bind(_vm.Editor, _vm.CurrentBitmap); };
        _vm.RequestFit += () => Canvas.FitToWindow();
        _vm.RequestClose += Close;
        _vm.RequestOpenTraining += () => new OcrTrainingWindow(session, nodeId) { Owner = this }.ShowDialog();
        _vm.RequestNotice += (t, m) => new NoticeDialog(t, m, false) { Owner = this }.ShowDialog();
        Canvas.DocumentEdited += () => _vm.NotifyCanvasEdited();
        Loaded += (_, _) => { Canvas.Tool = _vm.CurrentTool; Canvas.Bind(_vm.Editor, _vm.CurrentBitmap); };
    }
}
