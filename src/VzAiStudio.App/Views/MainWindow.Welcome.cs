using System.IO;
using System.Windows;
using Microsoft.Win32;
using VzAiStudio.App.ViewModels;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Tooling;
using VzAiStudio.Sdk;

namespace VzAiStudio.App.Views;

/// <summary>
/// 主視窗的歡迎首頁整合：接上歡迎首頁各按鈕的真實功能。
/// 啟動時沒有開啟工程就直接在主視窗內容區顯示歡迎首頁（不再彈出模態入口視窗）。
/// </summary>
public partial class MainWindow
{
    private void WireWelcomeHome()
    {
        WelcomeHome.RequestWorkspaceManager += OnWelcomeWorkspaceManager;
        WelcomeHome.RequestNewProject += OnWelcomeNewProject;
        WelcomeHome.RequestOpenWorkspaceOrProject += OnWelcomeOpenWorkspaceOrProject;
        WelcomeHome.RequestOpenProject += OnOpenProjectFolder;
        WelcomeHome.RequestReturnWorkspace += () => _vm.ReturnToWorkspace();
        WelcomeHome.RequestOpenRecentProject += path => _vm.OpenProjectFrom(path);
        WelcomeHome.RequestRevealRecentProject += path => RevealPathInExplorer(path);
        WelcomeHome.RequestRemoveRecentProject += path => _vm.RemoveRecentProject(path);
        WelcomeHome.RequestCreateSyntheticSample += OnWelcomeCreateSyntheticSample;
        WelcomeHome.RequestOpenSamplesFolder += () =>
        {
            var dir = FindDocsOrSamples("samples", isDirectory: true);
            if (dir is null)
                new NoticeDialog("範例工程", "本機找不到 samples 資料夾。", isError: true) { Owner = this }.ShowDialog();
            else
                OpenLocalPath(dir, "samples 資料夾");
        };
        WelcomeHome.RequestShortcuts += () => new ShortcutsDialog { Owner = this }.ShowDialog();
        WelcomeHome.RequestVersionInfo += () => new AboutDialog { Owner = this }.ShowDialog();
        WelcomeHome.RequestUserGuide += OnWelcomeUserGuide;
        WelcomeHome.RequestDeveloperDocs += () => OpenWelcomeDoc("SECONDARY_DEVELOPMENT.md", "開發文件");
        WelcomeHome.RequestPreferences += () => new PreferencesDialog(_vm.Session) { Owner = this }.ShowDialog();
        WelcomeHome.RequestOpenDefaultProjectDirectory += OnOpenDefaultProjectDirectory;

        _vm.WelcomeHomeShown += RefreshWelcomeHome;
        Loaded += (_, _) => RefreshWelcomeHome();
    }

    /// <summary>重新整理歡迎首頁：最近開啟卡片、返回工作區按鈕與範例工程說明。</summary>
    private void RefreshWelcomeHome()
    {
        if (!_vm.ShowWelcomeHomeVisible)
            return;

        WelcomeHome.SetReturnWorkspaceVisible(_vm.HasOpenProject);
        WelcomeHome.SetDefaultProjectDirectory(_vm.DefaultProjectDirectory, _vm.DefaultProjectDirectoryWarning);
        var samples = FindDocsOrSamples("samples", isDirectory: true);
        WelcomeHome.SetSamplesInfo(
            "VzAiStudio 目前沒有預先安裝的範例工程資料夾。下方「建立合成示範專案」會使用內建的 SDK 合成示範產生器，" +
            "建立一個含 OK／NG 合成影像、斑點分析與綜合判定流程的真實專案並直接開啟，可用來熟悉流程與判定操作。",
            samples);
        _ = WelcomeHome.RefreshRecentAsync(_vm);
    }

