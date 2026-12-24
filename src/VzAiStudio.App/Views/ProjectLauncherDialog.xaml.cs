using System.IO;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Format;

namespace VzAiStudio.App.Views;

/// <summary>
/// 工程入口對話框：集中提供新建專案、打開專案資料夾、建立／載入工作區、
/// 工作區專案清單與最近開啟專案清單。
/// requireProject 為 true 時為強制模式：尚未開啟任何工程前不可返回主畫面，
/// 關閉此視窗或按「結束程式」會要求結束整個程式。
/// </summary>
public partial class ProjectLauncherDialog : Window
{
    private readonly MainViewModel _vm;
    private readonly bool _requireProject;

    /// <summary>使用者在強制模式下選擇結束程式（或直接關閉視窗）。</summary>
    public bool ExitRequested { get; private set; }

    /// <summary>使用者要求開啟「工作區管理」（由主視窗在本對話框關閉後接手顯示）。</summary>
    public bool ManageWorkspaceRequested { get; private set; }

    /// <summary>工作區專案清單的顯示列。</summary>
    public sealed class WorkspaceProjectRow
    {
        public required WorkspaceProjectListItem Item { get; init; }
        public string DisplayText =>
            Item.IsMissing ? $"{Item.DisplayName}  （失聯）  {Item.RelativePath}"
            : Item.DescriptorCorrupt ? $"{Item.DisplayName}  （描述檔損毀）  {Item.RelativePath}"
            : $"{Item.DisplayName}    {Item.RelativePath}";
    }

    /// <summary>最近開啟專案清單的顯示列。</summary>
    public sealed class RecentRow
    {
        public required RecentProjectEntry Entry { get; init; }
        public string DisplayText =>
            $"{Entry.Name}    {Entry.LastOpenedUtc.ToLocalTime():yyyy-MM-dd HH:mm}    {Entry.Path}";
    }

    public ProjectLauncherDialog(MainViewModel vm, bool requireProject)
    {
        InitializeComponent();
        _vm = vm;
        _requireProject = requireProject;

        if (_requireProject)
        {
            Title = "工程入口 — 請先開啟工程";
            HeaderText.Text = "請先開啟工程";
            SubHeaderText.Text = "目前沒有開啟任何工程。請新建專案、打開既有專案，或從下方清單選擇；若要離開，請按「結束程式」。";
            ReturnButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            Title = "工程入口 — 切換／開啟工程";
            HeaderText.Text = "切換／開啟工程";
            SubHeaderText.Text = "可開啟其他工程、新建專案、載入其他工作區，或按「返回主畫面」繼續目前的工程。";
        }

        RefreshLists();
    }

