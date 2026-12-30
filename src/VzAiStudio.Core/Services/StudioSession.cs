using VzAiStudio.Core.Abstractions;
using VzAiStudio.Core.Exceptions;
using VzAiStudio.Core.IO;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 應用程式工作階段：追蹤目前工作區、已開啟專案與作用中專案。
/// 畫面層只應透過此類別操作工程資料，避免把檔案讀寫散落在 ViewModel。
/// </summary>
public sealed class StudioSession
{
    private readonly IClock _clock;
    private readonly WorkspaceService _workspaces;
    private readonly ProjectService _projects;
    private readonly VersionService _versions;
    private readonly ImageImportService _imports;
    private readonly ProjectCleanupService _cleanup;
    private readonly RecentProjectsService _recent;
    private readonly TagService _tags;
    private readonly GalleryOperationService _gallery;
    private readonly FlowService _flows;
    private readonly ViewConverterService _viewConverters;
    private readonly SegmentationService _segmentations;
    private readonly Training.SegmentationTrainingService _training;
    private readonly DetectionService _detections;
    private readonly ClassificationService _classifications;
    private readonly Training.DetectionTrainingService _detectionTraining;
    private readonly Training.ClassificationTrainingService _classificationTraining;
    private readonly LocationService _locations;
    private readonly GeometricMatchService _geomMatches;
    private readonly AssemblyCheckService _assemblies;
    private readonly OcrService _ocrs;
    private readonly Training.LocationTrainingService _locationTraining;
    private readonly Training.OcrTrainingService _ocrTraining;
    private readonly UnsupervisedSegService _unsuperSegs;
    private readonly UnsupervisedClsService _unsuperClses;
    private readonly ElLightweightService _elLightweight;
    private readonly Training.UnsupervisedSegTrainingService _unsuperSegTraining;
    private readonly Training.UnsupervisedClsTrainingService _unsuperClsTraining;
    private readonly VlmDetectionService _vlmDetections;
    private readonly Training.VlmTrainingService _vlmTraining;
    private readonly JudgmentService _judgments;
    private readonly Judgment.JudgmentFunctionLibrary _judgmentFunctions;
    private readonly Judgment.JudgmentAiAgentService _judgmentAgent;
    private readonly VisionToolService _visionTools;
    private readonly FactoryModeService _factory;
    private readonly ReportExportService _reports;
    private readonly ModuleDataPackageService _packages;
    private readonly ModelExportService _modelExport;
    private readonly TrainingQueueService _trainingQueue;
    private readonly ModelInsightService _modelInsight;
    private readonly HardwareSettingsService _hardware;
    private readonly StudioPreferencesService _preferences;
    private readonly StudioLogService _logs;
    private readonly Dictionary<string, OpenProjectState> _opened = new(StringComparer.OrdinalIgnoreCase);

