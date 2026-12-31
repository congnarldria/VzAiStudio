using System.Windows;
using Microsoft.Win32;
using VzAiStudio.App.ViewModels;

namespace VzAiStudio.App.Views;

/// <summary>缺陷圖生成與挑圖獨立視窗。</summary>
public partial class DefectSynthWindow : Window
{
    private readonly DefectSynthViewModel _vm;

    public DefectSynthWindow(DefectSynthViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
    }

    private void OnBrowseOk(object sender, RoutedEventArgs e) => BrowseFolder(p => _vm.OkFolder = p);
    private void OnBrowseDefect(object sender, RoutedEventArgs e) => BrowseFolder(p => _vm.DefectFolder = p);
    private void OnBrowseOutput(object sender, RoutedEventArgs e) => BrowseFolder(p => _vm.OutputFolder = p);
    private void OnBrowseLocate(object sender, RoutedEventArgs e) => BrowseFolder(p => _vm.LocateFolder = p);

    private async void OnGenerate(object sender, RoutedEventArgs e)
    {
        try
        {
            await _vm.GenerateAsync();
        }
        catch (Exception ex)
        {
            _vm.Status = ex.Message;
        }
    }

    private void OnSavePrompt(object sender, RoutedEventArgs e) => _vm.SaveCustomPrompt();
    private void OnLoadSession(object sender, RoutedEventArgs e) => _vm.LoadExistingSession();
    private void OnKeep(object sender, RoutedEventArgs e) => _vm.KeepCurrent();
    private void OnReject(object sender, RoutedEventArgs e) => _vm.RejectCurrent();
    private void OnNext(object sender, RoutedEventArgs e) => _vm.Next();
    private void OnPrev(object sender, RoutedEventArgs e) => _vm.Previous();
    private void OnImport(object sender, RoutedEventArgs e) => _vm.ImportKept();
    private void OnFillLocate(object sender, RoutedEventArgs e) => _vm.TryFillLocateFromProject();

    private void OnExport(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "選擇匯出資料夾" };
        if (dlg.ShowDialog(this) == true)
            _vm.ExportKept(dlg.FolderName);
    }

    private void OnShowTrainHint(object sender, RoutedEventArgs e)
    {
        MessageBox.Show(this,
            "請先完成 venv 與模型下載，再於 PowerShell 執行（正式訓練前請確認）：\n\n" + _vm.TrainCommandHint(),
            "LoRA 訓練指令",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private static void BrowseFolder(Action<string> assign)
    {
        var dlg = new OpenFolderDialog();
        if (dlg.ShowDialog() == true)
            assign(dlg.FolderName);
    }
}
