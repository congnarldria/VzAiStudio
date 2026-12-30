using System.Windows;
using System.Windows.Controls;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>第 10 階段非監督與 EL 異常分析共用工作視窗。</summary>
public partial class AnomalyWorkbenchWindow : UserControl
{
    private readonly AnomalyWorkbenchViewModel _vm;
    private readonly StudioSession _session;
    private readonly string _nodeId;

    public AnomalyWorkbenchWindow(StudioSession session, string nodeId, string typeId)
    {
        InitializeComponent();
        _session = session;
        _nodeId = nodeId;
        _vm = new AnomalyWorkbenchViewModel(session, nodeId, typeId);
        DataContext = _vm;
        // 內嵌工作區沒有視窗標題；節點名稱由 ViewModel 的 NodeTitle 顯示在畫面上方。
        _vm.RequestClose += () => RequestCloseView?.Invoke();
        _vm.RequestNotice += (t, m) => new NoticeDialog(t, m, false) { Owner = OwnerWindow() }.ShowDialog();
        _vm.RequestOpenMask += OpenMask;
        ScoreChart.BinClicked += idx => _vm.JumpToBin(idx);
        ScoreChart.ThresholdDragged += t => _vm.Threshold = t;
        Loaded += (_, _) =>
        {
            _vm.LoadSelected();
            ScoreChart.Redraw();
        };
    }

    private void OnImageChanged(object sender, SelectionChangedEventArgs e) => _vm.LoadSelected();

    private void OpenMask()
    {
        try
        {
            new SegmentationWindow(_session, _nodeId) { Owner = OwnerWindow() }.ShowDialog();
        }
        catch (Exception ex)
        {
            new NoticeDialog("缺陷遮罩", ex.Message, isError: true) { Owner = OwnerWindow() }.ShowDialog();
        }
    }
}
