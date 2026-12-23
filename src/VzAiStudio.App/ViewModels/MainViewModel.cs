using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Models;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.Gallery;
using VzAiStudio.Core.Imaging;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.ViewModels;

/// <summary>
/// 主視窗 ViewModel：保留畫布與工程能力，並串接第 3 階段圖庫篩選排序、Tag 與右鍵。
/// 檔案讀寫一律交給 Core 的 StudioSession。
/// </summary>
public sealed partial class MainViewModel : ViewModelBase
{
    private readonly ImageLoaderService _imageLoader = new();
    private readonly ThumbnailService _thumbnailService = new();
    private readonly WpfProjectThumbnailWriter _projectThumbnailWriter = new();
    private readonly HashSet<string> _loadedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly StudioSession _session;
    private readonly List<ImageItem> _sourceImages = new();
    private readonly List<ImageItem> _selectedGalleryImages = new();
    private readonly GalleryQueryState _galleryQuery = new();
    private CancellationTokenSource? _catalogSaveCts;

    private ImageItem? _selectedImage;
    private BitmapSource? _currentBitmap;
    private double _zoom = 1.0;
    private string _cursorCoordsText = "X: --  Y: --";
    private string _cursorPixelValueText = "像素值: --";
    private string _statusMessage = "就緒（第 11 階段）— 可開啟影像，或先建立／載入工作區與專案後編輯流程圖、綜合判定、C# 腳本與 AI Agent";
    private string _galleryCountText = "顯示 0 / 共 0";
    private string _galleryFilterSummary = "未套用篩選";
    private GallerySortField _selectedSortField = GallerySortField.DisplayIndex;
    private bool _sortDescending;
    private OpenedProjectItem? _selectedOpenedProject;

    private bool _showCrosshair = true;
    private bool _showCoordinates = true;
    private bool _showRulers = true;
    private bool _showGuideLines;
    private bool _showImageInfoBar = true;
    private bool _showOkNgBadge = true;

    public ObservableCollection<ImageItem> GalleryImages { get; } = new();
    public ObservableCollection<OpenedProjectItem> OpenedProjects { get; } = new();

    public event Action? RequestFitToWindow;
    public event Action? RequestZoom100;
    public event Action? RequestZoomIn;
    public event Action? RequestZoomOut;
    public event Action<string, string>? RequestShowNotice;
    public event Action<string, string>? RequestShowError;
    public event Action? RequestOpenSingleImageDialog;
    public event Action? RequestImportMultipleImagesDialog;
    public event Action? RequestImportFolderDialog;
    public event Action? RequestOpenAboutDialog;
    public event Action? RequestOpenShortcutsDialog;
    public event Action? RequestOpenReferenceLinksDialog;
    public event Action? RequestExitApp;
    public event Action? RequestCreateWorkspace;
    public event Action? RequestLoadWorkspace;
    public event Action? RequestOpenProjectFolder;
    public event Action? RequestWorkspaceManager;
    public event Action? RequestRecentProjects;
    public event Func<string, string, string?, bool>? RequestConfirm;
    public event Func<string, string, string, string?, string, (bool Ok, string Value, string Second)>? RequestTextInput;
    public event Action<string, string>? RequestShowInfo;
    public event Action<string>? RequestRollbackNotice;

    public ICommand OpenSingleImageCommand { get; }
    public ICommand ImportMultipleImagesCommand { get; }
    public ICommand ImportFolderCommand { get; }
    public ICommand CloseCurrentImageCommand { get; }
    public ICommand ClearGalleryCommand { get; }
    public ICommand PreviousImageCommand { get; }
    public ICommand NextImageCommand { get; }
    public ICommand FitToWindowCommand { get; }
    public ICommand Zoom100Command { get; }
    public ICommand ZoomInCommand { get; }
    public ICommand ZoomOutCommand { get; }
    public ICommand NotImplementedCommand { get; }
    public ICommand ShowAboutCommand { get; }
    public ICommand ShowShortcutsCommand { get; private set; } = null!;
    public ICommand ShowReferenceLinksCommand { get; }
    public ICommand ExitCommand { get; }

