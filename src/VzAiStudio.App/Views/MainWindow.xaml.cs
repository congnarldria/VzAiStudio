using System.IO;
using System.Diagnostics;
using System.Windows;
using Microsoft.Win32;
using VzAiStudio.App.Services;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Models;

namespace VzAiStudio.App.Views;

/// <summary>
/// VzAiStudio 主視窗。第 1 階段畫布能力保留，並接上第 2 階段工程對話框。
/// </summary>
public partial class MainWindow : Window
{
    private const string LocalAidiDocsDir = @"C:\Program Files (x86)\AIDI-3.1.0-stable-20231208\documents\usage_doc\aidi_zh_TW";
    private const string LocalDevelopDocsDir = @"C:\Program Files (x86)\AIDI-3.1.0-stable-20231208\documents\develop_doc";
    private const string HandoverPlanPath = @"D:\VzAiStudio\BOT交接計劃.md";

    private readonly MainViewModel _vm;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;

        ImageCanvas.ZoomChanged += z => _vm.Zoom = z;
        ImageCanvas.CursorPixelChanged += (x, y, val) => _vm.UpdateCursorPixel(x, y, val);
        ImageCanvas.FilesDropped += files => _vm.AddImages(files, selectFirstNew: true);

        _vm.RequestFitToWindow += () => ImageCanvas.FitToWindow();
        _vm.RequestZoom100 += () => ImageCanvas.ZoomActualSize();
        _vm.RequestZoomIn += () => ImageCanvas.ZoomIn();
        _vm.RequestZoomOut += () => ImageCanvas.ZoomOut();

        _vm.RequestShowNotice += (title, msg) =>
        {
            var dlg = new NoticeDialog(title, msg, isError: false) { Owner = this };
            dlg.ShowDialog();
        };

        _vm.RequestShowError += (title, msg) =>
        {
            var dlg = new NoticeDialog(title, msg, isError: true) { Owner = this };
            dlg.ShowDialog();
        };

        _vm.RequestShowInfo += (title, body) =>
        {
            var dlg = new InfoDialog(title, body) { Owner = this };
            dlg.ShowDialog();
        };

        _vm.RequestConfirm += (title, message, requiredName) =>
        {
            var dlg = new ConfirmDialog(title, message, requiredName) { Owner = this };
            return dlg.ShowDialog() == true;
        };

        _vm.RequestTextInput += (title, hint, initial, secondHint, secondInitial) =>
        {
            var dlg = new TextInputDialog(title, hint, initial, secondHint, secondInitial) { Owner = this };
            bool ok = dlg.ShowDialog() == true;
            return (ok, dlg.Value, dlg.SecondValue);
        };

        _vm.RequestRollbackNotice += message =>
        {
            var dlg = new RollbackNoticeDialog(message) { Owner = this };
            dlg.ShowDialog();
            if (dlg.RequestReopen)
                _vm.ReopenProject();
        };

        _vm.RequestOpenSingleImageDialog += OnOpenSingleImage;
        _vm.RequestImportMultipleImagesDialog += OnImportMultipleImages;
        _vm.RequestImportFolderDialog += OnImportFolder;
        _vm.RequestCreateWorkspace += OnCreateWorkspace;
        _vm.RequestLoadWorkspace += OnLoadWorkspace;
        _vm.RequestOpenProjectFolder += OnOpenProjectFolder;
        _vm.RequestWorkspaceManager += OnWorkspaceManager;
        _vm.RequestRecentProjects += OnRecentProjects;
        _vm.RequestManageVersionsDialog += OnManageVersions;
        _vm.RequestOpenAboutDialog += () =>
        {
            var dlg = new AboutDialog { Owner = this };
            dlg.ShowDialog();
        };
        _vm.RequestOpenReferenceLinksDialog += () =>
        {
            var dlg = new ReferenceLinksDialog { Owner = this };
            dlg.ShowDialog();
        };
        _vm.RequestExitApp += Close;

