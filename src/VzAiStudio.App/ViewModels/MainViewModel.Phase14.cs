using System.Windows.Input;
using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Classification;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Factory;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.App.ViewModels;

public sealed partial class MainViewModel
{
    private bool _factoryMode;
    private bool _showAdvancedParameters;
    private bool _windowLayoutLoaded;
    private bool _showLiveLogPanel;
    private double _liveLogPanelHeight = VzAiStudio.Core.Services.StudioLogLiveLimits.DefaultPanelHeight;
    private bool _liveLogPreferencesLoaded;

    public event Action? RequestOpenFactoryMode;
    public event Action? RequestExportReport;
    public event Action? RequestDataPackage;
    public event Action? RequestAnnotationConvert;
    public event Action? RequestThirdPartyImport;
    public event Action? RequestLabelmeExport;
    public event Action? RequestAnnotationInterchange;
    public event Action? RequestExternalLabelingExport;
    public event Action? RequestExternalLabelingImport;
    public event Action? RequestTrainingQueue;
    public event Action? RequestModelExport;
    public event Action? RequestModelInsight;
    public event Action? RequestHardwareSettings;
    public event Action? RequestPreferences;
    public event Action? RequestCleanupScan;
    public event Action? RequestDeviceWidget;
    public event Action? RequestLogViewer;
    public event Action? RequestParameterPreview;
    public event Action? RequestOpenLocalHelp;
    public event Action? RequestSampleProject;

    public ICommand ToggleFactoryModeCommand { get; private set; } = null!;
    public ICommand ExportReportCommand { get; private set; } = null!;
    public ICommand DataPackageCommand { get; private set; } = null!;
    public ICommand AnnotationConvertCommand { get; private set; } = null!;
    public ICommand ThirdPartyImportCommand { get; private set; } = null!;
    public ICommand LabelmeExportCommand { get; private set; } = null!;
    public ICommand AnnotationInterchangeCommand { get; private set; } = null!;
    public ICommand ExternalLabelingExportCommand { get; private set; } = null!;
    public ICommand ExternalLabelingImportCommand { get; private set; } = null!;
    public ICommand TrainingQueueCommand { get; private set; } = null!;
    public ICommand InferAllImagesCommand { get; private set; } = null!;
    public ICommand InferNewImagesCommand { get; private set; } = null!;
    public ICommand ModelExportCommand { get; private set; } = null!;
    public ICommand ModelInsightCommand { get; private set; } = null!;
    public ICommand HardwareSettingsCommand { get; private set; } = null!;
    public ICommand PreferencesCommand { get; private set; } = null!;
    public ICommand DeviceWidgetCommand { get; private set; } = null!;
    public ICommand LogViewerCommand { get; private set; } = null!;
    public ICommand ToggleLiveLogPanelCommand { get; private set; } = null!;
    public ICommand ParameterPreviewCommand { get; private set; } = null!;
    public ICommand SaveProjectCommand { get; private set; } = null!;
    public ICommand SendToFactoryCommand { get; private set; } = null!;
    public ICommand OpenLocalManualCommand { get; private set; } = null!;
    public ICommand SampleProjectCommand { get; private set; } = null!;
    public ICommand SecondaryDevCommand { get; private set; } = null!;

    public bool FactoryMode
    {
        get => _factoryMode;
        private set
        {
            if (SetProperty(ref _factoryMode, value))
            {
                OnPropertyChanged(nameof(WindowTitle));
                OnPropertyChanged(nameof(FactoryModeLabel));
            }
        }
    }

    public string FactoryModeLabel => FactoryMode ? "切回常規模式" : "工廠模式";

    public string WindowTitle
    {
        get
        {
            // 標題列同步顯示目前工程名稱，切換工程時會一起更新。
            var baseTitle = StudioProductVersion.DisplayName(typeof(MainViewModel).Assembly);
            if (FactoryMode)
                baseTitle += "〔工廠模式〕";
            return _session.ActiveProject is null
                ? $"{baseTitle} — 未開啟工程"
                : $"{baseTitle} — {_session.ActiveProject.Document.Name}";
        }
    }

    public bool ShowAdvancedParameters
    {
        get => _showAdvancedParameters;
        set
        {
            if (SetProperty(ref _showAdvancedParameters, value))
                PersistWindowLayout();
        }
    }

