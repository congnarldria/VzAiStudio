using System.Windows;
using VzAiStudio.Core.Flow;

namespace VzAiStudio.App.Views;

/// <summary>
/// 刪除節點時選擇斷開下游或刪除子樹。
/// </summary>
public partial class DeleteNodeDialog : Window
{
    public DeleteNodeDialog(string nodeName)
    {
        InitializeComponent();
        MessageText.Text = $"即將刪除節點「{nodeName}」。請選擇如何處理下游。";
    }

    public FlowDeleteMode SelectedMode =>
        SubtreeOption.IsChecked == true ? FlowDeleteMode.DeleteSubtree : FlowDeleteMode.DisconnectDownstream;

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
