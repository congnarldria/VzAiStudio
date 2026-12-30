using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;
using VzAiStudio.Core.VlmDetection;

namespace VzAiStudio.App.ViewModels;

/// <summary>第 13 階段 VLM 檢測工作區：標注、雙軌推理、過濾重算、評估與本機微調。</summary>
public sealed partial class VlmDetectionViewModel : ViewModelBase
{
    private readonly StudioSession _session;
    private readonly string _nodeId;
    private readonly ImageLoaderService _loader = new();
    private readonly VlmAnnotationDocument _document;
    private VlmEditorState _editor;
    private BitmapSource? _sourceBitmap;
    private RgbImageBuffer? _sourceRgb;
    private BitmapSource? _currentBitmap;
    private VlmImageItem? _selectedImage;
    private ModuleViewTarget? _selectedView;
    private bool _suppressViewSwitch;
    private string _upstreamNote = "";
    private VlmLabelItem? _selectedLabel;
    private string _statusText = "就緒";
    private string _nodeTitle = "VLM 檢測";
    private string _honestyText = "";
    private string _newLabelName = "新類別";
    private string _newLabelColor = "#3B9EFF";
    private string _selectedPrompt = "";
    private string _baseUrl = "";
    private string _modelName = "";
    private string _timeoutSeconds = "60";
    private string _apiKeyEnv = "VZ_VLM_API_KEY";
    private string _backend = "OpenAiCompatible";
    private string _inferSize = "512";
    private string _deviceMode = "Auto";
    private string _nmsIou = "0.5";
    private string _minArea = "0";
    private string _maxArea = "1000000000000";
    private string _minAspect = "0";
    private string _maxAspect = "100";
    private string _topN = "100";
    private string _evalIou = "0.5";
    private string _classScore = "0.3";
    private string _architecture = "Simple";
    private string _epochs = "8";
    private string _inheritPath = "";
    private string _evalSummary = "尚未評估。";
    private string _curveSummary = "尚未訓練。";
    private bool _busy;
    private List<VlmBox> _predictions = [];

    public VlmDetectionViewModel(StudioSession session, string nodeId)
    {
        _session = session;
        _nodeId = nodeId;
        var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        _document = session.VlmDetections.LoadOrCreate(project, nodeId);
        _editor = new VlmEditorState(1, 1, _document.Palette);
        var node = FlowGraph.FindNode(project.Flow, nodeId);
        NodeTitle = (node?.DisplayName ?? "VLM 檢測") + " — VLM 檢測工作區";
        var settings = session.VlmTraining.LoadEndpointSettings();
        _baseUrl = settings.BaseUrl;
        _modelName = settings.ModelName;
        _timeoutSeconds = settings.TimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        _apiKeyEnv = settings.ApiKeyEnvironmentVariable;
        var infer = session.VlmTraining.LoadThresholdsOrDefault(project.RootPath, nodeId);
        VlmTrainingService.EnsureClassFilters(infer, _document.Palette);
        _backend = infer.Backend.ToString();
        _inferSize = infer.InferSize.ToString(CultureInfo.InvariantCulture);
        _deviceMode = infer.DeviceMode.ToString();
        _nmsIou = infer.NmsIou.ToString(CultureInfo.InvariantCulture);
        _minArea = infer.MinArea.ToString(CultureInfo.InvariantCulture);
        _maxArea = infer.MaxArea.ToString(CultureInfo.InvariantCulture);
        _minAspect = infer.MinAspectRatio.ToString(CultureInfo.InvariantCulture);
        _maxAspect = infer.MaxAspectRatio.ToString(CultureInfo.InvariantCulture);
        _topN = infer.TopN.ToString(CultureInfo.InvariantCulture);
        _evalIou = infer.EvalIouThreshold.ToString(CultureInfo.InvariantCulture);
        UpdateHonesty();
        InitAutoSave();
        BindCommands();
        ReloadLabels();
        ReloadImages();
        if (Images.Count > 0)
            SelectedImage = Images[0];
    }

    public event Action? RequestRefresh;
    public event Action? RequestFit;
    public event Action? RequestClose;
    public event Action<string, string>? RequestNotice;