    /// <summary>重新整理工作區狀態、工作區專案清單與最近開啟清單。</summary>
    private void RefreshLists()
    {
        if (_vm.HasWorkspace)
        {
            var root = _vm.Session.WorkspaceRoot!;
            WorkspaceStateText.Text = $"目前工作區：{_vm.Session.Workspace!.Name}（{root}）";
            WorkspaceListTitle.Text = $"工作區專案：{_vm.Session.Workspace!.Name}";
            ManageWorkspaceButton.IsEnabled = true;

            var rows = _vm.ListWorkspaceProjects().Select(p => new WorkspaceProjectRow { Item = p }).ToList();
            WorkspaceProjectList.ItemsSource = rows;
            WorkspaceEmptyHint.Text = "此工作區目前沒有專案。請按左側「新建專案」。";
            WorkspaceEmptyHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            WorkspaceStateText.Text = "目前工作區：尚未載入（可直接「打開專案資料夾...」，或先建立／載入工作區）";
            WorkspaceListTitle.Text = "工作區專案";
            ManageWorkspaceButton.IsEnabled = false;
            WorkspaceProjectList.ItemsSource = null;
            WorkspaceEmptyHint.Text = "尚未載入工作區。請按左側「建立工作區...」或「載入工作區...」；直接按「新建專案」也會引導你建立工作區。";
            WorkspaceEmptyHint.Visibility = Visibility.Visible;
        }

        var recent = _vm.ListRecentProjects().Select(e => new RecentRow { Entry = e }).ToList();
        RecentList.ItemsSource = recent;
        RecentEmptyHint.Visibility = recent.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowMessage(string message, bool isError)
    {
        MessageText.Text = message;
        MessageText.Foreground = (System.Windows.Media.Brush)FindResource(isError ? "StatusNgBrush" : "TextSecondaryBrush");
    }

    /// <summary>若已成功開啟工程就關閉入口，回到主畫面。</summary>
    private bool CloseIfProjectOpened(string? error, string actionName)
    {
        if (error is not null)
        {
            ShowMessage($"{actionName}失敗：{error}", isError: true);
            RefreshLists();
            return false;
        }

        if (_vm.HasOpenProject)
        {
            DialogResult = true;
            Close();
            return true;
        }

        RefreshLists();
        return false;
    }

    private void OnNewProjectClick(object sender, RoutedEventArgs e)
    {
        if (!_vm.HasWorkspace)
        {
            // 尚未載入工作區：先引導選擇資料夾，建立或載入工作區後再繼續新建專案。
            var folderDlg = new OpenFolderDialog
            {
                Title = "新建專案需要工作區：請選擇要建立工作區的資料夾（若該資料夾已是工作區會直接載入）"
            };
            if (folderDlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(folderDlg.FolderName))
            {
                ShowMessage("已取消新建專案：尚未選擇工作區資料夾。", isError: false);
                return;
            }

            var folder = folderDlg.FolderName;
            string? error;
            if (File.Exists(Path.Combine(folder, StudioFormat.WorkspaceDescriptorFileName)))
            {
                error = _vm.TryLoadWorkspace(folder);
                if (error is null)
                    ShowMessage($"已載入既有工作區：{_vm.Session.Workspace!.Name}", isError: false);
            }
            else
            {
                var defaultName = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                var nameDlg = new TextInputDialog("建立工作區", $"新建專案會放在工作區內。請輸入要在下列資料夾建立的工作區名稱：\n{folder}", defaultName)
                {
                    Owner = this
                };
                if (nameDlg.ShowDialog() != true)
                {
                    ShowMessage("已取消新建專案：尚未建立工作區。", isError: false);
                    return;
                }

                error = _vm.TryCreateWorkspace(folder, nameDlg.Value);
                if (error is null)
                    ShowMessage($"已建立工作區：{_vm.Session.Workspace!.Name}", isError: false);
            }

            RefreshLists();
            if (error is not null)
            {
                ShowMessage($"準備工作區失敗：{error}", isError: true);
                return;
            }
        }

        var input = new TextInputDialog("新建專案", $"請輸入專案名稱（將建立在工作區「{_vm.Session.Workspace?.Name}」內）：", "", "備註（可空白）：", "")
        {
            Owner = this
        };
        if (input.ShowDialog() != true)
        {
            ShowMessage("已取消新建專案。", isError: false);
            return;
        }

        CloseIfProjectOpened(_vm.TryCreateProject(input.Value, input.SecondValue), "新建專案");
    }

    private void OnOpenProjectFolderClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "選擇要打開的專案資料夾" };
        if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FolderName))
            return;

        CloseIfProjectOpened(_vm.TryOpenProject(dlg.FolderName), "打開專案");
    }

    private void OnCreateWorkspaceClick(object sender, RoutedEventArgs e)
    {
        var folderDlg = new OpenFolderDialog { Title = "選擇要建立工作區的資料夾" };
        if (folderDlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(folderDlg.FolderName))
            return;

        var folder = folderDlg.FolderName;
        var defaultName = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var nameDlg = new TextInputDialog("建立工作區", "請輸入工作區名稱：", defaultName) { Owner = this };
        if (nameDlg.ShowDialog() != true)
            return;

        var error = _vm.TryCreateWorkspace(folder, nameDlg.Value);
        RefreshLists();
        ShowMessage(error is null
            ? $"已建立工作區：{_vm.Session.Workspace!.Name}。接著可按「新建專案」，或從工作區專案清單打開。"
            : $"建立工作區失敗：{error}", error is not null);
    }

    private void OnLoadWorkspaceClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "選擇要載入的工作區資料夾" };
        if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FolderName))
            return;

        var error = _vm.TryLoadWorkspace(dlg.FolderName);
        RefreshLists();
        ShowMessage(error is null
            ? $"已載入工作區：{_vm.Session.Workspace!.Name}。請從工作區專案清單選擇要打開的專案，或按「新建專案」。"
            : $"載入工作區失敗：{error}", error is not null);
    }

    private void OnManageWorkspaceClick(object sender, RoutedEventArgs e)
    {
        if (!_vm.HasWorkspace)
            return;

        // 先關閉本對話框，再由主視窗開啟既有的工作區管理，避免多層強制對話框互相卡住。
        ManageWorkspaceRequested = true;
        DialogResult = false;
        Close();
    }

    private void OpenWorkspaceItem(WorkspaceProjectListItem item)
    {
        if (item.IsMissing || item.DescriptorCorrupt)
        {
            ShowMessage($"無法打開「{item.DisplayName}」：{item.Error ?? (item.IsMissing ? "專案資料夾失聯。" : "專案描述檔損毀。")}", isError: true);
            return;
        }

        CloseIfProjectOpened(_vm.TryOpenProject(item.FullPath), "打開專案");
    }

    private void OnOpenWorkspaceSelectedClick(object sender, RoutedEventArgs e)
    {
        if (WorkspaceProjectList.SelectedItem is not WorkspaceProjectRow row)
        {
            ShowMessage(_vm.HasWorkspace ? "請先在工作區專案清單選取要打開的專案。" : "尚未載入工作區。", isError: true);
            return;
        }

        OpenWorkspaceItem(row.Item);
    }

    private void OnWorkspaceProjectDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (WorkspaceProjectList.SelectedItem is WorkspaceProjectRow row)
            OpenWorkspaceItem(row.Item);
    }

    private void OnOpenAllClick(object sender, RoutedEventArgs e)
    {
        if (!_vm.HasWorkspace)
        {
            ShowMessage("尚未載入工作區，無法全部打開。", isError: true);
            return;
        }

        CloseIfProjectOpened(_vm.TryOpenAllProjects(), "全部打開");
    }

    private void OpenRecent(RecentProjectEntry entry) =>
        CloseIfProjectOpened(_vm.TryOpenProject(entry.Path), "打開最近專案");

    private void OnOpenRecentSelectedClick(object sender, RoutedEventArgs e)
    {
        if (RecentList.SelectedItem is not RecentRow row)
        {
            ShowMessage("請先在最近開啟專案清單選取要打開的專案。", isError: true);
            return;
        }

        OpenRecent(row.Entry);
    }

    private void OnRecentDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RecentList.SelectedItem is RecentRow row)
            OpenRecent(row.Entry);
    }

    private void OnReturnClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnExitClick(object sender, RoutedEventArgs e)
    {
        ExitRequested = true;
        Close();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // 強制模式下，若仍沒有開啟工程就關閉（X、Alt+F4 或結束程式），視為要求結束程式。
        if (_requireProject && !_vm.HasOpenProject && !ManageWorkspaceRequested)
            ExitRequested = true;
        base.OnClosing(e);
    }
}