    public ICommand CreateWorkspaceCommand { get; }
    public ICommand LoadWorkspaceCommand { get; }
    public ICommand WorkspaceManagerCommand { get; }
    public ICommand NewProjectCommand { get; }
    public ICommand OpenProjectCommand { get; }
    public ICommand RecentProjectsCommand { get; }
    public ICommand CloseCurrentProjectCommand { get; }
    public ICommand CloseAllProjectsCommand { get; }
    public ICommand DeleteCurrentProjectCommand { get; }
    public ICommand RenameProjectCommand { get; }
    public ICommand EditProjectNotesCommand { get; }
    public ICommand ProjectInfoCommand { get; }
    public ICommand RefreshProjectCommand { get; }
    public ICommand UpdateProjectThumbnailCommand { get; }
    public ICommand SaveVersionCommand { get; }
    public ICommand RollbackLatestVersionCommand { get; }
    public ICommand ManageVersionsCommand { get; }
    public ICommand CleanupProjectCommand { get; private set; }
    public ICommand ReopenProjectCommand { get; }
    public ICommand OpenGalleryFilterCommand { get; private set; } = null!;
    public ICommand ResetGalleryCommand { get; private set; } = null!;
    public ICommand OpenTagManagerCommand { get; private set; } = null!;
    public ICommand ToggleSortDirectionCommand { get; private set; } = null!;
    public ICommand ToggleHotkeyTagCommand { get; private set; } = null!;
    public ICommand SetProjectThumbnailFromSelectionCommand { get; private set; } = null!;
    public ICommand RevealInExplorerCommand { get; private set; } = null!;
    public ICommand CopyFileNameCommand { get; private set; } = null!;
    public ICommand CopyFullPathCommand { get; private set; } = null!;
    public ICommand ExportSelectedImagesCommand { get; private set; } = null!;
    public ICommand RemoveSelectedImagesCommand { get; private set; } = null!;
    public ICommand ShowSelectedImageDetailsCommand { get; private set; } = null!;
    public ICommand ApplyImageTagCommand { get; private set; } = null!;
    public ICommand RemoveImageTagCommand { get; private set; } = null!;

    public MainViewModel()
    {
        var settingsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VzAiStudio");
        _session = new StudioSession(settingsDir);

        OpenSingleImageCommand = new RelayCommand(() => RequestOpenSingleImageDialog?.Invoke());
        ImportMultipleImagesCommand = new RelayCommand(() => RequestImportMultipleImagesDialog?.Invoke());
        ImportFolderCommand = new RelayCommand(() => RequestImportFolderDialog?.Invoke());
        CloseCurrentImageCommand = new RelayCommand(CloseCurrentImage, () => SelectedImage is not null);
        ClearGalleryCommand = new RelayCommand(ClearGallery, () => GalleryImages.Count > 0 && !HasOpenProject);
        PreviousImageCommand = new RelayCommand(SelectPreviousImage, CanSelectPreviousImage);
        NextImageCommand = new RelayCommand(SelectNextImage, CanSelectNextImage);
        FitToWindowCommand = new RelayCommand(() => RequestFitToWindow?.Invoke(), () => CurrentBitmap is not null);
        Zoom100Command = new RelayCommand(() => RequestZoom100?.Invoke(), () => CurrentBitmap is not null);
        ZoomInCommand = new RelayCommand(() => RequestZoomIn?.Invoke(), () => CurrentBitmap is not null);
        ZoomOutCommand = new RelayCommand(() => RequestZoomOut?.Invoke(), () => CurrentBitmap is not null);
        NotImplementedCommand = new RelayCommand(OnNotImplemented);
        ShowAboutCommand = new RelayCommand(() => RequestOpenAboutDialog?.Invoke());
        ShowShortcutsCommand = new RelayCommand(() => RequestOpenShortcutsDialog?.Invoke());
        ShowReferenceLinksCommand = new RelayCommand(() => RequestOpenReferenceLinksDialog?.Invoke());
        ExitCommand = new RelayCommand(() => RequestExitApp?.Invoke());

        CreateWorkspaceCommand = new RelayCommand(() => RequestCreateWorkspace?.Invoke());
        LoadWorkspaceCommand = new RelayCommand(() => RequestLoadWorkspace?.Invoke());
        WorkspaceManagerCommand = new RelayCommand(() => RequestWorkspaceManager?.Invoke(), () => HasWorkspace);
        NewProjectCommand = new RelayCommand(CreateProject, () => HasWorkspace);
        OpenProjectCommand = new RelayCommand(() => RequestOpenProjectFolder?.Invoke());
        RecentProjectsCommand = new RelayCommand(() => RequestRecentProjects?.Invoke());
        CloseCurrentProjectCommand = new RelayCommand(CloseCurrentProject, () => HasOpenProject);
        CloseAllProjectsCommand = new RelayCommand(CloseAllProjects, () => OpenedProjects.Count > 0);
        DeleteCurrentProjectCommand = new RelayCommand(DeleteCurrentProject, () => HasOpenProject);
        RenameProjectCommand = new RelayCommand(RenameProject, () => HasOpenProject);
        EditProjectNotesCommand = new RelayCommand(EditProjectNotes, () => HasOpenProject);
        ProjectInfoCommand = new RelayCommand(ShowProjectInfo, () => HasOpenProject);
        RefreshProjectCommand = new RelayCommand(RefreshProject, () => HasOpenProject);
        UpdateProjectThumbnailCommand = new RelayCommand(() => _ = UpdateProjectThumbnailAsync(), () => HasOpenProject);
        SaveVersionCommand = new RelayCommand(SaveVersion, () => HasOpenProject);
        RollbackLatestVersionCommand = new RelayCommand(RollbackLatestVersion, () => HasOpenProject);
        ManageVersionsCommand = new RelayCommand(() => RequestManageVersionsDialog?.Invoke(), () => HasOpenProject);
        CleanupProjectCommand = new RelayCommand(CleanupProject, () => HasOpenProject);
        ReopenProjectCommand = new RelayCommand(ReopenProject, () => HasOpenProject);
        InitializeGalleryCommands();
        InitializeFlowCommands();
        InitializeJudgmentCommands();
        InitializePhase14();
    }