    /// <summary>尋找 repo 或輸出目錄旁的 docs 檔案或 samples 資料夾。</summary>
    private static string? FindDocsOrSamples(string relative, bool isDirectory)
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, relative),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", relative)),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", relative)),
            Path.Combine(@"D:\VzAiStudio", relative)
        };
        foreach (var c in candidates)
        {
            if (isDirectory ? Directory.Exists(c) : File.Exists(c))
                return c;
        }
        return null;
    }

    private void OpenWelcomeDoc(string fileName, string label)
    {
        var path = FindDocsOrSamples(Path.Combine("docs", fileName), isDirectory: false);
        if (path is null)
        {
            new NoticeDialog(label, $"找不到文件：docs\\{fileName}", isError: true) { Owner = this }.ShowDialog();
            return;
        }
        OpenLocalPath(path, label);
    }

    private void OnWelcomeUserGuide()
    {
        var guide = FindDocsOrSamples(Path.Combine("docs", "CPU_ONLY_GUIDE.md"), isDirectory: false);
        if (guide is not null)
        {
            OpenLocalPath(guide, "使用手冊（CPU_ONLY_GUIDE.md）");
            return;
        }
        var help = FindDocsOrSamples(Path.Combine("docs", "help", "index.html"), isDirectory: false);
        if (help is not null)
        {
            OpenLocalPath(help, "使用手冊（本機說明頁）");
            return;
        }
        new NoticeDialog("使用手冊", "找不到 docs\\CPU_ONLY_GUIDE.md 或 docs\\help\\index.html。", isError: true) { Owner = this }.ShowDialog();
    }

    /// <summary>用檔案總管開啟預設專案目錄（執行檔旁 Projects）。</summary>
    private void OnOpenDefaultProjectDirectory()
    {
        var dir = _vm.DefaultProjectDirectory;
        try { Directory.CreateDirectory(dir); } catch { /* 建立失敗時由下方開啟動作如實提示 */ }
        RevealPathInExplorer(dir);
    }

    /// <summary>
    /// 確保已載入工作區。尚未載入時自動使用預設專案目錄（執行檔旁 Projects），不再跳出「請先選擇工作區資料夾」。
    /// 成功回傳 true。
    /// </summary>
    private bool EnsureWorkspaceInteractive(string purpose)
    {
        if (_vm.HasWorkspace)
            return true;
        if (_vm.EnsureWorkspaceOrDefault())
            return true;

        // 預設專案目錄無法使用時，才退回手動選擇工作區資料夾。

        var folderDlg = new OpenFolderDialog
        {
            Title = $"{purpose}需要工作區：請選擇工作區資料夾（已是工作區會直接載入，否則會在此建立新工作區）"
        };
        if (folderDlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(folderDlg.FolderName))
            return false;

        var folder = folderDlg.FolderName;
        string? error;
        if (File.Exists(Path.Combine(folder, StudioFormat.WorkspaceDescriptorFileName)))
        {
            error = _vm.TryLoadWorkspace(folder);
        }
        else
        {
            var defaultName = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var nameDlg = new TextInputDialog("建立工作區", $"請輸入要在下列資料夾建立的工作區名稱：\n{folder}", defaultName) { Owner = this };
            if (nameDlg.ShowDialog() != true)
                return false;
            error = _vm.TryCreateWorkspace(folder, nameDlg.Value);
        }

        if (error is not null)
        {
            new NoticeDialog("準備工作區", error, isError: true) { Owner = this }.ShowDialog();
            return false;
        }
        return _vm.HasWorkspace;
    }

    private void OnWelcomeWorkspaceManager()
    {
        if (!EnsureWorkspaceInteractive("工程管理"))
        {
            RefreshWelcomeHome();
            return;
        }
        OnWorkspaceManager();
        RefreshWelcomeHome();
    }

    private void OnWelcomeNewProject()
    {
        if (!EnsureWorkspaceInteractive("新建專案"))
        {
            RefreshWelcomeHome();
            return;
        }

        var input = new TextInputDialog("新建專案", $"請輸入專案名稱（將建立在 {_vm.Session.WorkspaceRoot}）：", "", "備註（可空白）：", "") { Owner = this };
        if (input.ShowDialog() != true)
            return;

        var error = _vm.TryCreateProject(input.Value, input.SecondValue);
        if (error is not null)
            new NoticeDialog("新建專案", error, isError: true) { Owner = this }.ShowDialog();
    }

    private void OnWelcomeOpenWorkspaceOrProject()
    {
        var dlg = new OpenFolderDialog { Title = "選擇工作區資料夾或專案資料夾" };
        ProjectDialogDefaults.Apply(dlg);
        if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FolderName))
            return;

        var folder = dlg.FolderName;
        if (File.Exists(Path.Combine(folder, StudioFormat.ProjectDescriptorFileName)))
        {
            _vm.OpenProjectFrom(folder);
            return;
        }

        if (File.Exists(Path.Combine(folder, StudioFormat.WorkspaceDescriptorFileName)))
        {
            var error = _vm.TryLoadWorkspace(folder);
            if (error is not null)
            {
                new NoticeDialog("載入工作區", error, isError: true) { Owner = this }.ShowDialog();
                return;
            }
            // 載入工作區後開啟工作區管理，讓使用者從清單選擇要打開的專案。
            OnWorkspaceManager();
            RefreshWelcomeHome();
            return;
        }

        new NoticeDialog("開啟工作區／專案",
            $"此資料夾不是 VzAiStudio 工作區或專案：\n{folder}\n\n工作區資料夾應包含 {StudioFormat.WorkspaceDescriptorFileName}，專案資料夾應包含 {StudioFormat.ProjectDescriptorFileName}。",
            isError: true) { Owner = this }.ShowDialog();
    }

    /// <summary>使用 SDK 內建合成示範產生器建立真實示範專案，寫入 OK／NG 合成影像後開啟。</summary>
    private void OnWelcomeCreateSyntheticSample()
    {
        // 合成示範專案直接建立在預設專案目錄（執行檔旁 Projects），不再要求選擇父資料夾。
        if (!_vm.EnsureWorkspaceOrDefault())
            return;
        var parentFolder = DefaultProjectPaths.CurrentDirectory;
        try { Directory.CreateDirectory(parentFolder); }
        catch (Exception ex)
        {
            new NoticeDialog("建立合成示範專案", $"無法使用預設專案目錄：{parentFolder}\n{ex.Message}", isError: true) { Owner = this }.ShowDialog();
            return;
        }

        try
        {
            var name = "合成示範專案";
            var candidate = Path.Combine(parentFolder, name);
            for (int i = 2; Directory.Exists(candidate); i++)
                candidate = Path.Combine(parentFolder, $"{name} {i}");
            name = Path.GetFileName(candidate);

            var root = VzSyntheticDemo.CreateProject(parentFolder, name);
            var tempDir = Path.Combine(Path.GetTempPath(), "VzAiStudio", "synthetic-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var okPath = Path.Combine(tempDir, "synthetic_ok.bmp");
            var ngPath = Path.Combine(tempDir, "synthetic_ng.bmp");
            VisionBmpCodec.Write(okPath, RgbImageBuffer.CreateSolid(160, 120, 240, 240, 240));
            VzSyntheticDemo.WriteNgBitmap(ngPath);

            var error = _vm.TryOpenProject(root);
            if (error is not null)
            {
                new NoticeDialog("建立合成示範專案", error, isError: true) { Owner = this }.ShowDialog();
                return;
            }
            // TryOpenProject 在使用者取消切換、或長操作尚未結束時也會回傳 null，此時專案並未開啟。
            if (_vm.Session.ActiveProject is null ||
                !string.Equals(_vm.Session.ActiveProject.RootPath, root, StringComparison.OrdinalIgnoreCase))
            {
                new NoticeDialog("建立合成示範專案", "合成示範專案已建立，但尚未開啟，因此沒有匯入影像。", isError: true) { Owner = this }.ShowDialog();
                return;
            }
            _vm.Session.ImportImages(new[] { okPath, ngPath });
            _vm.OpenProjectFrom(root);
            try { Directory.Delete(tempDir, true); } catch { /* 暫存檔清除失敗不影響專案 */ }
        }
        catch (Exception ex)
        {
            new NoticeDialog("建立合成示範專案", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
    }
}