        DragOver += OnWindowDragOver;
        Drop += OnWindowDrop;
    }

    private void OnOpenSingleImage()
    {
        var dlg = new OpenFileDialog
        {
            Title = _vm.HasOpenProject ? "匯入單張影像到專案" : "開啟影像（單張）",
            Filter = ImageLoaderService.OpenFileDialogFilter,
            Multiselect = false
        };
        if (dlg.ShowDialog(this) == true)
            _vm.AddImages(new[] { dlg.FileName }, selectFirstNew: true);
    }

    private void OnImportMultipleImages()
    {
        var dlg = new OpenFileDialog
        {
            Title = _vm.HasOpenProject ? "匯入多張影像到專案" : "匯入多張影像到圖庫",
            Filter = ImageLoaderService.OpenFileDialogFilter,
            Multiselect = true
        };
        if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
            _vm.AddImages(dlg.FileNames, selectFirstNew: true);
    }

    private void OnImportFolder()
    {
        var dlg = new OpenFolderDialog
        {
            Title = _vm.HasOpenProject ? "匯入資料夾影像到專案" : "選擇包含影像的資料夾"
        };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            _vm.AddImages(new[] { dlg.FolderName }, selectFirstNew: true);
    }

    private void OnCreateWorkspace()
    {
        var folderDlg = new OpenFolderDialog { Title = "選擇要建立工作區的資料夾" };
        if (folderDlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(folderDlg.FolderName))
            return;

        var nameDlg = new TextInputDialog("建立工作區", "請輸入工作區名稱：", Path.GetFileName(folderDlg.FolderName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
        {
            Owner = this
        };
        if (nameDlg.ShowDialog() == true)
            _vm.CreateWorkspaceAt(folderDlg.FolderName, nameDlg.Value);
    }

    private void OnLoadWorkspace()
    {
        var dlg = new OpenFolderDialog { Title = "選擇要載入的工作區資料夾" };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            _vm.LoadWorkspaceFrom(dlg.FolderName);
    }

    private void OnOpenProjectFolder()
    {
        var dlg = new OpenFolderDialog { Title = "選擇要打開的專案資料夾" };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            _vm.OpenProjectFrom(dlg.FolderName);
    }

    private void OnWorkspaceManager()
    {
        if (!_vm.HasWorkspace)
        {
            var notice = new NoticeDialog("工作區管理", "請先建立或載入工作區。", isError: true) { Owner = this };
            notice.ShowDialog();
            return;
        }

        var dlg = new WorkspaceManagerDialog { Owner = this };
        void Refresh()
        {
            dlg.Bind(_vm.Session.Workspace!.Name, _vm.Session.WorkspaceRoot!, _vm.ListWorkspaceProjects());
        }

        dlg.RequestCreateProject += () =>
        {
            var input = new TextInputDialog("新建專案", "請輸入專案名稱：", "", "備註（可空白）：", "") { Owner = dlg };
            if (input.ShowDialog() != true) return;
            try
            {
                _vm.Session.CreateProject(input.Value, input.SecondValue);
                _vm.OpenProjectFrom(_vm.Session.ActiveProject!.RootPath);
                Refresh();
            }
            catch (Exception ex)
            {
                new NoticeDialog("新建專案", ex.Message, isError: true) { Owner = dlg }.ShowDialog();
            }
        };
        dlg.RequestOpenProject += item =>
        {
            if (item.IsMissing || item.DescriptorCorrupt)
            {
                new NoticeDialog("打開專案", item.Error ?? "此專案目前無法打開。", isError: true) { Owner = dlg }.ShowDialog();
                return;
            }

            _vm.OpenProjectFrom(item.FullPath);
            Refresh();
        };
        dlg.RequestOpenAll += () =>
        {
            _vm.OpenAllProjects();
            Refresh();
        };
        dlg.RequestRefresh += Refresh;
        dlg.RequestRename += () =>
        {
            _vm.RenameWorkspaceInteractive();
            Refresh();
        };
        dlg.RequestSaveAs += () =>
        {
            var parentDlg = new OpenFolderDialog { Title = "選擇另存工作區的父資料夾" };
            if (parentDlg.ShowDialog(dlg) != true) return;
            var nameDlg = new TextInputDialog("另存工作區", "請輸入新工作區名稱：", _vm.Session.Workspace!.Name + " 複本") { Owner = dlg };
            if (nameDlg.ShowDialog() == true)
                _vm.SaveWorkspaceAsInteractive(parentDlg.FolderName, nameDlg.Value);
        };
        dlg.RequestInfo += () => _vm.ShowWorkspaceInfo();
        dlg.RequestDelete += () =>
        {
            _vm.DeleteWorkspaceInteractive();
            if (!_vm.HasWorkspace)
                dlg.Close();
            else
                Refresh();
        };

        Refresh();
        dlg.ShowDialog();
    }

    private void OnRecentProjects()
    {
        var items = _vm.ListRecentProjects();
        if (items.Count == 0)
        {
            new NoticeDialog("最近開啟專案", "目前沒有最近開啟的專案。", isError: false) { Owner = this }.ShowDialog();
            return;
        }

        var dlg = new RecentProjectsDialog(items) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.SelectedEntry is RecentProjectEntry entry)
            _vm.OpenProjectFrom(entry.Path);
    }

    private void OnManageVersions()
    {
        if (!_vm.HasOpenProject)
        {
            new NoticeDialog("管理已有版本", "目前沒有開啟中的專案。", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        var dlg = new VersionManagerDialog(_vm.ListVersions()) { Owner = this };
        dlg.RequestRollback += version =>
        {
            _vm.RollbackToVersion(version.Id);
            dlg.Close();
        };
        dlg.RequestEdit += version =>
        {
            _vm.EditVersion(version);
            dlg.Bind(_vm.ListVersions());
        };
        dlg.RequestDelete += version =>
        {
            _vm.DeleteVersion(version);
            dlg.Bind(_vm.ListVersions());
        };
        dlg.ShowDialog();
    }

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnWindowDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Length > 0)
        {
            _vm.AddImages(files, selectFirstNew: true);
            e.Handled = true;
        }
    }

    private void OnOpenLocalAidiDocsClick(object sender, RoutedEventArgs e)
    {
        OpenLocalPath(LocalAidiDocsDir, "本機 AIDI 3.1.0 說明資料夾");
    }

    private void OnOpenLocalDevelopDocsClick(object sender, RoutedEventArgs e)
    {
        OpenLocalPath(LocalDevelopDocsDir, "本機開發文件資料夾");
    }

    private void OnOpenHandoverPlanClick(object sender, RoutedEventArgs e)
    {
        OpenLocalPath(HandoverPlanPath, "交接計劃 (BOT交接計劃.md)");
    }

    private void OpenLocalPath(string path, string label)
    {
        if (!Directory.Exists(path) && !File.Exists(path))
        {
            var dlg = new NoticeDialog(label, $"找不到本機路徑：\n{path}", isError: true) { Owner = this };
            dlg.ShowDialog();
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            var dlg = new NoticeDialog(label, $"開啟本機路徑失敗：\n{path}\n\n{ex.Message}", isError: true) { Owner = this };
            dlg.ShowDialog();
        }
    }
}