    public VlmEditorState Editor => _editor;
    public BitmapSource? CurrentBitmap => _currentBitmap;
    public IReadOnlyList<VlmBox> Predictions => _predictions;
    public VlmTool CurrentTool { get; private set; } = VlmTool.FreeBox;

    public string NodeTitle { get => _nodeTitle; set => SetProperty(ref _nodeTitle, value); }
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }
    public string HonestyText { get => _honestyText; set => SetProperty(ref _honestyText, value); }
    public string NewLabelName { get => _newLabelName; set => SetProperty(ref _newLabelName, value); }
    public string NewLabelColor { get => _newLabelColor; set => SetProperty(ref _newLabelColor, value); }
    public string SelectedPrompt { get => _selectedPrompt; set => SetProperty(ref _selectedPrompt, value); }
    public string BaseUrl { get => _baseUrl; set => SetProperty(ref _baseUrl, value); }
    public string ModelName { get => _modelName; set => SetProperty(ref _modelName, value); }
    public string TimeoutSeconds { get => _timeoutSeconds; set => SetProperty(ref _timeoutSeconds, value); }
    public string ApiKeyEnv { get => _apiKeyEnv; set => SetProperty(ref _apiKeyEnv, value); }
    public string Backend { get => _backend; set { if (SetProperty(ref _backend, value)) UpdateHonesty(); } }
    public string InferSize { get => _inferSize; set => SetProperty(ref _inferSize, value); }
    public string DeviceMode { get => _deviceMode; set => SetProperty(ref _deviceMode, value); }
    public string NmsIou { get => _nmsIou; set => SetProperty(ref _nmsIou, value); }
    public string MinArea { get => _minArea; set => SetProperty(ref _minArea, value); }
    public string MaxArea { get => _maxArea; set => SetProperty(ref _maxArea, value); }
    public string MinAspect { get => _minAspect; set => SetProperty(ref _minAspect, value); }
    public string MaxAspect { get => _maxAspect; set => SetProperty(ref _maxAspect, value); }
    public string TopN { get => _topN; set => SetProperty(ref _topN, value); }
    public string EvalIou { get => _evalIou; set => SetProperty(ref _evalIou, value); }
    public string ClassScore { get => _classScore; set => SetProperty(ref _classScore, value); }
    public string Architecture { get => _architecture; set => SetProperty(ref _architecture, value); }
    public string Epochs { get => _epochs; set => SetProperty(ref _epochs, value); }
    public string InheritPath { get => _inheritPath; set => SetProperty(ref _inheritPath, value); }
    public string EvalSummary { get => _evalSummary; set => SetProperty(ref _evalSummary, value); }
    public string CurveSummary { get => _curveSummary; set => SetProperty(ref _curveSummary, value); }

    public ObservableCollection<VlmImageItem> Images { get; } = new();
    public ObservableCollection<ModuleViewTarget> Views { get; } = new();
    public ObservableCollection<VlmLabelItem> Labels { get; } = new();
    public ObservableCollection<string> BoxList { get; } = new();
    public ObservableCollection<string> PredList { get; } = new();

    public VlmImageItem? SelectedImage
    {
        get => _selectedImage;
        set
        {
            if (SetProperty(ref _selectedImage, value) && value is not null)
                LoadImage(value);
        }
    }

    public ModuleViewTarget? SelectedView
    {
        get => _selectedView;
        set
        {
            if (SetProperty(ref _selectedView, value) && !_suppressViewSwitch && value is not null)
                SwitchView(value);
        }
    }

    public string CurrentViewId => _selectedView?.ViewId ?? ViewClipBuilder.FullViewId;

    public VlmLabelItem? SelectedLabel
    {
        get => _selectedLabel;
        set
        {
            if (SetProperty(ref _selectedLabel, value) && value is not null)
            {
                _document.Palette.SelectedLabelId = value.Id;
                SelectedPrompt = _document.Palette.Classes.FirstOrDefault(c => c.Id == value.Id)?.Prompt ?? "";
                var infer = CurrentInfer();
                ClassScore = (infer.ClassFilters.FirstOrDefault(f => f.ClassId == value.Id)?.ScoreThreshold ?? 0.3)
                    .ToString(CultureInfo.InvariantCulture);
            }
        }
    }

    public ICommand ToolCommand { get; private set; } = null!;
    public ICommand SaveCommand { get; private set; } = null!;
    public ICommand UndoCommand { get; private set; } = null!;
    public ICommand RedoCommand { get; private set; } = null!;
    public ICommand AddLabelCommand { get; private set; } = null!;
    public ICommand ApplyPromptCommand { get; private set; } = null!;
    public ICommand SaveEndpointCommand { get; private set; } = null!;
    public ICommand InferCommand { get; private set; } = null!;
    public ICommand RecalcCommand { get; private set; } = null!;
    public ICommand EvaluateCommand { get; private set; } = null!;
    public ICommand TrainCommand { get; private set; } = null!;
    public ICommand ResumeCommand { get; private set; } = null!;
    // ── 不學習區畫筆透明顏色／透明度（與分割標注共用同一個偏好設定）──
    private double _ignoreOpacity = AnnotationOverlayComposer.DefaultFillOpacity;
    private bool _ignoreOpacityLoaded;

    /// <summary>不學習區疊加填色不透明度（0.0～1.0）；0 代表透明（純外框），仍保留輪廓。</summary>
    public double IgnoreOpacity
    {
        get
        {
            EnsureIgnoreOpacityLoaded();
            return _ignoreOpacity;
        }
        set
        {
            EnsureIgnoreOpacityLoaded();
            if (SetProperty(ref _ignoreOpacity, AnnotationOverlayComposer.ClampOpacity(value)))
            {
                OnPropertyChanged(nameof(IgnoreOpacityPercentText));
                SaveIgnoreOpacity();
                RequestRefresh?.Invoke();
            }
        }
    }

    /// <summary>透明度滑桿旁的即時百分比文字。</summary>
    public string IgnoreOpacityPercentText => $"{AnnotationOverlayComposer.ToPercent(IgnoreOpacity)}%";

    /// <summary>透明度快捷按鈕：參數為百分比字串（0、25、45、75、100）。</summary>
    public ICommand SetIgnoreOpacityCommand { get; private set; } = null!;

    private void EnsureIgnoreOpacityLoaded()
    {
        if (_ignoreOpacityLoaded)
            return;
        _ignoreOpacityLoaded = true;
        try
        {
            _ignoreOpacity = AnnotationOverlayComposer.ClampOpacity(_session.Preferences.LoadPreferences().AnnotationFillOpacity);
        }
        catch
        {
            _ignoreOpacity = AnnotationOverlayComposer.DefaultFillOpacity;
        }
    }

    private void SaveIgnoreOpacity()
    {
        try
        {
            var pref = _session.Preferences.LoadPreferences();
            pref.AnnotationFillOpacity = _ignoreOpacity;
            _session.Preferences.SavePreferences(pref);
        }
        catch
        {
            // 偏好設定寫入失敗不影響標注操作。
        }
    }

    public ICommand FitCommand { get; private set; } = null!;
    public ICommand BackCommand { get; private set; } = null!;
    public ICommand SaveOkCommand { get; private set; } = null!;

    public void NotifyCanvasEdited()
    {
        AutoSave.CaptureIfChanged();
        RefreshBoxes();
        StatusText = "標注已變更。";
    }

    private void BindCommands()
    {
        ToolCommand = new RelayCommand(p =>
        {
            if (Enum.TryParse<VlmTool>(p?.ToString(), out var tool))
            {
                CurrentTool = tool;
                RequestRefresh?.Invoke();
            }
        });
        SaveCommand = new RelayCommand(() => SaveCurrent(null));
        SaveOkCommand = new RelayCommand(() => SaveCurrent(VlmImageStatus.Ok));
        UndoCommand = new RelayCommand(() => { if (_editor.Undo()) { RefreshBoxes(); RequestRefresh?.Invoke(); } });
        RedoCommand = new RelayCommand(() => { if (_editor.Redo()) { RefreshBoxes(); RequestRefresh?.Invoke(); } });
        AddLabelCommand = new RelayCommand(AddLabel);
        ApplyPromptCommand = new RelayCommand(ApplyPrompt);
        SaveEndpointCommand = new RelayCommand(SaveEndpoint);
        InferCommand = new RelayCommand(async () => await InferCurrentAsync());
        RecalcCommand = new RelayCommand(RecalcCurrent);
        EvaluateCommand = new RelayCommand(EvaluateAll);
        TrainCommand = new RelayCommand(() => Train(resume: false));
        ResumeCommand = new RelayCommand(() => Train(resume: true));
        FitCommand = new RelayCommand(() => RequestFit?.Invoke());
        SetIgnoreOpacityCommand = new RelayCommand(parameter =>
        {
            if (parameter is string text && double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double percent))
                IgnoreOpacity = AnnotationOverlayComposer.FromPercent(percent);
        });
        BackCommand = new RelayCommand(() => RequestClose?.Invoke());
    }

    private void ReloadImages()
    {
        var project = _session.ActiveProject!;
        Images.Clear();
        foreach (var img in VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId).OrderBy(i => i.DisplayIndex))
        {
            _document.Images.TryGetValue(img.Id, out var rec);
            Images.Add(new VlmImageItem
            {
                Id = img.Id,
                FileName = img.FileName,
                DisplayText = $"{img.FileName}  [{StatusName(rec?.Status ?? VlmImageStatus.Unlabeled)}]"
            });
        }
    }

    private void ReloadLabels()
    {
        Labels.Clear();
        foreach (var cls in _document.Palette.Classes)
        {
            Labels.Add(new VlmLabelItem
            {
                Id = cls.Id,
                DisplayText = $"{cls.Name}  {cls.Color}  {(string.IsNullOrWhiteSpace(cls.Prompt) ? "（無提示詞）" : cls.Prompt)}"
            });
        }

        SelectedLabel = Labels.FirstOrDefault(l => l.Id == _document.Palette.SelectedLabelId) ?? Labels.FirstOrDefault();
    }

    private void LoadImage(VlmImageItem item)
    {
        AutoSave.TryFlush();
        var project = _session.ActiveProject!;
        var record = project.Catalog.Images.First(i => i.Id == item.Id);
        var path = ProjectService.ResolveImagePath(project.RootPath, record);
        _sourceBitmap = _loader.LoadFullImage(path);
        _sourceRgb = RgbImageBufferConverter.FromBitmap(_sourceBitmap);

        IEnumerable<string>? storedViews = _document.Images.TryGetValue(item.Id, out var imgRec)
            ? imgRec.Views.Values.Where(v => v.Boxes.Count > 0 || v.HasIgnore).Select(v => v.ViewId)
            : null;
        var (choices, preferred, resolution) = UpstreamViewResolver.BuildViewChoices(
            project.Flow, _nodeId, item.Id,
            vcId => _session.ViewConverters.PeekOrDefault(project.RootPath, vcId),
            storedViews);
        _upstreamNote = resolution.HasUpstream ? resolution.StatusNote : "";

        Views.Clear();
        foreach (var c in choices)
            Views.Add(c);
        _suppressViewSwitch = true;
        try { SelectedView = preferred; }
        finally { _suppressViewSwitch = false; }

        SwitchView(preferred);
    }

    private void SwitchView(ModuleViewTarget target)
    {
        AutoSave.TryFlush();
        var project = _session.ActiveProject!;
        if (_sourceBitmap is null || _sourceRgb is null || SelectedImage is null)
            return;

        _currentBitmap = target.View is null
            ? _sourceBitmap
            : RgbImageBufferConverter.ToBitmap(ViewImageCropper.Crop(_sourceRgb, target.View));
        OnPropertyChanged(nameof(CurrentBitmap));

        int w = _currentBitmap.PixelWidth;
        int h = _currentBitmap.PixelHeight;
        _editor = new VlmEditorState(w, h, _document.Palette);
        var boxes = _session.VlmDetections.LoadBoxes(project.RootPath, _nodeId, SelectedImage.Id, target.ViewId);
        var ignore = _session.VlmDetections.LoadIgnore(project.RootPath, _nodeId, SelectedImage.Id, target.ViewId, w, h);
        _editor.Load(boxes, ignore);
        AttachAutoSave(project.RootPath, SelectedImage.Id, target.ViewId);
        var cacheId = Views.Count(v => v.View is not null) > 1
            ? UpstreamViewResolver.MakeSampleId(SelectedImage.Id, target.ViewId)
            : SelectedImage.Id;
        TryShowCachedPredictions(cacheId);
        RefreshBoxes();
        StatusText = string.IsNullOrEmpty(_upstreamNote)
            ? $"已載入 {SelectedImage.FileName}｜{target.DisplayText}（{w}×{h}）"
            : $"已載入 {SelectedImage.FileName}｜{target.DisplayText}（{w}×{h}）　{_upstreamNote}";
        RequestRefresh?.Invoke();
        RequestFit?.Invoke();
    }

    private void SaveCurrent(VlmImageStatus? status)
    {
        AutoSave.Flush();
        var project = _session.ActiveProject!;
        if (SelectedImage is null)
            return;
        _session.VlmDetections.SaveView(
            project.RootPath, _document, SelectedImage.Id, CurrentViewId,
            _editor.Width, _editor.Height, _editor.Boxes, _editor.Ignore, status);
        AutoSave.MarkCurrentAsSaved();
        ReloadImages();
        StatusText = status == VlmImageStatus.Ok ? "已保存為 OK 圖。" : "已保存 VLM 檢測標注。";
    }

    private void AddLabel()
    {
        try
        {
            VlmPaletteService.Add(_document.Palette, NewLabelName, NewLabelColor, SelectedPrompt);
            AutoSave.TryFlush();
            _session.VlmDetections.SaveDocument(_session.ActiveProject!.RootPath, _document);
            ReloadLabels();
        }
        catch (Exception ex)
        {
            RequestNotice?.Invoke("新增類別", ex.Message);
        }
    }

    private void ApplyPrompt()
    {
        if (SelectedLabel is null)
            return;
        VlmPaletteService.SetPrompt(_document.Palette, SelectedLabel.Id, SelectedPrompt);
        AutoSave.TryFlush();
        _session.VlmDetections.SaveDocument(_session.ActiveProject!.RootPath, _document);
        ReloadLabels();
        StatusText = "已更新類別文字提示詞。";
    }

    private void SaveEndpoint()
    {
        int.TryParse(TimeoutSeconds, NumberStyles.Integer, CultureInfo.InvariantCulture, out var timeout);
        _session.VlmTraining.SaveEndpointSettings(new VlmEndpointSettings
        {
            BaseUrl = BaseUrl,
            ModelName = ModelName,
            TimeoutSeconds = timeout <= 0 ? 60 : timeout,
            ApiKeyEnvironmentVariable = string.IsNullOrWhiteSpace(ApiKeyEnv) ? "VZ_VLM_API_KEY" : ApiKeyEnv
        });
        StatusText = "已保存本機 VLM 端點設定。API Key 只從環境變數讀取，不會寫入專案。";
    }

    private async Task InferCurrentAsync()
    {
        if (_busy || SelectedImage is null || _currentBitmap is null)
            return;
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        if (!hub.TryBegin("VLM 單張推理", "正在推理目前影像…", out var token))
        {
            StatusText = "已有長時間作業執行中，請等待完成或先按「停止」。";
            return;
        }
        string outcome = "完成";
        string? notice = null;
        _busy = true;
        try
        {
            AutoSave.TryFlush();
            SaveEndpoint();
            var infer = CurrentInfer();
            _session.VlmTraining.SaveThresholds(_session.ActiveProject!.RootPath, _nodeId, infer);
            var rgb = RgbImageBufferConverter.FromBitmap(_currentBitmap);
            StatusText = "正在推理…";
            var cacheId = Views.Count(v => v.View is not null) > 1
                ? UpstreamViewResolver.MakeSampleId(SelectedImage.Id, CurrentViewId)
                : SelectedImage.Id;
            // 本機後端是同步呼叫，放到背景才不會卡住畫面。
            var project = _session.ActiveProject;
            var palette = _document.Palette;
            var result = await Task.Run(() => _session.VlmTraining.InferImageAsync(project, _nodeId, cacheId, rgb, palette, infer, token), token);
            HonestyText = result.Honesty;
            if (!result.Success)
            {
                _predictions = [];
                RefreshPreds();
                RequestRefresh?.Invoke();
                outcome = "失敗";
                notice = result.Message;
                StatusText = result.Message;
                return;
            }

            _predictions = VlmFilterEngine.Apply(result.Boxes, infer);
            RefreshPreds();
            RequestRefresh?.Invoke();
            StatusText = $"{result.Message} 過濾後 {_predictions.Count} 框，耗時 {result.ElapsedMs:0} ms。";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            outcome = "已停止";
            StatusText = "VLM 推理已停止，保留先前的結果。";
        }
        catch (Exception ex)
        {
            outcome = "失敗";
            notice = ex.Message;
            StatusText = "VLM 推理失敗：" + ex.Message;
            _session.Logs.Error("VLM", StatusText, ex);
        }
        finally
        {
            _busy = false;
            hub.Finish(outcome, StatusText);
        }
        if (notice is not null) RequestNotice?.Invoke("VLM 推理失敗", notice);
    }

    private void RecalcCurrent()
    {
        if (SelectedImage is null)
            return;
        try
        {
            var infer = CurrentInfer();
            _session.VlmTraining.SaveThresholds(_session.ActiveProject!.RootPath, _nodeId, infer);
            _predictions = _session.VlmTraining.RecalcFromCache(_session.ActiveProject.RootPath, _nodeId, SelectedImage.Id, infer);
            RefreshPreds();
            RequestRefresh?.Invoke();
            StatusText = $"已依過濾參數即時重算，保留 {_predictions.Count} 框。未重跑 GPU 或 VLM API。";
        }
        catch (Exception ex)
        {
            RequestNotice?.Invoke("過濾重算", ex.Message);
        }
    }

    private const string BusyMessage = "已有長時間作業執行中，請等待完成或先按底部進度區塊旁的「停止」。";

    private async void EvaluateAll()
    {
        AutoSave.TryFlush();
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        if (_busy || !hub.TryBegin("VLM 檢測評估", "正在評估…", out var token))
        {
            StatusText = BusyMessage;
            return;
        }

        _busy = true;
        string outcome = "完成";
        string finalStatus = "評估完成。";
        _session.Logs.Info("開始評估：VLM 檢測節點 " + _nodeId);
        try
        {
            SaveCurrent(null);
            var infer = CurrentInfer();
            var project = _session.ActiveProject!;
            hub.Report("正在評估 VLM 檢測結果…", 0, 0, "", force: true);
            var report = await Task.Run(() => _session.VlmTraining.Evaluate(project, _nodeId, _document, infer), token);
            token.ThrowIfCancellationRequested();
            EvalSummary =
                $"IoU≥{report.IouThreshold:0.00}  TP={report.TruePositive} FP={report.FalsePositive} TN={report.TrueNegative} FN={report.FalseNegative}\n" +
                $"Precision={report.Precision:0.000}  Recall={report.Recall:0.000}  F1={report.F1:0.000}  mAP={report.MeanAveragePrecision:0.000}\n" +
                $"圖片級混淆 {report.ImageConfusion.Count(c => c.Count > 0)} 格；區域級混淆 {report.RegionConfusion.Count} 格。\n" +
                $"錯誤影像：{(report.ErrorImageIds.Count == 0 ? "無" : string.Join("、", report.ErrorImageIds))}\n" +
                string.Join("；", report.Timings.Select(t => $"{t.ImageId}:{t.ElapsedMs:0}ms"));
            StatusText = "評估完成。";
        }
        catch (OperationCanceledException)
        {
            StatusText = "VLM 評估已停止。";
            outcome = "已停止";
            finalStatus = StatusText;
        }
        catch (Exception ex)
        {
            _session.Logs.Error("VLM 評估", "評估發生例外：" + ex.Message, ex);
            RequestNotice?.Invoke("評估", ex.Message);
            StatusText = "評估失敗：" + ex.Message;
            outcome = "失敗";
            finalStatus = StatusText;
        }
        finally
        {
            _busy = false;
            hub.Finish(outcome, finalStatus);
        }
        _session.Logs.Info("結束評估：VLM 檢測節點 " + _nodeId + "，狀態：" + StatusText);
    }

    private async void Train(bool resume)
    {
        AutoSave.TryFlush();
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        if (_busy || !hub.TryBegin("VLM 本機微調訓練", "正在準備訓練樣本…", out var token))
        {
            StatusText = BusyMessage;
            return;
        }

        _session.Logs.Info("開始訓練：VLM 檢測節點 " + _nodeId);
        _busy = true;
        string outcome = "完成";
        string finalStatus = "訓練完成。";
        try
        {
            SaveCurrent(null);
            StatusText = "正在準備訓練樣本…";
            var samples = await Task.Run(() => CollectTrainSamples(), token);
            if (!VzAiStudio.App.Services.GrayColorTrainUi.ConfirmIfNeeded(
                    System.Windows.Application.Current?.MainWindow,
                    false,
                    samples.Select(s => s.Channels),
                    _session.Logs))
            {
                outcome = "已取消";
                finalStatus = "已取消訓練。";
                StatusText = finalStatus;
                return;
            }

            var cfg = new VlmTrainConfig
            {
                Architecture = string.Equals(Architecture, "Complex", StringComparison.OrdinalIgnoreCase)
                    ? VlmAdapterArchitecture.Complex
                    : VlmAdapterArchitecture.Simple,
                Epochs = ParseInt(Epochs, 8),
                InferSize = ParseInt(InferSize, 256),
                DeviceMode = ParseDevice(DeviceMode),
                TrainMode = resume ? TrainMode.Resume : TrainMode.Regular,
                ExtraEpochs = resume ? ParseInt(Epochs, 2) : 0,
                InheritWeightsPath = InheritPath?.Trim() ?? ""
            };
            StatusText = resume ? "正在中斷續訓…" : "正在訓練本機輕量視覺提示微調模型…";
            hub.Report(StatusText, 0, 0, "", force: true);
            var project = _session.ActiveProject!;
            var result = await Task.Run(() => _session.VlmTraining.Train(project, _nodeId, cfg, _document.Palette, samples,
                () => token.IsCancellationRequested,
                (epoch, total, loss, rec, prec) =>
                    hub.Report($"正在訓練 第 {epoch}/{total} 輪  Loss={loss:0.####}", epoch, Math.Max(1, total), $"第 {epoch}/{total} 輪")), token);
            if (!result.Success)
            {
                RequestNotice?.Invoke("本機微調", result.Message);
                StatusText = result.Message;
                outcome = "失敗";
                finalStatus = result.Message;
                _session.Logs.Error("VLM 訓練", "訓練失敗：" + result.Message);
                return;
            }

            CurveSummary = result.Json;
            bool stopped = token.IsCancellationRequested ||
                           (result.Json?.Contains("\"stopped\":true", StringComparison.Ordinal) ?? false);
            if (stopped)
            {
                bool saved = NativeSegmentationBridge.DidSaveCheckpoint(result.Json);
                StatusText = saved
                    ? "VLM 訓練已停止。已保留最後一個完整輪次的檢查點，可稍後續訓。"
                    : "VLM 訓練已停止。尚未完成任何新的完整輪次，既有模型與檢查點未被覆寫。";
                outcome = "已停止";
            }
            else
            {
                StatusText = resume ? "續訓完成。" : "本機輕量視覺提示微調完成。此模型不是大型 Qwen／VLM 權重。";
            }
            finalStatus = StatusText;
        }
        catch (OperationCanceledException)
        {
            StatusText = "VLM 訓練已停止。尚未進入原生訓練，既有模型未被修改。";
            outcome = "已停止";
            finalStatus = StatusText;
        }
        catch (Exception ex)
        {
            _session.Logs.Error("VLM 訓練", "訓練發生例外：" + ex.Message, ex);
            RequestNotice?.Invoke("本機微調", ex.Message);
            StatusText = "訓練失敗：" + ex.Message;
            outcome = "失敗";
            finalStatus = StatusText;
        }
        finally
        {
            _busy = false;
            hub.Finish(outcome, finalStatus);
        }
        _session.Logs.Info("結束訓練：VLM 檢測節點 " + _nodeId + "，狀態：" + StatusText);
    }

    private List<VlmTrainSample> CollectTrainSamples()
    {
        var project = _session.ActiveProject!;
        return ModuleViewSampleBuilder.BuildVlmSamples(
            project,
            _nodeId,
            _document,
            VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId).Select(i => i.Id),
            id =>
            {
                var img = project.Catalog.Images.FirstOrDefault(x => x.Id == id);
                if (img is null) return null;
                var path = ProjectService.ResolveImagePath(project.RootPath, img);
                if (!File.Exists(path)) return null;
                try { return VzAiStudio.App.Services.TrainingImageCacheBridge.LoadForTraining(path, _loader); }
                catch { return null; }
            },
            _session.VlmDetections,
            _session.ViewConverters);
    }

    private void TryShowCachedPredictions(string imageId)
    {
        var cache = _session.VlmTraining.TryLoadPrediction(_session.ActiveProject!.RootPath, _nodeId, imageId);
        if (cache is null)
        {
            _predictions = [];
            RefreshPreds();
            return;
        }

        HonestyText = string.IsNullOrWhiteSpace(cache.Honesty) ? HonestyText : cache.Honesty;
        if (!string.IsNullOrWhiteSpace(cache.Error))
        {
            _predictions = [];
            StatusText = cache.Error;
        }
        else
        {
            _predictions = VlmFilterEngine.Apply(cache.RawBoxes, CurrentInfer());
        }

        RefreshPreds();
    }

    private VlmInferConfig CurrentInfer()
    {
        var infer = new VlmInferConfig
        {
            Backend = string.Equals(Backend, "LocalLibTorchAdapter", StringComparison.OrdinalIgnoreCase)
                ? VlmBackendKind.LocalLibTorchAdapter
                : VlmBackendKind.OpenAiCompatible,
            InferSize = ParseInt(InferSize, 512),
            DeviceMode = ParseDevice(DeviceMode),
            NmsIou = ParseDouble(NmsIou, 0.5),
            MinArea = ParseDouble(MinArea, 0),
            MaxArea = ParseDouble(MaxArea, 1e12),
            MinAspectRatio = ParseDouble(MinAspect, 0),
            MaxAspectRatio = ParseDouble(MaxAspect, 100),
            TopN = ParseInt(TopN, 100),
            EvalIouThreshold = ParseDouble(EvalIou, 0.5)
        };
        infer.Clamp();
        VlmTrainingService.EnsureClassFilters(infer, _document.Palette);
        if (SelectedLabel is not null)
        {
            var f = infer.ClassFilters.First(x => x.ClassId == SelectedLabel.Id);
            f.ScoreThreshold = ParseDouble(ClassScore, 0.3);
        }

        return infer;
    }

    private void RefreshBoxes()
    {
        BoxList.Clear();
        foreach (var box in _editor.Boxes)
            BoxList.Add($"{box.ClassName}  ({box.X:0},{box.Y:0}) {box.Width:0}×{box.Height:0}");
    }

    private void RefreshPreds()
    {
        PredList.Clear();
        foreach (var box in _predictions)
            PredList.Add($"{box.ClassName}  {box.Score:0.00}  ({box.X:0},{box.Y:0}) {box.Width:0}×{box.Height:0}  {box.Reason}");
    }

    private void UpdateHonesty()
    {
        HonestyText = string.Equals(Backend, "LocalLibTorchAdapter", StringComparison.OrdinalIgnoreCase)
            ? VlmTrainingService.LocalHonesty
            : VlmOpenAiClient.Honesty;
    }

    private static string StatusName(VlmImageStatus status) => status switch
    {
        VlmImageStatus.Ok => "OK",
        VlmImageStatus.Ng => "NG",
        _ => "未標注"
    };

    private static int ParseInt(string text, int fallback) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static double ParseDouble(string text, double fallback) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static ComputeDeviceMode ParseDevice(string text) =>
        Enum.TryParse<ComputeDeviceMode>(text, true, out var mode) ? mode : ComputeDeviceMode.Auto;
}

public sealed class VlmImageItem : ViewModelBase
{
    private string _displayText = "";
    public string Id { get; set; } = "";
    public string FileName { get; set; } = "";
    public string DisplayText { get => _displayText; set => SetProperty(ref _displayText, value); }
}

public sealed class VlmLabelItem
{
    public byte Id { get; set; }
    public string DisplayText { get; set; } = "";
}