    public StudioSession(string userSettingsDirectory, IClock? clock = null)
    {
        _clock = clock ?? new SystemClock();
        _workspaces = new WorkspaceService(_clock);
        _projects = new ProjectService(_clock);
        _versions = new VersionService(_clock);
        _imports = new ImageImportService(_clock);
        _cleanup = new ProjectCleanupService();
        _recent = new RecentProjectsService(userSettingsDirectory, _clock);
        _tags = new TagService(_projects);
        _gallery = new GalleryOperationService(_projects);
        _flows = new FlowService();
        _viewConverters = new ViewConverterService();
        _segmentations = new SegmentationService();
        _training = new Training.SegmentationTrainingService(labels: _segmentations);
        _detections = new DetectionService();
        _classifications = new ClassificationService();
        _detectionTraining = new Training.DetectionTrainingService();
        _classificationTraining = new Training.ClassificationTrainingService();
        _locations = new LocationService();
        _geomMatches = new GeometricMatchService();
        _assemblies = new AssemblyCheckService();
        _ocrs = new OcrService();
        _locationTraining = new Training.LocationTrainingService();
        _ocrTraining = new Training.OcrTrainingService();
        _unsuperSegs = new UnsupervisedSegService();
        _unsuperClses = new UnsupervisedClsService();
        _elLightweight = new ElLightweightService();
        _unsuperSegTraining = new Training.UnsupervisedSegTrainingService();
        _unsuperClsTraining = new Training.UnsupervisedClsTrainingService();
        _vlmDetections = new VlmDetectionService();
        _vlmTraining = new Training.VlmTrainingService(settingsDirectory: userSettingsDirectory);
        _judgments = new JudgmentService();
        _judgmentFunctions = new Judgment.JudgmentFunctionLibrary(userSettingsDirectory);
        _judgmentAgent = new Judgment.JudgmentAiAgentService(userSettingsDirectory);
        _visionTools = new VisionToolService();
        _factory = new FactoryModeService();
        _reports = new ReportExportService();
        _packages = new ModuleDataPackageService();
        _modelExport = new ModelExportService();
        _trainingQueue = new TrainingQueueService(userSettingsDirectory);
        _modelInsight = new ModelInsightService();
        _hardware = new HardwareSettingsService(userSettingsDirectory);
        _preferences = new StudioPreferencesService(userSettingsDirectory);
        _logs = new StudioLogService(userSettingsDirectory);
        UserSettingsDirectory = userSettingsDirectory;
        Templates = new Templates.FlowTemplateStore(userSettingsDirectory);
        FlowTemplates = new Templates.FlowTemplateService(this, Templates);
        var imageSettings = new Imaging.Sources.ImageSourceSettingsService(userSettingsDirectory);
        var imageDoc = imageSettings.Load();
        var cache = new Imaging.Sources.CloudImageDiskCache(imageSettings.CacheDirectory, imageDoc.CloudCacheCapacityBytes);
        Imaging.Sources.ImagePathResolver.Configure(new Imaging.Sources.ImageSourceFactory(
            cache,
            new Imaging.Sources.HttpImageDownloader(
                timeout: TimeSpan.FromSeconds(imageDoc.HttpTimeoutSeconds),
                retryCount: imageDoc.HttpRetryCount)));
        VzAiStudio.Core.Training.TrainRuntimeOptions.KeepUint8DatasetOnGpu = imageDoc.KeepUint8DatasetOnGpu;
        ImageSources = imageSettings;
        _hardware.Load(null);
        var pref = _preferences.LoadPreferences();
        if (pref.AllowUnrecordedWeightsForReleaseExport)
            _logs.Write("警告", "偏好設定已允許未記錄授權的外部權重用於正式匯出。" +
                (pref.AllowUnrecordedWeightsEnabledUtc is { } t ? " 開啟時間：" + t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : ""));
        _logs.Write("資訊", "VzAiStudio 工作階段已啟動。");
    }

    public string UserSettingsDirectory { get; }

    public Imaging.Sources.ImageSourceSettingsService ImageSources { get; }

    public string? WorkspaceRoot { get; private set; }
    public WorkspaceDocument? Workspace { get; private set; }
    public WorkspaceSettingsDocument? WorkspaceSettings { get; private set; }
    public OpenProjectState? ActiveProject { get; private set; }

    public IReadOnlyCollection<OpenProjectState> OpenedProjects => _opened.Values.ToList();

    public WorkspaceService Workspaces => _workspaces;
    public ProjectService Projects => _projects;
    public VersionService Versions => _versions;
    public RecentProjectsService RecentProjects => _recent;
    public TagService Tags => _tags;
    public GalleryOperationService Gallery => _gallery;
    public FlowService Flows => _flows;
    public ViewConverterService ViewConverters => _viewConverters;
    public SegmentationService Segmentations => _segmentations;
    public Training.SegmentationTrainingService Training => _training;
    public DetectionService Detections => _detections;
    public ClassificationService Classifications => _classifications;
    public Training.DetectionTrainingService DetectionTraining => _detectionTraining;
    public Training.ClassificationTrainingService ClassificationTraining => _classificationTraining;
    public LocationService Locations => _locations;
    public GeometricMatchService GeometricMatches => _geomMatches;
    public AssemblyCheckService Assemblies => _assemblies;
    public OcrService Ocrs => _ocrs;
    public Training.LocationTrainingService LocationTraining => _locationTraining;
    public Training.OcrTrainingService OcrTraining => _ocrTraining;
    public UnsupervisedSegService UnsuperSegs => _unsuperSegs;
    public UnsupervisedClsService UnsuperClses => _unsuperClses;
    public ElLightweightService ElLightweight => _elLightweight;
    public Training.UnsupervisedSegTrainingService UnsuperSegTraining => _unsuperSegTraining;
    public Training.UnsupervisedClsTrainingService UnsuperClsTraining => _unsuperClsTraining;
    public VlmDetectionService VlmDetections => _vlmDetections;
    public Training.VlmTrainingService VlmTraining => _vlmTraining;
    public JudgmentService Judgments => _judgments;
    public Judgment.JudgmentFunctionLibrary JudgmentFunctions => _judgmentFunctions;
    public Judgment.JudgmentAiAgentService JudgmentAgent => _judgmentAgent;
    public VisionToolService VisionTools => _visionTools;
    public ImageImportService Imports => _imports;
    public FactoryModeService Factory => _factory;
    public ReportExportService Reports => _reports;
    public ModuleDataPackageService Packages => _packages;
    public ModelExportService ModelExport => _modelExport;
    public TrainingQueueService TrainingQueue => _trainingQueue;
    public ModelInsightService ModelInsight => _modelInsight;
    public HardwareSettingsService Hardware => _hardware;
    public StudioPreferencesService Preferences => _preferences;
    public StudioLogService Logs => _logs;
    public Templates.FlowTemplateStore Templates { get; }
    public Templates.FlowTemplateService FlowTemplates { get; }

