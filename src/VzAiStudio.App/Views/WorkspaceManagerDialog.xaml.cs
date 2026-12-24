using System.IO;
using System.Windows;
using VzAiStudio.Core.Models;

namespace VzAiStudio.App.Views;

/// <summary>
/// 工作區管理對話框：專案清單、全部打開、重新命名、另存、資訊與刪除。
/// 另外顯示固定預設專案目錄（執行檔旁 Projects），並提供「回到預設 Projects 目錄」。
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
    public event Action? RequestSwitchToDefaultDirectory;
    public event Action? RequestOpenDefaultDirectory;

    public WorkspaceManagerDialog()
    {
        InitializeComponent();
    }

    public void Bind(string workspaceName, string workspacePath, IEnumerable<WorkspaceProjectListItem> projects)
        => Bind(workspaceName, workspacePath, projects, null, false);

    /// <summary>繫結工作區資訊，並顯示預設專案目錄與是否已在預設目錄。</summary>
    public void Bind(string workspaceName, string workspacePath, IEnumerable<WorkspaceProjectListItem> projects,
        string? defaultDirectory, bool usedFallback)
    {
        bool isDefault = defaultDirectory is not null && PathsEqual(workspacePath, defaultDirectory);
        WorkspaceTitleText.Text = isDefault ? $"工作區：{workspaceName}（預設 Projects 目錄）" : $"工作區：{workspaceName}";
        WorkspacePathText.Text = workspacePath;
        ProjectList.ItemsSource = projects.Select(p => new ProjectRow { Item = p }).ToList();

        if (defaultDirectory is null)
        {
            DefaultDirectoryText.Text = "";
            SwitchToDefaultButton.IsEnabled = false;
            return;
        }

        var label = usedFallback ? "預設專案目錄（備援）" : "預設專案目錄";
        DefaultDirectoryText.Text = isDefault
            ? $"{label}：{defaultDirectory}（目前工作區即為此目錄）"
            : $"{label}：{defaultDirectory}";
        DefaultDirectoryText.ToolTip = DefaultDirectoryText.Text;
        SwitchToDefaultButton.IsEnabled = !isDefault;
    }

    private static bool PathsEqual(string a, string b)
    {
        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
                comparison);
        }
        catch
        {
            return false;
        }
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
    private void OnSwitchToDefaultClick(object sender, RoutedEventArgs e) => RequestSwitchToDefaultDirectory?.Invoke();
    private void OnOpenDefaultDirectoryClick(object sender, RoutedEventArgs e) => RequestOpenDefaultDirectory?.Invoke();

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
