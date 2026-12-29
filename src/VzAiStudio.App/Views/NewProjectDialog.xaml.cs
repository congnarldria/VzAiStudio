using System.Windows;
using VzAiStudio.Core.Templates;

namespace VzAiStudio.App.Views;

/// <summary>新建專案對話框：名稱、備註，以及可選的流程模板。</summary>
public partial class NewProjectDialog : Window
{
    public NewProjectDialog(string hint, IReadOnlyList<FlowTemplateListItem> templates)
    {
        InitializeComponent();
        HintText.Text = hint;
        var items = new List<TemplateChoice>
        {
            new() { Id = "", Display = "空白工程（只有輸入節點）" }
        };
        foreach (var item in templates)
            items.Add(new TemplateChoice { Id = item.Id, Display = item.KindText + "｜" + item.Name });
        TemplateCombo.ItemsSource = items;
        TemplateCombo.DisplayMemberPath = nameof(TemplateChoice.Display);
        TemplateCombo.SelectedIndex = 0;
        NameBox.Focus();
    }

    public string ProjectName => NameBox.Text.Trim();
    public string Notes => NotesBox.Text.Trim();
    public string? TemplateId => (TemplateCombo.SelectedItem as TemplateChoice)?.Id is { Length: > 0 } id ? id : null;

    public static NewProjectDialogResult? Prompt(Window owner, string hint, IReadOnlyList<FlowTemplateListItem> templates)
    {
        var dlg = new NewProjectDialog(hint, templates) { Owner = owner };
        if (dlg.ShowDialog() != true)
            return null;
        return new NewProjectDialogResult(dlg.ProjectName, dlg.Notes, dlg.TemplateId);
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(NameBox.Text))
        {
            MessageBox.Show(this, "專案名稱不可為空白。", "新建專案", MessageBoxButton.OK, MessageBoxImage.Information);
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

    private sealed class TemplateChoice
    {
        public string Id { get; init; } = "";
        public string Display { get; init; } = "";
    }
}

/// <summary>新建專案對話框結果。</summary>
public sealed record NewProjectDialogResult(string Name, string Notes, string? TemplateId);