    /// <summary>主視窗下方即時記錄面板是否開啟。寫入偏好設定，下次啟動還原。</summary>
    public bool ShowLiveLogPanel
    {
        get => _showLiveLogPanel;
        set
        {
            if (SetProperty(ref _showLiveLogPanel, value))
                PersistLiveLogPreferences();
        }
    }

    /// <summary>即時記錄面板高度（像素）。拖曳分隔列後寫入偏好設定。</summary>
    public double LiveLogPanelHeight
    {
        get => _liveLogPanelHeight;
        set
        {
            var clamped = VzAiStudio.Core.Services.StudioLogLiveLimits.ClampPanelHeight(value);
            if (SetProperty(ref _liveLogPanelHeight, clamped))
                PersistLiveLogPreferences();
        }
    }

    public void InitializePhase14()
    {
        LoadWindowLayout();
        ToggleFactoryModeCommand = new RelayCommand(ToggleFactoryMode, () => HasOpenProject);
        ExportReportCommand = new RelayCommand(() => RequestExportReport?.Invoke(), () => HasOpenProject);
        DataPackageCommand = new RelayCommand(() => RequestDataPackage?.Invoke(), () => HasOpenProject);
        AnnotationConvertCommand = new RelayCommand(() => RequestAnnotationConvert?.Invoke(), () => HasOpenProject);
        ThirdPartyImportCommand = new RelayCommand(() => RequestThirdPartyImport?.Invoke(), () => HasOpenProject);
        LabelmeExportCommand = new RelayCommand(() => RequestLabelmeExport?.Invoke(), () => HasOpenProject);
        AnnotationInterchangeCommand = new RelayCommand(() => RequestAnnotationInterchange?.Invoke(), () => HasOpenProject);
        ExternalLabelingExportCommand = new RelayCommand(() => RequestExternalLabelingExport?.Invoke(), () => HasOpenProject);
        ExternalLabelingImportCommand = new RelayCommand(() => RequestExternalLabelingImport?.Invoke(), () => HasOpenProject);
        TrainingQueueCommand = new RelayCommand(() => RequestTrainingQueue?.Invoke());
        InferAllImagesCommand = new RelayCommand(() => RunBatchInfer(onlyNew: false), () => HasOpenProject);
        InferNewImagesCommand = new RelayCommand(() => RunBatchInfer(onlyNew: true), () => HasOpenProject);
        ModelExportCommand = new RelayCommand(() => RequestModelExport?.Invoke(), () => HasOpenProject);
        ModelInsightCommand = new RelayCommand(() => RequestModelInsight?.Invoke(), () => HasOpenProject);
        HardwareSettingsCommand = new RelayCommand(() => RequestHardwareSettings?.Invoke());
        PreferencesCommand = new RelayCommand(() => RequestPreferences?.Invoke());
        DeviceWidgetCommand = new RelayCommand(() => RequestDeviceWidget?.Invoke());
        LogViewerCommand = new RelayCommand(() => RequestLogViewer?.Invoke());
        ToggleLiveLogPanelCommand = new RelayCommand(() => ShowLiveLogPanel = !ShowLiveLogPanel);
        LoadLiveLogPreferences();
        ParameterPreviewCommand = new RelayCommand(() => RequestParameterPreview?.Invoke());
        SaveProjectCommand = new RelayCommand(SaveCurrentProject, () => HasOpenProject);
        SendToFactoryCommand = new RelayCommand(SendSelectionToFactory, () => HasOpenProject);
        OpenLocalManualCommand = new RelayCommand(() => RequestOpenLocalHelp?.Invoke());
        SampleProjectCommand = new RelayCommand(() => RequestSampleProject?.Invoke());
        SecondaryDevCommand = new RelayCommand(() => RequestSecondaryDev?.Invoke());
        CleanupProjectCommand = new RelayCommand(() => RequestCleanupScan?.Invoke(), () => HasOpenProject);

        ShowCrosshair = _showCrosshair;
        PersistWindowLayout();
        _windowLayoutLoaded = true;
        InitializePhase15();
    }

    public void GuardAnnotation()
    {
        FactoryModeService.EnsureNotAnnotating(FactoryMode);
    }

