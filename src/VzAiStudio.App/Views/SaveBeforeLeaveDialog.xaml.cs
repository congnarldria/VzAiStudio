using System.Windows;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>關閉主視窗、切換工程或回歡迎頁前，詢問是否保存尚未寫入的內容。</summary>
public partial class SaveBeforeLeaveDialog : Window
{
    public SaveBeforeLeaveDialog(string message, bool allSaved)
    {
        InitializeComponent();
        MessageText.Text = message;
        Choice = CloseSaveChoice.Cancel;
        if (allSaved)
        {
            // 全部都已自動儲存時，只需要「離開」與「取消」。
            DiscardButton.Visibility = Visibility.Collapsed;
            SaveButton.Content = "離開";
        }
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
