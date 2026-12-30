using System.Windows.Controls;
using System.Windows;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>第 12 階段傳統視覺共用工作視窗。</summary>
public partial class VisionToolWorkbenchWindow : UserControl
{
    private readonly VisionToolWorkbenchViewModel _vm;

    public VisionToolWorkbenchWindow(StudioSession session, string nodeId)
    {
        InitializeComponent();
        _vm = new VisionToolWorkbenchViewModel(session, nodeId);
        DataContext = _vm;
        _vm.RequestClose += () => RequestCloseView?.Invoke();
        _vm.RequestNotice += (t, m) => new NoticeDialog(t, m, false) { Owner = OwnerWindow() }.ShowDialog();
        Loaded += (_, _) => _vm.LoadSelected();
    }
}
