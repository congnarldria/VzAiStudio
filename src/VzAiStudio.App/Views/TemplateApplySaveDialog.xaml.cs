using System.Windows;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>套用或切換模板前，詢問未存檔標註要儲存、不儲存或取消。</summary>
public partial class TemplateApplySaveDialog : Window
{
    public TemplateApplySaveDialog(string message)
    {
        InitializeComponent();
        MessageText.Text = message;
        Choice = CloseSaveChoice.Cancel;
    }

    public CloseSaveChoice Choice { get; private set; }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        Choice = CloseSaveChoice.SaveAndLeave;
        DialogResult = true;
    }

    private void OnDiscardClick(object sender, RoutedEventArgs e)
    {
        Choice = CloseSaveChoice.LeaveWithoutSaving;
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        Choice = CloseSaveChoice.Cancel;
        DialogResult = false;
    }
}