    public StudioSession Session => _session;

    public bool HasWorkspace => _session.WorkspaceRoot is not null;
    public bool HasOpenProject => _session.ActiveProject is not null;
    public bool HasPendingRollback => _session.HasPendingRollback;

    public string CurrentProjectBannerText
    {
        get
        {
            if (_session.ActiveProject is null)
            {
                return HasWorkspace
                    ? $"目前工程：未開啟專案（工作區：{_session.Workspace!.Name}）"
                    : "目前工程：未開啟專案";
            }

            var pending = HasPendingRollback ? " ｜ 回退待重開後生效" : "";
            return $"目前工程：{_session.ActiveProject.Document.Name}{pending}";
        }
    }

    public OpenedProjectItem? SelectedOpenedProject
    {
        get => _selectedOpenedProject;
        set
        {
            if (SetProperty(ref _selectedOpenedProject, value) && value is not null && HasOpenProject)
            {
                if (!string.Equals(_session.ActiveProject?.Document.Id, value.Id, StringComparison.OrdinalIgnoreCase))
                    SwitchActiveProject(value.Id);
            }
        }
    }

    public ImageItem? SelectedImage
    {
        get => _selectedImage;
        set
        {
            if (SetProperty(ref _selectedImage, value))
            {
                LoadSelectedImageToCanvas(value);
                OnPropertyChanged(nameof(HasSelectedImage));
                OnPropertyChanged(nameof(ImageInfoSummary));
                RelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public BitmapSource? CurrentBitmap
    {
        get => _currentBitmap;
        private set
        {
            if (SetProperty(ref _currentBitmap, value))
            {
                OnPropertyChanged(nameof(HasSelectedImage));
                OnPropertyChanged(nameof(ImageInfoSummary));
                RelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasSelectedImage => CurrentBitmap is not null;

    public double Zoom
    {
        get => _zoom;
        set
        {
            if (SetProperty(ref _zoom, value))
            {
                OnPropertyChanged(nameof(ZoomPercentText));
                OnPropertyChanged(nameof(ImageInfoSummary));
            }
        }
    }

    public string ZoomPercentText => $"{Zoom * 100.0:F0}%";

    public string CursorCoordsText
    {
        get => _cursorCoordsText;
        private set => SetProperty(ref _cursorCoordsText, value);
    }

    public string CursorPixelValueText
    {
        get => _cursorPixelValueText;
        private set => SetProperty(ref _cursorPixelValueText, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    public int GalleryCount => GalleryImages.Count;
    public int GalleryTotalCount => _sourceImages.Count;
    public string GalleryCountText
    {
        get => _galleryCountText;
        private set => SetProperty(ref _galleryCountText, value);
    }

    public string GalleryFilterSummary
    {
        get => _galleryFilterSummary;
        private set => SetProperty(ref _galleryFilterSummary, value);
    }

    public IReadOnlyList<GallerySortOption> SortFieldOptions { get; } =
    [
        new(GallerySortField.DisplayIndex, "預設序號（ID）"),
        new(GallerySortField.FileName, "檔名（自然排序）"),
        new(GallerySortField.ImportedUtc, "匯入時間"),
        new(GallerySortField.FileSize, "檔案大小"),
        new(GallerySortField.Resolution, "解析度（寬×高）"),
        new(GallerySortField.TagCount, "Tag 數量"),
        new(GallerySortField.JudgmentStatus, "判定狀態")
    ];

    public GallerySortField SelectedSortField
    {
        get => _selectedSortField;
        set
        {
            if (SetProperty(ref _selectedSortField, value))
            {
                _galleryQuery.SortField = value;
                ApplyGalleryQuery(keepSelection: true);
            }
        }
    }

    public bool SortDescending
    {
        get => _sortDescending;
        set
        {
            if (SetProperty(ref _sortDescending, value))
            {
                _galleryQuery.SortDirection = value ? GallerySortDirection.Descending : GallerySortDirection.Ascending;
                OnPropertyChanged(nameof(SortDirectionText));
                ApplyGalleryQuery(keepSelection: true);
            }
        }
    }

    public string SortDirectionText => SortDescending ? "降冪" : "升冪";
    public IReadOnlyList<ImageItem> SelectedGalleryImages => _selectedGalleryImages;

    public string ImageInfoSummary
    {
        get
        {
            if (SelectedImage is null || CurrentBitmap is null)
                return SelectedImage?.IsMissing == true ? $"缺檔：{SelectedImage.FileName}" : "未載入影像";

            return $"{SelectedImage.FileName}   |   {CurrentBitmap.PixelWidth} × {CurrentBitmap.PixelHeight} px   |   {CurrentBitmap.Format} ({CurrentBitmap.Format.BitsPerPixel} bpp)   |   DPI {CurrentBitmap.DpiX:F0}×{CurrentBitmap.DpiY:F0}   |   {SelectedImage.FileSizeText}   |   縮放 {ZoomPercentText}";
        }
    }

    public bool ShowCrosshair
    {
        get => _showCrosshair;
        set
        {
            if (SetProperty(ref _showCrosshair, value))
                PersistWindowLayout();
        }
    }

    public bool ShowCoordinates
    {
        get => _showCoordinates;
        set
        {
            if (SetProperty(ref _showCoordinates, value))
                PersistWindowLayout();
        }
    }

    public bool ShowRulers
    {
        get => _showRulers;
        set
        {
            if (SetProperty(ref _showRulers, value))
                PersistWindowLayout();
        }
    }

    public bool ShowGuideLines
    {
        get => _showGuideLines;
        set
        {
            if (SetProperty(ref _showGuideLines, value))
                PersistWindowLayout();
        }
    }

    public bool ShowImageInfoBar
    {
        get => _showImageInfoBar;
        set
        {
            if (SetProperty(ref _showImageInfoBar, value))
                PersistWindowLayout();
        }
    }

    public bool ShowOkNgBadge
    {
        get => _showOkNgBadge;
        set
        {
            if (SetProperty(ref _showOkNgBadge, value))
                PersistWindowLayout();
        }
    }

    public void UpdateCursorPixel(int? x, int? y, string pixelValue)
    {
        if (x is int px && y is int py)
        {
            CursorCoordsText = $"X: {px}  Y: {py}";
            CursorPixelValueText = pixelValue;
        }
        else
        {
            CursorCoordsText = "X: --  Y: --";
            CursorPixelValueText = "--";
        }
    }

    /// <summary>
    /// 匯入影像。若已開啟專案，會複製進專案 images/；否則維持第 1 階段直接瀏覽。
    /// </summary>
    public void AddImages(IEnumerable<string> paths, bool selectFirstNew = true)
    {
        if (HasOpenProject)
        {
            ImportIntoActiveProject(paths);
            return;
        }

        AddImagesForBrowse(paths, selectFirstNew);
    }

    public void CreateWorkspaceAt(string folder, string name)
    {
        RunStudio(() =>
        {
            _session.CreateWorkspace(folder, name);
            RefreshProjectUi();
            StatusMessage = $"已建立工作區：{name}";
        });
    }

    public void LoadWorkspaceFrom(string folder)
    {
        RunStudio(() =>
        {
            _session.LoadWorkspace(folder);
            RefreshProjectUi();
            StatusMessage = $"已載入工作區：{_session.Workspace!.Name}";
        });
    }

    public void OpenProjectFrom(string folder)
    {
        RunStudio(() =>
        {
            _session.OpenProject(folder);
            ReloadGalleryFromProject();
            ReloadFlowFromSession();
            RefreshProjectUi();
            StatusMessage = $"已開啟專案：{_session.ActiveProject!.Document.Name}";
            MaybeWarnPendingRollback();
        });
    }

    public void OpenAllProjects()
    {
        RunStudio(() =>
        {
            var opened = _session.OpenAllProjectsInWorkspace();
            ReloadGalleryFromProject();
            ReloadFlowFromSession();
            RefreshProjectUi();
            StatusMessage = $"已打開工作區內 {opened.Count} 個專案。";
        });
    }

    public IReadOnlyList<WorkspaceProjectListItem> ListWorkspaceProjects() =>
        HasWorkspace ? _session.ListWorkspaceProjects() : Array.Empty<WorkspaceProjectListItem>();

    public IReadOnlyList<RecentProjectEntry> ListRecentProjects() => _session.ListRecentProjects();

    public IReadOnlyList<VersionListItem> ListVersions() =>
        HasOpenProject ? _session.ListActiveProjectVersions() : Array.Empty<VersionListItem>();

    public void RenameWorkspaceInteractive()
    {
        if (!HasWorkspace) return;
        var input = RequestTextInput?.Invoke("重新命名工作區", "請輸入新的工作區名稱：", _session.Workspace!.Name, null, "");
        if (input is not { Ok: true }) return;
        RunStudio(() =>
        {
            _session.RenameWorkspace(input.Value.Value);
            RefreshProjectUi();
            StatusMessage = $"工作區已重新命名為：{_session.Workspace!.Name}";
        });
    }

    public void SaveWorkspaceAsInteractive(string destinationParent, string newName)
    {
        RunStudio(() =>
        {
            var dest = _session.SaveWorkspaceAs(destinationParent, newName);
            StatusMessage = $"工作區已另存至：{dest}";
            RequestShowNotice?.Invoke("另存工作區", $"已複製為新工作區：\n{dest}");
        });
    }

    public void ShowWorkspaceInfo()
    {
        RunStudio(() =>
        {
            var info = _session.GetWorkspaceInfo();
            var body =
                $"名稱：{info.Name}\n" +
                $"路徑：{info.RootPath}\n" +
                $"建立時間：{info.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}\n" +
                $"修改時間：{info.ModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}\n" +
                $"專案數：{info.ProjectCount}\n" +
                $"總體積：{FileSizeFormatter.Format(info.TotalBytes)}\n\n" +
                string.Join("\n", info.Projects.Select(p =>
                    p.IsMissing ? $"- {p.DisplayName}（失聯）" : $"- {p.DisplayName}"));
            RequestShowInfo?.Invoke("工作區資訊", body);
        });
    }

    public void DeleteWorkspaceInteractive()
    {
        if (!HasWorkspace) return;
        var name = _session.Workspace!.Name;
        if (RequestConfirm?.Invoke("刪除工作區", $"即將刪除整個工作區資料夾，此操作無法復原。\n\n{name}\n{_session.WorkspaceRoot}", name) != true)
            return;

        RunStudio(() =>
        {
            _session.DeleteWorkspace(name);
            ClearGalleryInternal();
            RefreshProjectUi();
            StatusMessage = "工作區已刪除。";
        });
    }

    public void RollbackToVersion(string versionId)
    {
        RunStudio(() =>
        {
            var result = _session.RollbackActiveProject(versionId);
            RefreshProjectUi();
            RequestRollbackNotice?.Invoke(result.Message);
        });
    }

    public void EditVersion(VersionListItem version)
    {
        var input = RequestTextInput?.Invoke("編輯版本", "版本名稱：", version.Name, "備註：", version.Notes);
        if (input is not { Ok: true }) return;
        RunStudio(() =>
        {
            _session.UpdateActiveProjectVersion(version.Id, input.Value.Value, input.Value.Second);
            StatusMessage = $"已更新版本：{input.Value.Value}";
        });
    }

    public void DeleteVersion(VersionListItem version)
    {
        if (RequestConfirm?.Invoke("刪除版本", $"即將刪除版本「{version.Name}」。目前工作影像與標注不會被刪除。", version.Name) != true)
            return;

        RunStudio(() =>
        {
            _session.DeleteActiveProjectVersion(version.Id, version.Name);
            StatusMessage = $"已刪除版本：{version.Name}";
        });
    }

    public void ReopenProject()
    {
        RunStudio(() =>
        {
            _session.ReopenActiveProject();
            ReloadGalleryFromProject();
            ReloadFlowFromSession();
            RefreshProjectUi();
            StatusMessage = $"已重新開啟專案：{_session.ActiveProject!.Document.Name}";
        });
    }

    private void CreateProject()
    {
        var input = RequestTextInput?.Invoke("新建專案", "請輸入專案名稱：", "", "備註（可空白）：", "");
        if (input is not { Ok: true }) return;
        RunStudio(() =>
        {
            _session.CreateProject(input.Value.Value, input.Value.Second);
            ReloadGalleryFromProject();
            ReloadFlowFromSession();
            RefreshProjectUi();
            StatusMessage = $"已新建並開啟專案：{_session.ActiveProject!.Document.Name}";
        });
    }

    private void CloseCurrentProject()
    {
        RunStudio(() =>
        {
            _session.CloseCurrentProject();
            if (HasOpenProject)
                ReloadGalleryFromProject();
            else
                ClearGalleryInternal();
            ReloadFlowFromSession();
            RefreshProjectUi();
            StatusMessage = HasOpenProject
                ? $"已關閉專案，目前工程：{_session.ActiveProject!.Document.Name}"
                : "已關閉目前專案。";
        });
    }

    private void CloseAllProjects()
    {
        RunStudio(() =>
        {
            _session.CloseAllProjects();
            ClearGalleryInternal();
            ReloadFlowFromSession();
            RefreshProjectUi();
            StatusMessage = "已關閉所有專案。";
        });
    }

    private void DeleteCurrentProject()
    {
        if (!HasOpenProject) return;
        var name = _session.ActiveProject!.Document.Name;
        if (RequestConfirm?.Invoke("刪除目前專案", $"即將刪除整個專案資料夾，此操作無法復原。\n\n{name}\n{_session.ActiveProject.RootPath}\n\n請先確認一次。", null) != true)
            return;
        if (RequestConfirm?.Invoke("再次確認刪除", $"請再次確認，並輸入專案名稱以完成雙重確認。\n\n{name}", name) != true)
            return;

        RunStudio(() =>
        {
            _session.DeleteActiveProject(name);
            if (HasOpenProject)
                ReloadGalleryFromProject();
            else
                ClearGalleryInternal();
            ReloadFlowFromSession();
            RefreshProjectUi();
            StatusMessage = "目前專案已刪除。";
        });
    }

    private void RenameProject()
    {
        if (!HasOpenProject) return;
        var input = RequestTextInput?.Invoke("重新命名專案", "請輸入新的專案名稱（資料夾名稱會同步更新）：", _session.ActiveProject!.Document.Name, null, "");
        if (input is not { Ok: true }) return;
        RunStudio(() =>
        {
            _session.RenameActiveProject(input.Value.Value);
            ReloadGalleryFromProject();
            ReloadFlowFromSession();
            RefreshProjectUi();
            StatusMessage = $"專案已重新命名為：{_session.ActiveProject!.Document.Name}";
        });
    }

    private void EditProjectNotes()
    {
        if (!HasOpenProject) return;
        var input = RequestTextInput?.Invoke("專案備註", "請輸入專案備註：", _session.ActiveProject!.Document.Notes, null, "");
        if (input is not { Ok: true }) return;
        RunStudio(() =>
        {
            _session.UpdateActiveProjectNotes(input.Value.Value);
            StatusMessage = "專案備註已更新。";
        });
    }

    private void ShowProjectInfo()
    {
        RunStudio(() =>
        {
            var info = _session.GetActiveProjectInfo();
            var body =
                $"名稱：{info.Name}\n" +
                $"資料夾：{info.FolderName}\n" +
                $"路徑：{info.RootPath}\n" +
                $"備註：{(string.IsNullOrWhiteSpace(info.Notes) ? "（無）" : info.Notes)}\n" +
                $"建立時間：{info.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}\n" +
                $"修改時間：{info.ModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}\n" +
                $"影像數：{info.ImageCount}（缺檔 {info.MissingImageCount}）\n" +
                $"版本數：{info.VersionCount}\n" +
                $"總體積：{FileSizeFormatter.Format(info.TotalBytes)}\n" +
                $"暫存體積：cache {FileSizeFormatter.Format(info.CacheBytes)} ／ temp {FileSizeFormatter.Format(info.TempBytes)}\n" +
                $"縮圖：{info.ThumbnailPath ?? "（尚未產生）"}\n" +
                $"待套用回退：{(info.HasPendingRollback ? info.PendingRollbackVersionName : "無")}";
            RequestShowInfo?.Invoke("專案資訊", body);
        });
    }

    private void RefreshProject()
    {
        RunStudio(() =>
        {
            var result = _session.RefreshActiveProject();
            ReloadGalleryFromProject();
            RefreshProjectUi();
            StatusMessage = $"已重新整理專案：缺檔 {result.MissingMarkedCount}、恢復 {result.RestoredCount}、外部新增 {result.ExternallyAddedCount}。";
        });
    }

    private async Task UpdateProjectThumbnailAsync()
    {
        if (!HasOpenProject) return;
        try
        {
            var imageId = SelectedImage?.ProjectImageId;
            var path = await _session.UpdateActiveProjectThumbnailAsync(_projectThumbnailWriter, imageId);
            StatusMessage = path is null ? "專案尚無可用影像，無法產生縮圖。" : $"已更新專案縮圖：{path}";
        }
        catch (Exception ex)
        {
            RequestShowError?.Invoke("無法更新縮圖", ex.Message);
        }
    }

    private void SaveVersion()
    {
        var input = RequestTextInput?.Invoke("儲存目前為版本", "版本名稱：", $"版本 {_session.ListActiveProjectVersions().Count + 1}", "備註（可空白）：", "");
        if (input is not { Ok: true }) return;
        RunStudio(() =>
        {
            var version = _session.SaveActiveProjectVersion(input.Value.Value, input.Value.Second);
            StatusMessage = $"已儲存版本：{version.Name}";
            RequestShowNotice?.Invoke("儲存目前為版本", $"已儲存版本「{version.Name}」。");
        });
    }

    private void RollbackLatestVersion()
    {
        RunStudio(() =>
        {
            var result = _session.RollbackActiveProjectToLatest();
            RefreshProjectUi();
            RequestRollbackNotice?.Invoke(result.Message);
        });
    }

    public event Action? RequestManageVersionsDialog;

    private void CleanupProject()
    {
        RequestCleanupScan?.Invoke();
    }

    private void SwitchActiveProject(string projectId)
    {
        RunStudio(() =>
        {
            _session.SetActiveProjectById(projectId);
            ReloadGalleryFromProject();
            ReloadFlowFromSession();
            RefreshProjectUi();
            StatusMessage = $"已切換目前工程：{_session.ActiveProject!.Document.Name}";
            MaybeWarnPendingRollback();
        });
    }

    private void ImportIntoActiveProject(IEnumerable<string> paths)
    {
        RunStudio(() =>
        {
            var list = paths.ToList();
            ImageImportResult result;
            if (list.Count == 1 && Directory.Exists(list[0]))
                result = _session.ImportFolder(list[0]);
            else
                result = _session.ImportImages(list);

            ReloadGalleryFromProject();
            RefreshProjectUi();
            _ = UpdateProjectThumbnailAsync();

            StatusMessage = $"匯入完成：新增 {result.ImportedCount}、重複略過 {result.SkippedDuplicateCount}、改名 {result.RenamedCount}、缺來源 {result.MissingSourceCount}。";
            if (result.Messages.Count > 0)
            {
                RequestShowNotice?.Invoke(
                    "匯入影像結果",
                    string.Join("\n", result.Messages.Take(20)) +
                    (result.Messages.Count > 20 ? $"\n…其餘 {result.Messages.Count - 20} 則略" : ""));
            }
        });
    }

    private void AddImagesForBrowse(IEnumerable<string> paths, bool selectFirstNew)
    {
        var expanded = new List<string>();
        foreach (var p in paths)
        {
            if (Directory.Exists(p))
            {
                try
                {
                    expanded.AddRange(Directory.EnumerateFiles(p)
                        .Where(ImageLoaderService.IsSupportedFile)
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
                }
                catch
                {
                    // 忽略無權限讀取的資料夾
                }
            }
            else if (File.Exists(p))
            {
                expanded.Add(p);
            }
        }

        if (expanded.Count == 0)
            return;

        int unsupportedCount = 0;
        ImageItem? firstTarget = null;
        int addedCount = 0;

        foreach (var path in expanded)
        {
            if (!ImageLoaderService.IsSupportedFile(path))
            {
                unsupportedCount++;
                continue;
            }

            var existing = _sourceImages.FirstOrDefault(i => i.FilePath.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                firstTarget ??= existing;
                continue;
            }

            long size = 0;
            try { size = new FileInfo(path).Length; } catch { }

            var item = new ImageItem(_sourceImages.Count + 1, path, size);
            _sourceImages.Add(item);
            _loadedPaths.Add(path);
            firstTarget ??= item;
            addedCount++;

            _ = LoadThumbnailForItemAsync(item);
        }

        ApplyGalleryQuery(keepSelection: false);
        RelayCommand.RaiseCanExecuteChanged();

        if (selectFirstNew && firstTarget is not null)
            SelectedImage = firstTarget;

        if (addedCount > 0)
            StatusMessage = $"已匯入 {addedCount} 張影像，圖庫共 {_sourceImages.Count} 張。";
        else if (firstTarget is not null)
            StatusMessage = $"已切換至圖庫中現有影像：{firstTarget.FileName}";

        if (unsupportedCount > 0)
        {
            RequestShowError?.Invoke(
                "部分檔案格式不支援",
                $"已略過 {unsupportedCount} 個不支援的檔案。\n\n目前支援格式：PNG、JPG、JPEG、BMP、TIF、TIFF、GIF。");
        }
    }

    private void ReloadGalleryFromProject()
    {
        ClearGalleryInternal();
        if (_session.ActiveProject is null)
            return;

        ImageItem? first = null;
        foreach (var record in _session.ActiveProject.Catalog.Images)
        {
            string path;
            try
            {
                path = ProjectService.ResolveImagePath(_session.ActiveProject.RootPath, record);
            }
            catch (StudioException)
            {
                path = Path.Combine(_session.ActiveProject.RootPath, "images", record.FileName);
            }

            var item = new ImageItem(
                record.DisplayIndex > 0 ? record.DisplayIndex : _sourceImages.Count + 1,
                path,
                record.FileSizeBytes,
                record.Id,
                record.IsMissing || !File.Exists(path),
                record.RelativePath,
                record.ImportedUtc,
                record.ContentHash,
                record.OriginalSourcePath)
            {
                Notes = record.Notes ?? "",
                JudgmentStatus = record.JudgmentStatus,
                PixelWidth = record.Width,
                PixelHeight = record.Height
            };
            RefreshItemTags(item);
            _sourceImages.Add(item);
            first ??= item;
            if (!item.IsMissing)
                _ = LoadThumbnailForItemAsync(item);
        }

        ApplyGalleryQuery(keepSelection: false);
        if (first is not null)
            SelectedImage = GalleryImages.FirstOrDefault() ?? first;
    }

    private async Task LoadThumbnailForItemAsync(ImageItem item)
    {
        try
        {
            var result = await _thumbnailService.GenerateAsync(item.FilePath);
            Application.Current?.Dispatcher.Invoke(() =>
            {
                item.Thumbnail = result.Thumbnail;
                item.PixelWidth = result.PixelWidth;
                item.PixelHeight = result.PixelHeight;
                item.PixelFormatName = result.PixelFormatName;
                item.BitsPerPixel = result.BitsPerPixel;
                item.DpiX = result.DpiX;
                item.DpiY = result.DpiY;
                item.IsThumbnailLoading = false;
                PersistImageDimensions(item);
                if (ReferenceEquals(item, SelectedImage))
                    OnPropertyChanged(nameof(ImageInfoSummary));
            });
        }
        catch (Exception ex)
        {
            Application.Current?.Dispatcher.Invoke(() =>
            {
                item.LoadError = ex.Message;
                item.IsThumbnailLoading = false;
            });
        }
    }

    private void LoadSelectedImageToCanvas(ImageItem? item)
    {
        if (item is null)
        {
            CurrentBitmap = null;
            RememberRawBitmap(null);
            UpdateCursorPixel(null, null, "--");
            StatusMessage = "已關閉目前影像。";
            ApplyJudgmentBadge("", "#7D8798");
            return;
        }

        if (item.IsMissing || !File.Exists(item.FilePath))
        {
            CurrentBitmap = null;
            item.IsMissing = true;
            item.LoadError = "缺檔";
            StatusMessage = $"缺檔：{item.FileName}";
            RequestShowError?.Invoke("影像缺檔", $"找不到專案影像：\n{item.FilePath}\n\n可使用「手動重新整理」重掃專案資料夾。");
            return;
        }

        try
        {
            var bmp = _imageLoader.LoadFullImage(item.FilePath);
            item.PixelWidth = bmp.PixelWidth;
            item.PixelHeight = bmp.PixelHeight;
            item.PixelFormatName = bmp.Format.ToString();
            item.BitsPerPixel = bmp.Format.BitsPerPixel;
            item.DpiX = bmp.DpiX;
            item.DpiY = bmp.DpiY;
            item.LoadError = null;
            CurrentBitmap = bmp;
            RememberRawBitmap(bmp);
            StatusMessage = $"已載入：{item.FileName}（{bmp.PixelWidth} × {bmp.PixelHeight}，{bmp.Format}）";
            if (HasOpenProject)
                EvaluateActiveJudgment();
        }
        catch (Exception ex)
        {
            CurrentBitmap = null;
            item.LoadError = ex.Message;
            StatusMessage = $"載入失敗：{item.FileName}";
            RequestShowError?.Invoke(
                "無法載入影像",
                $"開啟「{item.FileName}」時發生錯誤，檔案可能已損毀或格式不受支援。\n\n詳細資訊：{ex.Message}");
        }
    }

    private void CloseCurrentImage()
    {
        SelectedImage = null;
    }

    private void ClearGallery()
    {
        if (HasOpenProject)
        {
            RequestShowNotice?.Invoke("清空圖庫", "目前已開啟專案，圖庫對應專案影像。請先關閉專案後再清空瀏覽圖庫。");
            return;
        }

        ClearGalleryInternal();
        StatusMessage = "已清空圖庫。";
    }

    private void ClearGalleryInternal()
    {
        SelectedImage = null;
        GalleryImages.Clear();
        _sourceImages.Clear();
        _selectedGalleryImages.Clear();
        _loadedPaths.Clear();
        _thumbnailService.ClearCache();
        GalleryCountText = "顯示 0 / 共 0";
        OnPropertyChanged(nameof(GalleryCount));
        OnPropertyChanged(nameof(GalleryTotalCount));
        RelayCommand.RaiseCanExecuteChanged();
    }

    private bool CanSelectPreviousImage()
    {
        if (GalleryImages.Count <= 1 || SelectedImage is null) return false;
        return GalleryImages.IndexOf(SelectedImage) > 0;
    }

    private void SelectPreviousImage()
    {
        if (SelectedImage is null) return;
        int idx = GalleryImages.IndexOf(SelectedImage);
        if (idx > 0) SelectedImage = GalleryImages[idx - 1];
    }

    private bool CanSelectNextImage()
    {
        if (GalleryImages.Count <= 1 || SelectedImage is null) return false;
        int idx = GalleryImages.IndexOf(SelectedImage);
        return idx >= 0 && idx < GalleryImages.Count - 1;
    }

    private void SelectNextImage()
    {
        if (SelectedImage is null) return;
        int idx = GalleryImages.IndexOf(SelectedImage);
        if (idx >= 0 && idx < GalleryImages.Count - 1)
            SelectedImage = GalleryImages[idx + 1];
    }

    private void OnNotImplemented(object? parameter)
    {
        string raw = parameter?.ToString() ?? "此功能";
        var parts = raw.Split('|', 2, StringSplitOptions.TrimEntries);
        string featureName = parts[0];
        string stageInfo = parts.Length > 1 ? parts[1] : "後續階段";

        RequestShowNotice?.Invoke(
            featureName,
            $"「{featureName}」：這一階段還沒做。\n\n規劃實作階段：{stageInfo}（詳見 BOT交接計劃.md）。");
    }

    private void RefreshProjectUi()
    {
        OpenedProjects.Clear();
        foreach (var project in _session.OpenedProjects)
        {
            OpenedProjects.Add(new OpenedProjectItem
            {
                Id = project.Document.Id,
                Name = project.Document.Name,
                Path = project.RootPath
            });
        }

        _selectedOpenedProject = OpenedProjects.FirstOrDefault(p =>
            _session.ActiveProject is not null &&
            string.Equals(p.Id, _session.ActiveProject.Document.Id, StringComparison.OrdinalIgnoreCase));
        OnPropertyChanged(nameof(SelectedOpenedProject));
        OnPropertyChanged(nameof(HasWorkspace));
        OnPropertyChanged(nameof(HasOpenProject));
        OnPropertyChanged(nameof(HasPendingRollback));
        OnPropertyChanged(nameof(CurrentProjectBannerText));
        RelayCommand.RaiseCanExecuteChanged();
    }

    private void MaybeWarnPendingRollback()
    {
        if (HasPendingRollback)
        {
            RequestRollbackNotice?.Invoke(
                "此專案有尚未套用的回退。目前工作內容仍是回退前的狀態，請重新開啟專案後才會生效。");
        }
    }

    private void RunStudio(Action action)
    {
        try
        {
            action();
        }
        catch (StudioException ex)
        {
            RequestShowError?.Invoke("操作失敗", ex.Message);
        }
        catch (Exception ex)
        {
            RequestShowError?.Invoke("操作失敗", $"發生未預期錯誤：\n{ex.Message}");
        }
    }
}
