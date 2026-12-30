using System.Windows;
using System.Windows.Controls;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>第 9 階段 EL 裝配檢查工作視窗。</summary>
public partial class ElAssemblyWindow : UserControl
{
    private readonly ElAssemblyViewModel _vm;
    public ElAssemblyWindow(StudioSession session, string nodeId)
    {
        InitializeComponent();
        _vm = new ElAssemblyViewModel(session, nodeId);
        DataContext = _vm;
        _vm.RequestClose += () => RequestCloseView?.Invoke();
        _vm.RequestNotice += (t, m) => new NoticeDialog(t, m, false) { Owner = OwnerWindow() }.ShowDialog();
        Loaded += (_, _) => _vm.LoadSelected();
    }

    private void OnImageChanged(object sender, SelectionChangedEventArgs e) => _vm.LoadSelected();
}
