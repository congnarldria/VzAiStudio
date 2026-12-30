using System.Windows;
using System.Windows.Controls;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>第 9 階段幾何匹配工作視窗。</summary>
public partial class GeometricMatchWindow : UserControl
{
    private readonly GeometricMatchViewModel _vm;

    public GeometricMatchWindow(StudioSession session, string nodeId)
    {
        InitializeComponent();
        _vm = new GeometricMatchViewModel(session, nodeId);
        DataContext = _vm;
        _vm.RequestClose += () => RequestCloseView?.Invoke();
        _vm.RequestNotice += (t, m) => new NoticeDialog(t, m, false) { Owner = OwnerWindow() }.ShowDialog();
        Loaded += (_, _) => _vm.LoadSelected();
    }

    private void OnImageChanged(object sender, SelectionChangedEventArgs e) => _vm.LoadSelected();
}