    private void ToggleFactoryMode()
    {
        if (!HasOpenProject)
        {
            RequestShowError?.Invoke("工廠模式", "請先開啟專案。");
            return;
        }

        if (FactoryMode)
        {
            FactoryMode = false;
            StatusMessage = "已切回常規模式。";
            return;
        }

        FactoryMode = true;
        RequestOpenFactoryMode?.Invoke();
        StatusMessage = "已進入工廠模式。此模式只做驗證，禁止標注。";
    }

    private void SendSelectionToFactory()
    {
        if (!HasOpenProject) return;
        var ids = _selectedGalleryImages.Count > 0
            ? _selectedGalleryImages.Select(i => i.ProjectImageId).Where(id => !string.IsNullOrWhiteSpace(id)).Cast<string>().ToList()
            : SelectedImage?.ProjectImageId is string one ? [one] : [];
        if (ids.Count == 0)
        {
            RequestShowError?.Invoke("送入工廠模式", "請先在圖庫選取影像。");
            return;
        }

        var imported = _session.Factory.ImportFromRegularInput(_session.ActiveProject!, ids);
        FactoryMode = true;
        RequestOpenFactoryMode?.Invoke();
        StatusMessage = $"已送入工廠模式 {imported.Count} 張影像。";
    }

    private void SaveCurrentProject()
    {
        RunStudio(() =>
        {
            _session.SaveActiveProjectFlow();
            _session.SaveActiveProjectCatalog();
            PersistWindowLayout();
            StatusMessage = "已儲存目前專案。";
            _session.Logs.Write("資訊", "已儲存目前專案。");
        });
    }

    private async void RunBatchInfer(bool onlyNew)
    {
        if (!HasOpenProject) return;
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        var node = ResolveCurrentModule();
        if (node is null)
        {
            RequestShowError?.Invoke("一鍵推理", "請先選取一個演算法模組。");
            return;
        }

        var plan = onlyNew
            ? BatchInferenceService.PlanNewOnly(_session.ActiveProject!, node.Id, node.TypeId)
            : BatchInferenceService.PlanAll(_session.ActiveProject!, node.Id);
        if (plan.Targets.Count == 0)
        {
            RequestShowNotice?.Invoke("一鍵推理", onlyNew
                ? $"沒有尚未推理的新增影像。已略過 {plan.SkippedAlreadyInferred} 張。"
                : "目前沒有可推理的影像。");
            return;
        }

        string opName = onlyNew ? "一鍵推理新增影像" : "一鍵推理所有影像";
        if (!hub.TryBegin(opName, "正在準備" + opName + "…", out var token))
        {
            StatusMessage = "已有長時間作業執行中，請等待完成或先按「停止」。";
            return;
        }

        var project = _session.ActiveProject!;
        var targets = plan.Targets.ToList();
        int total = targets.Count;
        int ok = 0, fail = 0, done = 0;
        string outcome = "完成";
        try
        {
            await Task.Run(() =>
            {
                _session.Training.PreloadRfDetrSeg(project, node.Id, _session.Training.LoadThresholdsOrDefault(project.RootPath, node.Id));
                foreach (var image in targets)
                {
                    if (token.IsCancellationRequested)
                        break;
                    done++;
                    hub.Report($"正在推理 影像 {done}/{total}：{image.FileName}", done - 1, total, $"影像 {done}/{total}");
                    if (InferOneImage(node, image, project)) ok++;
                    else fail++;
                    hub.Report($"正在推理 影像 {done}/{total}：{image.FileName}", done, total, $"影像 {done}/{total}");
                }
            });

            if (token.IsCancellationRequested)
            {
                outcome = "已停止";
                StatusMessage = $"{opName}已停止：已處理 {ok + fail}/{total} 張（成功 {ok}、失敗 {fail}）。已完成的推理結果都已保存。";
            }
            else
            {
                StatusMessage = onlyNew
                    ? $"一鍵推理新增影像完成：成功 {ok}、失敗 {fail}、略過已推理 {plan.SkippedAlreadyInferred}。"
                    : $"一鍵推理所有影像完成：成功 {ok}、失敗 {fail}。";
            }
        }
        catch (Exception ex)
        {
            outcome = "失敗";
            _session.Logs.Error("一鍵推理", "一鍵推理發生例外：" + ex.Message, ex);
            StatusMessage = "一鍵推理失敗：" + ex.Message;
        }
        finally
        {
            hub.Finish(outcome, StatusMessage);
        }
    }

