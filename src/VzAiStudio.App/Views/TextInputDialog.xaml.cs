using System.Windows;

namespace VzAiStudio.App.Views;

/// <summary>
/// 單欄或雙欄文字輸入對話框，供命名、備註與版本說明使用。
/// </summary>
public partial class TextInputDialog : Window
{
    public TextInputDialog(string title, string hint, string initialValue = "", string? secondHint = null, string secondInitial = "")
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        HintText.Text = hint;
        ValueBox.Text = initialValue;
        ValueBox.SelectAll();

        if (!string.IsNullOrWhiteSpace(secondHint))
        {
            SecondPanel.Visibility = Visibility.Visible;
            SecondHintText.Text = secondHint;
            SecondBox.Text = secondInitial;
        }
    }

    public string Value => ValueBox.Text.Trim();
    public string SecondValue => SecondBox.Text.Trim();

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
