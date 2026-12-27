using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>第 9 階段定位／裝配檢查標注工作視窗。</summary>
public partial class LocationWindow : Window
{
    private readonly LocationViewModel _vm;

    public LocationWindow(StudioSession session, string nodeId, bool assembly = false)
    {
        InitializeComponent();
        _vm = new LocationViewModel(session, nodeId, assembly);
        DataContext = _vm;
        _vm.RequestRefresh += RefreshCanvas;
        _vm.RequestFit += () => Canvas.FitToWindow();
        _vm.RequestClose += Close;
        _vm.RequestNotice += (title, message) => new NoticeDialog(title, message, isError: false) { Owner = this }.ShowDialog();
        _vm.RequestOpenTraining += () => new LocationTrainingWindow(session, nodeId, assembly) { Owner = this }.ShowDialog();
        _vm.RequestText += title =>
        {
            var dlg = new TextInputDialog(title, "請輸入名稱", "節點模板") { Owner = this };
            return dlg.ShowDialog() == true ? dlg.Value : null;
        };
        Canvas.DocumentEdited += () => _vm.NotifyCanvasEdited();
        Canvas.StatusHint += hint => _vm.StatusText = hint;
        Loaded += (_, _) => RefreshCanvas();
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private void RefreshCanvas()
    {
        Canvas.Tool = _vm.CurrentTool;
        Canvas.IgnoreOpacity = _vm.IgnoreOpacity;
        Canvas.Bind(_vm.Editor, _vm.CurrentBitmap);
    }

    private void OnLabelDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox { SelectedItem: LocationLabelItem item })
            _vm.ToggleVisibleCommand.Execute(item);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.C)
        {
            _vm.CopyCommand.Execute(null);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.V)
        {
            _vm.PasteCommand.Execute(null);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Z)
        {
            _vm.UndoCommand.Execute(null);
            e.Handled = true;
        }
    }
}
