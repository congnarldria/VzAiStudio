using System.Windows;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>第 9 階段定位／裝配檢查訓練視窗。</summary>
public partial class LocationTrainingWindow : Window
{
    public LocationTrainingWindow(StudioSession session, string nodeId, bool assembly = false)
    {
        InitializeComponent();
        var vm = new LocationTrainingViewModel(session, nodeId, assembly);
        DataContext = vm;
        vm.RequestClose += Close;
        vm.RequestNotice += (title, message) => new NoticeDialog(title, message, isError: false) { Owner = this }.ShowDialog();
    }
}
