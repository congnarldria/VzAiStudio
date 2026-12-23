using System.Windows;
using Microsoft.Win32;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>第 9 階段 OCR 訓練視窗。</summary>
public partial class OcrTrainingWindow : Window
{
    public OcrTrainingWindow(StudioSession session, string nodeId)
    {
        InitializeComponent();
        var vm = new OcrTrainingViewModel(session, nodeId);
        DataContext = vm;
        vm.RequestClose += Close;
        vm.RequestNotice += (t, m) => new NoticeDialog(t, m, false) { Owner = this }.ShowDialog();
        vm.RequestWeightPath += () =>
        {
            var dlg = new OpenFileDialog { Filter = "VzAiStudio OCR 權重|*.pt;*.vzocr.pt|所有檔案|*.*" };
            return dlg.ShowDialog(this) == true ? dlg.FileName : null;
        };
    }
}
