using System.Windows;

namespace VzAiStudio.App.Views;

/// <summary>
/// 深色確認對話框。刪除類操作可要求輸入名稱做二次確認。
/// </summary>
public partial class ConfirmDialog : Window
{
    private readonly string? _requiredName;

    public ConfirmDialog(string title, string message, string? requiredName = null, bool defaultCancel = false)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        _requiredName = requiredName;
        DefaultCancel = defaultCancel;

        if (!string.IsNullOrWhiteSpace(requiredName))
        {
            ConfirmNamePanel.Visibility = Visibility.Visible;
            ConfirmHintText.Text = $"請輸入「{requiredName}」以確認此操作：";
        }

        if (defaultCancel)
        {
            OkButton.IsDefault = false;
            CancelButton.IsDefault = true;
        }
    }

    public bool DefaultCancel { get; }

    public System.Windows.Controls.Button CancelButtonControl => CancelButton;

    public string TypedName => ConfirmNameBox.Text.Trim();

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_requiredName) &&
            !string.Equals(TypedName, _requiredName, StringComparison.Ordinal))
        {
            MessageBox.Show(this, "輸入的名稱不符，已取消操作。", "確認失敗", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