    public WorkspaceDocument CreateWorkspace(string workspaceRoot, string displayName)
    {
        var document = _workspaces.Create(workspaceRoot, displayName);
        AttachWorkspace(PathGuard.NormalizeRoot(workspaceRoot, "工作區"), document);
        return document;
    }

    public WorkspaceDocument LoadWorkspace(string workspaceRoot)
    {
        var document = _workspaces.Load(workspaceRoot);
        AttachWorkspace(PathGuard.NormalizeRoot(workspaceRoot, "工作區"), document);
        return document;
    }

    public void RenameWorkspace(string newDisplayName)
    {
        EnsureWorkspace();
        _workspaces.Rename(WorkspaceRoot!, Workspace!, newDisplayName);
    }

    public string SaveWorkspaceAs(string destinationParent, string newDisplayName)
    {
        EnsureWorkspace();
        return _workspaces.SaveAs(WorkspaceRoot!, destinationParent, newDisplayName);
    }

    public void DeleteWorkspace(string confirmationName)
    {
        EnsureWorkspace();
        var root = WorkspaceRoot!;
        CloseAllProjects();
        _workspaces.Delete(root, confirmationName);
        WorkspaceRoot = null;
        Workspace = null;
        WorkspaceSettings = null;
    }

    public WorkspaceInfo GetWorkspaceInfo()
    {
        EnsureWorkspace();
        return _workspaces.GetInfo(WorkspaceRoot!);
    }

    public IReadOnlyList<WorkspaceProjectListItem> ListWorkspaceProjects()
    {
        EnsureWorkspace();
        return _workspaces.ListProjects(WorkspaceRoot!, Workspace);
    }

    public OpenProjectState CreateProject(string displayName, string? notes = null, string? templateId = null)
    {
        OpenProjectState project;
        if (WorkspaceRoot is not null && Workspace is not null)
        {
            project = _workspaces.CreateProjectInWorkspace(WorkspaceRoot, Workspace, displayName, notes);
        }
        else
        {
            throw new StudioException("請先載入或建立工作區，再新建專案。");
        }

        var opened = OpenProject(project.RootPath);
        if (!string.IsNullOrWhiteSpace(templateId))
        {
            var template = Templates.Load(templateId);
            var applied = FlowTemplates.Apply(opened, template, backupExisting: false);
            if (!applied.Success)
                throw new StudioException(applied.Message);
            opened.Flow = _flows.LoadOrCreate(opened.RootPath);
            _logs.Info("新建工程並套用模板：" + template.Name + "（" + opened.Document.Name + "）");
        }

        return opened;
    }

    public OpenProjectState OpenProject(string projectRoot)
    {
        var full = PathGuard.NormalizeRoot(projectRoot, "專案");
        if (_opened.TryGetValue(full, out var existing))
        {
            SetActiveProject(existing);
            RememberRecent(existing);
            return existing;
        }

        var state = _projects.Open(full);
        // 舊工程的分割預設紅色在開啟時遷移成綠色。
        _segmentations.MigrateLegacyColors(state, _logs);
        // 載入工程即預熱已訓練模型，避免第一張真實圖承擔冷啟動。
        Inference.WorkstationModelWarmup.WarmupProject(this, state);
        _opened[state.RootPath] = state;
        SetActiveProject(state);
        RememberRecent(state);

        if (WorkspaceRoot is not null && Workspace is not null && PathGuard.IsInside(WorkspaceRoot, state.RootPath))
            _workspaces.RegisterProject(WorkspaceRoot, Workspace, state);

        PersistOpenedProjects();
        return state;
    }

    /// <summary>
    /// 在目前工作區內打開全部可開啟的專案，並維持目前作用中專案。
    /// </summary>
    public IReadOnlyList<OpenProjectState> OpenAllProjectsInWorkspace()
    {
        EnsureWorkspace();
        var opened = new List<OpenProjectState>();
        foreach (var item in ListWorkspaceProjects())
        {
            if (item.IsMissing || item.DescriptorCorrupt)
                continue;
            opened.Add(OpenProject(item.FullPath));
        }

        return opened;
    }

