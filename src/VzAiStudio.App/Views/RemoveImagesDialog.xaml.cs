using System.Windows;

namespace VzAiStudio.App.Views;

/// <summary>
/// 從專案移除影像的確認對話框，明確區分只移清單與連同複製檔刪除。
/// </summary>
public partial class RemoveImagesDialog : Window
{
    public RemoveImagesDialog(int count)
    {
        InitializeComponent();
        TitleText.Text = $"即將從專案移除 {count} 張影像";
    }

    public bool DeleteProjectCopies => DeleteCopiesRadio.IsChecked == true;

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
