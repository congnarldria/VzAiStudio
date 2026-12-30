using System.Text;
using System.Windows;
using VzAiStudio.Core.Templates;

namespace VzAiStudio.App.Views;

/// <summary>類別衝突時讓使用者確認對應表，或保留既有類別。</summary>
public partial class TemplateClassConflictDialog : Window
{
    public TemplateClassConflictDialog(IReadOnlyList<FlowTemplateClassConflict> conflicts)
    {
        InitializeComponent();
        Conflicts = conflicts;
        MappingBox.Text = BuildText(conflicts);
        Choice = TemplateClassConflictChoice.Cancel;
    }

    public IReadOnlyList<FlowTemplateClassConflict> Conflicts { get; }
    public TemplateClassConflictChoice Choice { get; private set; }

    private void OnKeepClick(object sender, RoutedEventArgs e)
    {
        Choice = TemplateClassConflictChoice.KeepExistingAndAddMissing;
        DialogResult = true;
    }

    private void OnMappingClick(object sender, RoutedEventArgs e)
    {
        Choice = TemplateClassConflictChoice.ApplySuggestedMapping;
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        Choice = TemplateClassConflictChoice.Cancel;
        DialogResult = false;
    }

    private static string BuildText(IReadOnlyList<FlowTemplateClassConflict> conflicts)
    {
        var sb = new StringBuilder();
        foreach (var conflict in conflicts)
        {
            sb.AppendLine(conflict.NodeDisplayName + "（" + conflict.TypeId + "）");
            sb.AppendLine("既有類別：" + string.Join("、", conflict.ExistingClasses));
            sb.AppendLine("模板類別：" + string.Join("、", conflict.TemplateClasses));
            sb.AppendLine("建議對應：");
            foreach (var row in conflict.SuggestedMapping)
                sb.AppendLine("  " + row.OldId + " " + row.OldName + " → " + row.NewId + " " + row.NewName);
            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }
}

/// <summary>類別衝突對話框的選擇。</summary>
public enum TemplateClassConflictChoice
{
    KeepExistingAndAddMissing,
    ApplySuggestedMapping,
    Cancel
}
