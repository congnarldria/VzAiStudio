using System.Windows;
using System.Windows.Controls;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>第 10 階段非監督與 EL 異常分析共用工作視窗。</summary>
public partial class AnomalyWorkbenchWindow : Window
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
        Title = _vm.NodeTitle;
        _vm.RequestClose += Close;
        _vm.RequestNotice += (t, m) => new NoticeDialog(t, m, false) { Owner = this }.ShowDialog();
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
            new SegmentationWindow(_session, _nodeId) { Owner = this }.ShowDialog();
        }
        catch (Exception ex)
        {
            new NoticeDialog("缺陷遮罩", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
    }
}
