using System.Windows;
using VzAiStudio.Core.Models;

namespace VzAiStudio.App.Views;

/// <summary>
/// 工作區管理對話框：專案清單、全部打開、重新命名、另存、資訊與刪除。
/// </summary>
public partial class WorkspaceManagerDialog : Window
{
    public sealed class ProjectRow
    {
        public required WorkspaceProjectListItem Item { get; init; }
        public string DisplayText =>
            Item.IsMissing ? $"{Item.DisplayName}  （失聯）  {Item.RelativePath}"
            : Item.DescriptorCorrupt ? $"{Item.DisplayName}  （描述檔損毀）  {Item.RelativePath}"
            : $"{Item.DisplayName}    {Item.RelativePath}";
    }

    public event Action? RequestCreateProject;
    public event Action<WorkspaceProjectListItem>? RequestOpenProject;
    public event Action? RequestOpenAll;
    public event Action? RequestRefresh;
    public event Action? RequestRename;
    public event Action? RequestSaveAs;
    public event Action? RequestInfo;
    public event Action? RequestDelete;

    public WorkspaceManagerDialog()
    {
        InitializeComponent();
    }

    public void Bind(string workspaceName, string workspacePath, IEnumerable<WorkspaceProjectListItem> projects)
    {
        WorkspaceTitleText.Text = $"工作區：{workspaceName}";
        WorkspacePathText.Text = workspacePath;
        ProjectList.ItemsSource = projects.Select(p => new ProjectRow { Item = p }).ToList();
    }

    private WorkspaceProjectListItem? SelectedItem =>
        (ProjectList.SelectedItem as ProjectRow)?.Item;

    private void OnCreateProjectClick(object sender, RoutedEventArgs e) => RequestCreateProject?.Invoke();
    private void OnOpenAllClick(object sender, RoutedEventArgs e) => RequestOpenAll?.Invoke();
    private void OnRefreshClick(object sender, RoutedEventArgs e) => RequestRefresh?.Invoke();
    private void OnRenameClick(object sender, RoutedEventArgs e) => RequestRename?.Invoke();
    private void OnSaveAsClick(object sender, RoutedEventArgs e) => RequestSaveAs?.Invoke();
    private void OnInfoClick(object sender, RoutedEventArgs e) => RequestInfo?.Invoke();
    private void OnDeleteClick(object sender, RoutedEventArgs e) => RequestDelete?.Invoke();

    private void OnOpenSelectedClick(object sender, RoutedEventArgs e)
    {
        if (SelectedItem is null)
        {
            MessageBox.Show(this, "請先選取要打開的專案。", "工作區管理", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        RequestOpenProject?.Invoke(SelectedItem);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