    public void SetActiveProject(OpenProjectState project)
    {
        if (!_opened.ContainsKey(project.RootPath))
            throw new StudioException("只能切換到已開啟的專案。");
        ActiveProject = project;
        PersistOpenedProjects();
    }

    public void SetActiveProjectById(string projectId)
    {
        var match = _opened.Values.FirstOrDefault(p =>
            string.Equals(p.Document.Id, projectId, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            throw new StudioException("找不到已開啟的專案，無法切換。");
        SetActiveProject(match);
    }

    public void CloseCurrentProject()
    {
        if (ActiveProject is null)
            throw new StudioException("目前沒有開啟中的專案。");

        var closing = ActiveProject;
        _opened.Remove(closing.RootPath);
        ActiveProject = _opened.Values.LastOrDefault();
        PersistOpenedProjects();
    }

    public void CloseAllProjects()
    {
        _opened.Clear();
        ActiveProject = null;
        PersistOpenedProjects();
    }

    public string RenameActiveProject(string newDisplayName)
    {
        var project = RequireActiveProject();
        var oldPath = project.RootPath;
        var newPath = _projects.Rename(project, newDisplayName);

        _opened.Remove(oldPath);
        var reopened = _projects.Peek(newPath);
        // 重新命名不應觸發待回退套用，因此用 Peek 後手動放回工作階段。
            var tracked = new OpenProjectState
            {
                RootPath = newPath,
                Document = reopened.Document,
                Catalog = reopened.Catalog,
                Tags = reopened.Tags,
                Flow = reopened.Flow,
                PendingRollback = reopened.PendingRollback
            };
        _opened[newPath] = tracked;
        ActiveProject = tracked;

        if (WorkspaceRoot is not null && Workspace is not null)
        {
            var oldRelative = Path.GetRelativePath(WorkspaceRoot, oldPath).Replace('\\', '/');
            var newRelative = Path.GetRelativePath(WorkspaceRoot, newPath).Replace('\\', '/');
            var item = Workspace.Projects.FirstOrDefault(p =>
                string.Equals(p.Id, tracked.Document.Id, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.RelativePath.Replace('\\', '/'), oldRelative, StringComparison.OrdinalIgnoreCase));
            if (item is not null)
            {
                item.RelativePath = newRelative;
                item.DisplayName = tracked.Document.Name;
                _workspaces.Save(WorkspaceRoot, Workspace);
            }
        }

        _recent.UpdatePath(oldPath, newPath, tracked.Document.Name);
        PersistOpenedProjects();
        return newPath;
    }

    public void UpdateActiveProjectNotes(string? notes)
    {
        _projects.UpdateNotes(RequireActiveProject(), notes);
    }

    public ProjectInfo GetActiveProjectInfo()
    {
        return _projects.GetInfo(RequireActiveProject().RootPath);
    }

    public ProjectRefreshResult RefreshActiveProject()
    {
        var project = RequireActiveProject();
        return _projects.Refresh(project);
    }

    public void DeleteActiveProject(string confirmationName)
    {
        var project = RequireActiveProject();
        var id = project.Document.Id;
        var path = project.RootPath;
        _projects.Delete(path, confirmationName);
        _opened.Remove(path);
        ActiveProject = _opened.Values.LastOrDefault();
        _recent.Remove(path);

        if (WorkspaceRoot is not null && Workspace is not null)
            _workspaces.UnregisterProject(WorkspaceRoot, Workspace, id);

        PersistOpenedProjects();
    }

    public ImageImportResult ImportImages(IEnumerable<string> paths, ImportConflictPolicy policy = ImportConflictPolicy.Rename)
    {
        return _imports.ImportFiles(RequireActiveProject(), paths, policy);
    }

    public ImageImportResult ImportFolder(string folderPath, ImportConflictPolicy policy = ImportConflictPolicy.Rename)
    {
        return _imports.ImportFolder(RequireActiveProject(), folderPath, policy);
    }

    public VersionDocument SaveActiveProjectVersion(string versionName, string? notes = null)
    {
        return _versions.SaveCurrent(RequireActiveProject(), versionName, notes);
    }

    public RollbackRequestResult RollbackActiveProject(string versionId)
    {
        return _versions.RequestRollback(RequireActiveProject(), versionId);
    }

    public RollbackRequestResult RollbackActiveProjectToLatest()
    {
        return _versions.RequestRollbackToLatest(RequireActiveProject());
    }

    /// <summary>
    /// 關閉並重新開啟目前專案。若先前已要求回退，此時才會套用快照。
    /// </summary>
    public OpenProjectState ReopenActiveProject()
    {
        var project = RequireActiveProject();
        var path = project.RootPath;
        _opened.Remove(path);
        if (ReferenceEquals(ActiveProject, project))
            ActiveProject = null;
        return OpenProject(path);
    }

    public IReadOnlyList<VersionListItem> ListActiveProjectVersions()
    {
        return _versions.List(RequireActiveProject().RootPath);
    }

    public void UpdateActiveProjectVersion(string versionId, string newName, string? notes)
    {
        _versions.UpdateMetadata(RequireActiveProject().RootPath, versionId, newName, notes);
    }

    public void DeleteActiveProjectVersion(string versionId, string confirmationName)
    {
        _versions.Delete(RequireActiveProject().RootPath, versionId, confirmationName);
    }

    public CleanupScanResult ScanActiveProjectCleanup()
    {
        return _cleanup.ScanRebuildableFiles(RequireActiveProject().RootPath);
    }

    public CleanupResult CleanupActiveProject()
    {
        return _cleanup.CleanupRebuildableFiles(RequireActiveProject().RootPath);
    }

    public void SaveActiveProjectCatalog()
    {
        var project = RequireActiveProject();
        CatalogNormalizer.NormalizeCatalog(project.Catalog, project.Tags);
        _projects.SaveCatalog(project.RootPath, project.Catalog);
    }

    /// <summary>
    /// 把目前作用中專案的流程圖寫回 flow.vzflow.json。
    /// </summary>
    public void SaveActiveProjectFlow()
    {
        var project = RequireActiveProject();
        _flows.Save(project.RootPath, project.Flow);
        _viewConverters.SyncWithFlow(project);
        _segmentations.SyncWithFlow(project);
        _training.SyncWithFlow(project);
        _detections.SyncWithFlow(project);
        _classifications.SyncWithFlow(project);
        _detectionTraining.SyncWithFlow(project);
        _classificationTraining.SyncWithFlow(project);
        _locations.SyncWithFlow(project);
        _geomMatches.SyncWithFlow(project);
        _assemblies.SyncWithFlow(project);
        _ocrs.SyncWithFlow(project);
        _locationTraining.SyncWithFlow(project);
        _ocrTraining.SyncWithFlow(project);
        _unsuperSegs.SyncWithFlow(project);
        _unsuperClses.SyncWithFlow(project);
        _elLightweight.SyncWithFlow(project);
        _unsuperSegTraining.SyncWithFlow(project);
        _unsuperClsTraining.SyncWithFlow(project);
        _vlmDetections.SyncWithFlow(project);
        _vlmTraining.SyncWithFlow(project);
        _judgments.SyncWithFlow(project);
        _visionTools.SyncWithFlow(project);
        Judgment.JudgmentFunctionLibrary.SaveProjectSnapshot(project.RootPath, _judgmentFunctions.LoadShared());
    }

    public Task<string?> UpdateActiveProjectThumbnailAsync(
        IProjectThumbnailWriter writer,
        string? imageId = null,
        CancellationToken cancellationToken = default)
    {
        return _projects.UpdateThumbnailAsync(RequireActiveProject(), writer, imageId, cancellationToken);
    }

    public IReadOnlyList<RecentProjectEntry> ListRecentProjects(bool keepMissing = false) =>
        _recent.List(keepMissing);

    public bool HasPendingRollback =>
        ActiveProject is not null && File.Exists(Path.Combine(ActiveProject.RootPath, Format.StudioFormat.PendingRollbackFileName));

    private void AttachWorkspace(string root, WorkspaceDocument document)
    {
        WorkspaceRoot = root;
        Workspace = document;
        WorkspaceSettings = _workspaces.LoadSettings(root);
        _hardware.Load(root);
    }

    private void RememberRecent(OpenProjectState project)
    {
        _recent.Remember(project.Document.Id, project.Document.Name, project.RootPath);
    }

    private void PersistOpenedProjects()
    {
        if (WorkspaceRoot is null || WorkspaceSettings is null)
            return;

        WorkspaceSettings.OpenedProjectIds = _opened.Values.Select(p => p.Document.Id).ToList();
        WorkspaceSettings.LastActiveProjectId = ActiveProject?.Document.Id;
        _workspaces.SaveSettings(WorkspaceRoot, WorkspaceSettings);
    }

    private void EnsureWorkspace()
    {
        if (WorkspaceRoot is null || Workspace is null)
            throw new StudioException("目前尚未載入工作區。");
    }

    private OpenProjectState RequireActiveProject()
    {
        return ActiveProject ?? throw new StudioException("目前沒有開啟中的專案。");
    }
}
