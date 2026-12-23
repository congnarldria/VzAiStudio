using System.Windows;
using System.Windows.Controls;
using VzAiStudio.Core.Flow;

namespace VzAiStudio.App.Views;

/// <summary>
/// 依分類與搜尋挑選流程節點。附屬能力可查看，但不能加入流程。
/// </summary>
public partial class ToolPickerDialog : Window
{
    private readonly List<ToolDescriptor> _all = ToolRegistry.All.ToList();
    private ToolCategory? _category;

    public ToolPickerDialog()
    {
        InitializeComponent();
        CategoryList.Items.Add("全部");
        foreach (ToolCategory category in Enum.GetValues<ToolCategory>())
            CategoryList.Items.Add(ToolRegistry.GetCategoryDisplayName(category));
        CategoryList.SelectedIndex = 0;
        RefreshItems();
    }

    public ToolDescriptor? SelectedTool { get; private set; }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => RefreshItems();

    private void OnCategoryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CategoryList.SelectedIndex <= 0)
            _category = null;
        else
            _category = (ToolCategory)(CategoryList.SelectedIndex - 1);
        RefreshItems();
    }

    private void OnItemChanged(object sender, SelectionChangedEventArgs e)
    {
        SelectedTool = (ItemList.SelectedItem as ToolPickItem)?.Descriptor;
        if (SelectedTool is null)
        {
            HintText.Text = "";
            OkButton.IsEnabled = false;
            return;
        }

        HintText.Text = $"{SelectedTool.Description}\n{SelectedTool.ShellStatusText}";
        OkButton.IsEnabled = SelectedTool.Role == ToolItemRole.FlowNode && !SelectedTool.IsSingletonInput;
        if (SelectedTool.Role == ToolItemRole.AttachedCapability)
            HintText.Text += "\n此項目不能作為獨立流程節點加入。";
        if (SelectedTool.IsSingletonInput)
            HintText.Text += "\n輸入節點已固定存在，不能再新增。";
    }

    private void OnItemDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (OkButton.IsEnabled)
            OnOkClick(sender, e);
    }

    private void RefreshItems()
    {
        var keyword = SearchBox.Text?.Trim() ?? "";
        ItemList.Items.Clear();
        foreach (var item in _all)
        {
            if (_category is not null && item.Category != _category)
                continue;
            if (!string.IsNullOrWhiteSpace(keyword) &&
                item.DisplayName.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0 &&
                item.TypeId.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0 &&
                item.Description.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0)
                continue;

            ItemList.Items.Add(new ToolPickItem(item));
        }
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        if (SelectedTool is null || SelectedTool.Role != ToolItemRole.FlowNode || SelectedTool.IsSingletonInput)
            return;
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private sealed class ToolPickItem
    {
        public ToolPickItem(ToolDescriptor descriptor) => Descriptor = descriptor;
        public ToolDescriptor Descriptor { get; }
        public override string ToString() =>
            $"{Descriptor.DisplayName}    [{Descriptor.CategoryDisplayName}／{Descriptor.VersionSourceDisplayName}]    {Descriptor.ShellStatusText}";
    }
}
