using System.Windows.Input;
using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Classification;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Factory;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.App.ViewModels;

public sealed partial class MainViewModel
{
    private bool _factoryMode;
    private bool _showAdvancedParameters;
    private bool _windowLayoutLoaded;

    public event Action? RequestOpenFactoryMode;
    public event Action? RequestExportReport;
    public event Action? RequestDataPackage;
    public event Action? RequestAnnotationConvert;
    public event Action? RequestThirdPartyImport;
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
    public ICommand TrainingQueueCommand { get; private set; } = null!;
    public ICommand InferAllImagesCommand { get; private set; } = null!;
    public ICommand InferNewImagesCommand { get; private set; } = null!;
    public ICommand ModelExportCommand { get; private set; } = null!;
    public ICommand ModelInsightCommand { get; private set; } = null!;
    public ICommand HardwareSettingsCommand { get; private set; } = null!;
    public ICommand PreferencesCommand { get; private set; } = null!;
    public ICommand DeviceWidgetCommand { get; private set; } = null!;
    public ICommand LogViewerCommand { get; private set; } = null!;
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
            var baseTitle = FactoryMode
                ? "VzAiStudio — 工業視覺工作站（第 15 階段：二次開發 SDK）〔工廠模式〕"
                : "VzAiStudio — 工業視覺工作站（第 15 階段：二次開發 SDK）";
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

    public void InitializePhase14()
    {
        LoadWindowLayout();
        ToggleFactoryModeCommand = new RelayCommand(ToggleFactoryMode, () => HasOpenProject);
        ExportReportCommand = new RelayCommand(() => RequestExportReport?.Invoke(), () => HasOpenProject);
        DataPackageCommand = new RelayCommand(() => RequestDataPackage?.Invoke(), () => HasOpenProject);
        AnnotationConvertCommand = new RelayCommand(() => RequestAnnotationConvert?.Invoke(), () => HasOpenProject);
        ThirdPartyImportCommand = new RelayCommand(() => RequestThirdPartyImport?.Invoke(), () => HasOpenProject);
        TrainingQueueCommand = new RelayCommand(() => RequestTrainingQueue?.Invoke());
        InferAllImagesCommand = new RelayCommand(() => RunBatchInfer(onlyNew: false), () => HasOpenProject);
        InferNewImagesCommand = new RelayCommand(() => RunBatchInfer(onlyNew: true), () => HasOpenProject);
        ModelExportCommand = new RelayCommand(() => RequestModelExport?.Invoke(), () => HasOpenProject);
        ModelInsightCommand = new RelayCommand(() => RequestModelInsight?.Invoke(), () => HasOpenProject);
        HardwareSettingsCommand = new RelayCommand(() => RequestHardwareSettings?.Invoke());
        PreferencesCommand = new RelayCommand(() => RequestPreferences?.Invoke());
        DeviceWidgetCommand = new RelayCommand(() => RequestDeviceWidget?.Invoke());
        LogViewerCommand = new RelayCommand(() => RequestLogViewer?.Invoke());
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

    private void RunBatchInfer(bool onlyNew)
    {
        if (!HasOpenProject) return;
        var node = ResolveCurrentModule();
        if (node is null)
        {
            RequestShowError?.Invoke("一鍵推理", "請先選取一個演算法模組。");
            return;
        }

        var plan = onlyNew
            ? BatchInferenceService.PlanNewOnly(_session.ActiveProject!, node.Id, node.TypeId)
            : BatchInferenceService.PlanAll(_session.ActiveProject!);
        if (plan.Targets.Count == 0)
        {
            RequestShowNotice?.Invoke("一鍵推理", onlyNew
                ? $"沒有尚未推理的新增影像。已略過 {plan.SkippedAlreadyInferred} 張。"
                : "目前沒有可推理的影像。");
            return;
        }

        int ok = 0, fail = 0;
        foreach (var image in plan.Targets)
        {
            var result = InferOneImage(node, image);
            if (result) ok++;
            else fail++;
        }

        StatusMessage = onlyNew
            ? $"一鍵推理新增影像完成：成功 {ok}、失敗 {fail}、略過已推理 {plan.SkippedAlreadyInferred}。"
            : $"一鍵推理所有影像完成：成功 {ok}、失敗 {fail}。";
        RequestShowInfo?.Invoke("一鍵推理", StatusMessage + "\n失敗通常是尚未訓練模型或原生引擎未就緒，不會假裝成功。");
    }

    private bool InferOneImage(FlowNodeRecord node, ProjectImageRecord image)
    {
        try
        {
            var path = System.IO.Path.Combine(_session.ActiveProject!.RootPath, image.RelativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
            if (!System.IO.File.Exists(path))
                return false;
            var bytes = System.IO.File.ReadAllBytes(path);
            int w = Math.Max(1, image.Width);
            int h = Math.Max(1, image.Height);
            // 無合法解碼時仍把原始位元組交給模組；失敗由各服務誠實回報。
            NativeCallResult result = node.TypeId switch
            {
                "segment" => _session.Training.InferImage(_session.ActiveProject, node.Id, image.Id, bytes, w, h, 3, new SegmentationInferConfig()),
                "detection" => _session.DetectionTraining.InferImage(_session.ActiveProject, node.Id, image.Id, bytes, w, h, 3, new DetectionInferConfig()),
                "classify" => _session.ClassificationTraining.InferImage(_session.ActiveProject, node.Id, image.Id, bytes, w, h, 3, new ClassificationInferConfig()),
                "location" or "assembly-check" => _session.LocationTraining.Infer(_session.ActiveProject.RootPath, node.Id, new LocationTrainConfig(), new LocationInferConfig(), bytes, w, h, 3),
                "ocr" => _session.OcrTraining.Infer(_session.ActiveProject.RootPath, node.Id, new OcrTrainConfig(), new OcrInferConfig(), bytes, w, h, 3),
                "unsuper-segment" => _session.UnsuperSegTraining.InferImage(_session.ActiveProject, node.Id, image.Id, bytes, w, h, 3, new UnsupervisedSegInferConfig()),
                "unsuper-classify" => _session.UnsuperClsTraining.InferImage(_session.ActiveProject, node.Id, image.Id, bytes, w, h, 3, new UnsupervisedClsInferConfig()),
                _ => new NativeCallResult { Success = false, Message = $"模組 {node.DisplayName} 目前以工作區推理為準，一鍵推理會誠實略過未接線類型。" }
            };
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
}
