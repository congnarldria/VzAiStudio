using System.Windows;
using System.Windows.Controls;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>第 9 階段 EL OCR 工作視窗。</summary>
public partial class ElOcrWindow : UserControl
{
    private readonly ElOcrViewModel _vm;
    public ElOcrWindow(StudioSession session, string nodeId)
    {
        InitializeComponent();
        _vm = new ElOcrViewModel(session, nodeId);
        DataContext = _vm;
        _vm.RequestClose += () => RequestCloseView?.Invoke();
        _vm.RequestNotice += (t, m) => new NoticeDialog(t, m, false) { Owner = OwnerWindow() }.ShowDialog();
        Loaded += (_, _) => _vm.LoadSelected();
    }

    private void OnImageChanged(object sender, SelectionChangedEventArgs e) => _vm.LoadSelected();
}