    private bool InferOneImage(FlowNodeRecord node, ProjectImageRecord image, OpenProjectState? capturedProject = null)
    {
        try
        {
            var project = capturedProject ?? _session.ActiveProject!;
            var path = VzAiStudio.Core.Services.ProjectService.ResolveImagePath(project.RootPath, image);
            if (!System.IO.File.Exists(path))
                return false;
            // 交由 Core 一鍵推理流程：先把影像檔解碼成 RGB 緩衝區、依上游已套用「視圖轉換」裁切，
            // 推理成功時寫入該影像的推理快取，供標注視窗「保存測試結果為標注」讀回。
            var result = new VzAiStudio.Core.Inference.OneClickInferenceService(_session).InferImage(project, node, image);
            if (!result.Success)
                _session.Logs.Write("警告", $"一鍵推理失敗（{node.DisplayName}／{image.FileName}）：{result.Message}");
            return result.Success;
        }
        catch (Exception ex)
        {
            _session.Logs.Write("錯誤", "一鍵推理失敗：" + ex.Message);
            return false;
        }
    }

    private FlowNodeRecord? ResolveCurrentModule()
    {
        if (!string.IsNullOrWhiteSpace(_flowEditor.SelectedNodeId))
        {
            var selected = FlowGraph.FindNode(_flowEditor.Document, _flowEditor.SelectedNodeId);
            if (selected is not null &&
                selected.TypeId is not ToolRegistry.InputTypeId and not ToolRegistry.ViewConverterTypeId)
                return selected;
        }

        return _flowEditor.Document.Nodes.FirstOrDefault(n =>
            n.TypeId is not ToolRegistry.InputTypeId and not ToolRegistry.ViewConverterTypeId);
    }

    private void LoadWindowLayout()
    {
        var layout = _session.Preferences.LoadWindowLayout();
        _showCrosshair = layout.ShowCrosshair;
        _showCoordinates = layout.ShowCoordinates;
        _showRulers = layout.ShowRulers;
        _showGuideLines = layout.ShowGuideLines;
        _showImageInfoBar = layout.ShowImageInfoBar;
        _showOkNgBadge = layout.ShowOkNgBadge;
        _showAdvancedParameters = layout.ShowAdvancedParameters;
        OnPropertyChanged(nameof(ShowCrosshair));
        OnPropertyChanged(nameof(ShowCoordinates));
        OnPropertyChanged(nameof(ShowRulers));
        OnPropertyChanged(nameof(ShowGuideLines));
        OnPropertyChanged(nameof(ShowImageInfoBar));
        OnPropertyChanged(nameof(ShowOkNgBadge));
        OnPropertyChanged(nameof(ShowAdvancedParameters));
        OnPropertyChanged(nameof(WindowTitle));
    }

    public void PersistWindowLayout()
    {
        if (!_windowLayoutLoaded && _session is null)
            return;
        _session.Preferences.SaveWindowLayout(new WindowLayoutSettingsDocument
        {
            ShowCrosshair = ShowCrosshair,
            ShowCoordinates = ShowCoordinates,
            ShowRulers = ShowRulers,
            ShowGuideLines = ShowGuideLines,
            ShowImageInfoBar = ShowImageInfoBar,
            ShowOkNgBadge = ShowOkNgBadge,
            ShowAdvancedParameters = ShowAdvancedParameters
        });
    }

    private void LoadLiveLogPreferences()
    {
        var pref = _session.Preferences.LoadPreferences();
        _showLiveLogPanel = pref.ShowLiveLogPanel;
        _liveLogPanelHeight = VzAiStudio.Core.Services.StudioLogLiveLimits.ClampPanelHeight(pref.LiveLogPanelHeight);
        _liveLogPreferencesLoaded = true;
        OnPropertyChanged(nameof(ShowLiveLogPanel));
        OnPropertyChanged(nameof(LiveLogPanelHeight));
    }

    private void PersistLiveLogPreferences()
    {
        if (!_liveLogPreferencesLoaded)
            return;
        var pref = _session.Preferences.LoadPreferences();
        pref.ShowLiveLogPanel = _showLiveLogPanel;
        pref.LiveLogPanelHeight = _liveLogPanelHeight;
        _session.Preferences.SavePreferences(pref);
    }
}
