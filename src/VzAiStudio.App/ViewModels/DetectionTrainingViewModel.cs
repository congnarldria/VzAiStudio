using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.App.ViewModels;

/// <summary>檢測訓練／測試／評估。耗時運算不在 UI 執行緒執行。</summary>
public sealed class DetectionTrainingViewModel : ViewModelBase
{
    private readonly StudioSession _session;
    private readonly string _nodeId;
    private readonly ImageLoaderService _loader = new();
    private readonly DetectionAnnotationDocument _labels;
    private DatasetSplitDocument _split;
    private DetectionTrainConfig _train = new();
    private DetectionInferConfig _infer = new();
    private EvaluationReport? _eval;
    private string _statusText = "就緒";
    private string _deviceText = "尚未探測";
    private string _modelPresetSummary = "目前模型：尚未訓練";
    private string _splitSummary = "";
    private string _recommendHint = "建議訓練集／全集 ≥ 5%。模型一變，推薦集自動清空。";
    private string _curveSummary = "尚無訓練曲線。";
    private string _evalSummary = "";
    private string _jumpHint = "點擊綜合指標或混淆矩陣格子可列出對應影像。";
    private double _trainRatio = 0.8;
    private int _trainCount = 1;
    private bool _busy;
    private volatile bool _stopRequested;
    private int _scopeIndex;
    private int _levelIndex;
    private int _displayIndex;
    private string _nameQuery = "";

    public DetectionTrainingViewModel(StudioSession session, string nodeId)
    {
        _session = session;
        _nodeId = nodeId;
        var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        _labels = session.Detections.LoadOrCreate(project, nodeId);
        _split = session.DetectionTraining.LoadSplitOrDefault(project.RootPath, nodeId);
        _infer = session.DetectionTraining.LoadThresholdsOrDefault(project.RootPath, nodeId);
        _train = session.DetectionTraining.LoadTrainOrDefault(project.RootPath, nodeId);
        var node = FlowGraph.FindNode(project.Flow, nodeId);
        NodeTitle = (node?.DisplayName ?? "檢測") + " — 訓練／測試／評估";
        BindCommands();
        RefreshDevice();
        RefreshModelPresetSummary();
        RefreshSplitSummary();
        LoadCurves();
        ReloadClassThresholds();
    }

    public event Action<string, string>? RequestNotice;
    public event Action? RequestClose;
    public event Action? RequestRefreshCurves;

    public string NodeTitle { get; }
    public ObservableCollection<ConfusionCellItem> MatrixCells { get; } = new();
    public ObservableCollection<ClassOverviewRow> ClassRows { get; } = new();
    public ObservableCollection<TrainingCurvePoint> CurvePoints { get; } = new();
    public ObservableCollection<string> JumpImages { get; } = new();
    public ObservableCollection<DetectionClassThreshold> ClassThresholds { get; } = new();

    public ICommand ProbeCommand { get; private set; } = null!;
    public ICommand SplitRatioCommand { get; private set; } = null!;
    public ICommand SplitCountCommand { get; private set; } = null!;
    public ICommand RecommendCommand { get; private set; } = null!;

    private string _speedEstimateText = "尚未預估；點擊「預估推理速度」可於訓練前實測目前檔位的單張耗時與 FPS。";
    public string SpeedEstimateText
    {
        get => _speedEstimateText;
        private set { _speedEstimateText = value; OnPropertyChanged(); }
    }

    public ICommand EstimateSpeedCommand { get; private set; } = null!;

    public ICommand StartTrainCommand { get; private set; } = null!;
    public ICommand ResumeTrainCommand { get; private set; } = null!;
    public ICommand StopTrainCommand { get; private set; } = null!;
    public ICommand InferCommand { get; private set; } = null!;
    public ICommand RecalcCommand { get; private set; } = null!;
    public ICommand EvaluateCommand { get; private set; } = null!;
    public ICommand JumpCorrectCommand { get; private set; } = null!;
    public ICommand JumpWrongCommand { get; private set; } = null!;
    public ICommand JumpMissCommand { get; private set; } = null!;
    public ICommand JumpOverCommand { get; private set; } = null!;
    public ICommand CloseCommand { get; private set; } = null!;
    public ICommand SelfTestAutoCommand { get; private set; } = null!;
    public ICommand SelfTestCpuCommand { get; private set; } = null!;
    public ICommand SelfTestCudaCommand { get; private set; } = null!;

    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }
    public string DeviceText { get => _deviceText; set => SetProperty(ref _deviceText, value); }
    public string ModelPresetSummary { get => _modelPresetSummary; set => SetProperty(ref _modelPresetSummary, value); }
    public string SplitSummary { get => _splitSummary; set => SetProperty(ref _splitSummary, value); }
    public string RecommendHint { get => _recommendHint; set => SetProperty(ref _recommendHint, value); }
    public string CurveSummary { get => _curveSummary; set => SetProperty(ref _curveSummary, value); }
    public string EvalSummary { get => _evalSummary; set => SetProperty(ref _evalSummary, value); }
    public string JumpHint { get => _jumpHint; set => SetProperty(ref _jumpHint, value); }
    public double TrainRatio { get => _trainRatio; set => SetProperty(ref _trainRatio, value); }
    public int TrainCount { get => _trainCount; set => SetProperty(ref _trainCount, value); }
    public int ScopeIndex { get => _scopeIndex; set { if (SetProperty(ref _scopeIndex, value)) RebuildMatrix(); } }
    public int LevelIndex { get => _levelIndex; set { if (SetProperty(ref _levelIndex, value)) RebuildMatrix(); } }
    public int DisplayIndex { get => _displayIndex; set { if (SetProperty(ref _displayIndex, value)) RebuildMatrix(); } }
    public string NameQuery { get => _nameQuery; set { if (SetProperty(ref _nameQuery, value)) RebuildMatrix(); } }

    public int Epochs { get => _train.Epochs; set { _train.Epochs = value; OnPropertyChanged(); } }
    public int BatchSize { get => _train.BatchSize; set { _train.BatchSize = value; OnPropertyChanged(); } }
    public int MaxSide { get => _train.MaxSide; set { _train.MaxSide = value; OnPropertyChanged(); } }
    public int CustomWidth { get => _train.CustomInputWidth ?? 0; set { _train.CustomInputWidth = value > 0 ? value : null; OnPropertyChanged(); } }
    public int CustomHeight { get => _train.CustomInputHeight ?? 0; set { _train.CustomInputHeight = value > 0 ? value : null; OnPropertyChanged(); } }
    public int ExtraEpochs { get => _train.ExtraEpochs; set { _train.ExtraEpochs = value; OnPropertyChanged(); } }
    public int DeviceModeIndex { get => (int)_train.DeviceMode; set { _train.DeviceMode = (ComputeDeviceMode)Math.Clamp(value, 0, 2); _infer.DeviceMode = _train.DeviceMode; OnPropertyChanged(); } }
    public int CpuThreads { get => _train.CpuThreads; set { _train.CpuThreads = value; _infer.CpuThreads = value; OnPropertyChanged(); } }
    public bool ChannelGray
    {
        get => _train.ChannelMode == ChannelMode.Grayscale;
        set
        {
            _train.ChannelMode = value ? ChannelMode.Grayscale : ChannelMode.Color;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DetrHint));
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }
    public string PretrainedModelPath
    {
        get => _train.PretrainedModelPath ?? "";
        set
        {
            _train.PretrainedModelPath = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasPretrainedModel));
        }
    }
    public bool HasPretrainedModel => !string.IsNullOrWhiteSpace(_train.PretrainedModelPath);
    public double FineTuneLrScale
    {
        get => _train.FineTuneLrScale;
        set { _train.FineTuneLrScale = PretrainedWeightsLoader.ClampFineTuneLrScale(value); OnPropertyChanged(); }
    }
    public ICommand BrowsePretrainedModelCommand { get; private set; } = null!;
    public ICommand ClearPretrainedModelCommand { get; private set; } = null!;
    public bool HighPrecision { get => _train.HighPrecision; set { _train.HighPrecision = value; OnPropertyChanged(); NotifyModelUiChanged(); } }
    public int SpeedPresetIndex
    {
        get => (int)_train.SpeedPreset;
        set
        {
            var preset = (DetectionSpeedPreset)Math.Clamp(value, 0, 2);
            if (_train.SpeedPreset == preset)
                return;
            _train.ApplySpeedPreset(preset);
            OnPropertyChanged();
            OnPropertyChanged(nameof(SpeedPresetDescription));
            OnPropertyChanged(nameof(MaxSide));
            OnPropertyChanged(nameof(BatchSize));
            OnPropertyChanged(nameof(CustomWidth));
            OnPropertyChanged(nameof(CustomHeight));
            OnPropertyChanged(nameof(HighPrecision));
            NotifyModelUiChanged();
        }
    }

    public string SpeedPresetDescription => DetectionSpeedPresetHelper.Description(_train.SpeedPreset);

    public int ArchitectureIndex
    {
        get => (int)_train.Architecture;
        set
        {
            _train.Architecture = (DetectionArchitecture)Math.Clamp(value, 0, ArchitectureNames.Count - 1);
            OnPropertyChanged();
            OnPropertyChanged(nameof(YoloHint));
            OnPropertyChanged(nameof(YoloHintVisible));
            OnPropertyChanged(nameof(DetrHint));
            OnPropertyChanged(nameof(DetrPanelVisibility));
            OnPropertyChanged(nameof(FineTuneHeadOnly));
            NotifyModelUiChanged();
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }
    public bool YoloHintVisible => YoloArchitectureHelper.IsYoloDetect(_train.Architecture);
    public string YoloHint
    {
        get
        {
            if (!YoloArchitectureHelper.IsYoloDetect(_train.Architecture))
                return "";
            return YoloWeightCatalog.Probe(_train.Architecture).Message;
        }
    }
    public bool FineTuneHeadOnly { get => _train.FineTuneHeadOnly; set { _train.FineTuneHeadOnly = value; OnPropertyChanged(); } }
    public System.Windows.Visibility DetrPanelVisibility =>
        DetectionArchitectureHelper.IsDetrFamily(_train.Architecture) ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    public string DetrHint
    {
        get
        {
            if (!DetectionArchitectureHelper.IsDetrFamily(_train.Architecture))
                return "";
            int classes = ResolveDetrUiClassCount();
            int channels = _train.ChannelMode == ChannelMode.Grayscale ? 1 : 3;
            return DetrWeightCatalog.Probe(_train.Architecture, classes, channels).Message;
        }
    }
    public bool FlipV { get => _train.Geometry.FlipVertical; set { _train.Geometry.FlipVertical = value; OnPropertyChanged(); } }
    public bool FlipH { get => _train.Geometry.FlipHorizontal; set { _train.Geometry.FlipHorizontal = value; OnPropertyChanged(); } }
    public bool Rot90 { get => _train.Geometry.Rotate90; set { _train.Geometry.Rotate90 = value; OnPropertyChanged(); } }
    public bool Rot180 { get => _train.Geometry.Rotate180; set { _train.Geometry.Rotate180 = value; OnPropertyChanged(); } }
    public bool CropOverflow { get => _train.Geometry.CropOverflow; set { _train.Geometry.CropOverflow = value; OnPropertyChanged(); } }
    public bool SlightRotate { get => _train.Geometry.SlightRotate; set { _train.Geometry.SlightRotate = value; OnPropertyChanged(); } }
    public bool ShiftV { get => _train.Geometry.ShiftVertical; set { _train.Geometry.ShiftVertical = value; OnPropertyChanged(); } }
    public bool ShiftH { get => _train.Geometry.ShiftHorizontal; set { _train.Geometry.ShiftHorizontal = value; OnPropertyChanged(); } }
    public bool ScaleAug { get => _train.Geometry.Scale; set { _train.Geometry.Scale = value; OnPropertyChanged(); } }
    public bool Distort { get => _train.Geometry.Distort; set { _train.Geometry.Distort = value; OnPropertyChanged(); } }
    public double Lighting { get => _train.Preprocess.Lighting; set { _train.Preprocess.Lighting = value; OnPropertyChanged(); } }
    public double Contrast { get => _train.Preprocess.Contrast; set { _train.Preprocess.Contrast = value; OnPropertyChanged(); } }
    public double Noise { get => _train.Preprocess.Noise; set { _train.Preprocess.Noise = value; OnPropertyChanged(); } }
    public double Sharpen { get => _train.Preprocess.Sharpen; set { _train.Preprocess.Sharpen = value; OnPropertyChanged(); } }
    public double ColorFilter { get => _train.Preprocess.ColorFilter; set { _train.Preprocess.ColorFilter = value; OnPropertyChanged(); } }
    public double LightingGradient { get => _train.Preprocess.LightingGradient; set { _train.Preprocess.LightingGradient = value; OnPropertyChanged(); } }
    public int InferBatch { get => _infer.BatchSize; set { _infer.BatchSize = value; OnPropertyChanged(); } }
    public int InferModeIndex { get => (int)_infer.InferMode; set { _infer.InferMode = (InferMode)Math.Clamp(value, 0, 2); OnPropertyChanged(); OnPropertyChanged(nameof(InferNote)); } }
    public string InferNote => _infer.InferModeHonestyNote;
    public double Confidence { get => _infer.ConfidenceThreshold; set { _infer.ConfidenceThreshold = value; OnPropertyChanged(); } }
    public double MinObjectSize { get => _infer.MinObjectSize; set { _infer.MinObjectSize = value; OnPropertyChanged(); } }
    public int MaxObjects { get => _infer.MaxObjects; set { _infer.MaxObjects = value; OnPropertyChanged(); } }

    public IReadOnlyList<string> SpeedPresetNames { get; } =
    [
        DetectionSpeedPresetHelper.DisplayName(DetectionSpeedPreset.Fast),
        DetectionSpeedPresetHelper.DisplayName(DetectionSpeedPreset.Balanced),
        DetectionSpeedPresetHelper.DisplayName(DetectionSpeedPreset.HighPrecision)
    ];
    public IReadOnlyList<string> ArchitectureNames { get; } =
    [
        "簡單（Simple，輕量單尺度）",
        "中等（Medium，雙尺度）",
        "複雜（Complex，多尺度 FPN）",
        "YOLO11n（官方預訓練，LibTorch 微調）",
        "YOLO11s（官方預訓練，LibTorch 微調）",
        "RT-DETR-R18（Apache-2.0，640）",
        "D-FINE-N（Apache-2.0，640）",
        "D-FINE-S（Apache-2.0，640）",
        "D-FINE-M（Apache-2.0，640）",
        "D-FINE-L（Apache-2.0，640）",
        "D-FINE-X（Apache-2.0，640）",
        "DEIM-N（Apache-2.0，640）",
        "DEIM-S（Apache-2.0，640）",
        "DEIM-M（Apache-2.0，640）",
        "DEIM-L（Apache-2.0，640）",
        "DEIM-X（Apache-2.0，640）",
        "RT-DETRv2-R18（Apache-2.0，640）",
        "RT-DETRv2-R34（Apache-2.0，640）",
        "RT-DETRv2-R50（Apache-2.0，640）",
        "RT-DETRv2-R101（Apache-2.0，640）",
        "RT-DETRv4-S（程式碼 Apache-2.0／權重未明示，640）",
        "RT-DETRv4-M（程式碼 Apache-2.0／權重未明示，640）",
        "RT-DETRv4-L（程式碼 Apache-2.0／權重未明示，640）",
        "RT-DETRv4-X（程式碼 Apache-2.0／權重未明示，640）",
        "RF-DETR-Nano（Apache-2.0，384）",
        "RF-DETR-Small（Apache-2.0，512）",
        "RF-DETR-Medium（Apache-2.0，576）",
        "RF-DETR-Large（Apache-2.0，704）",
        "RF-DETR-Atto（PML-1.0，380）",
        "RF-DETR-Femto（PML-1.0，384）",
        "RF-DETR-Pico（PML-1.0，560）",
        "RF-DETR-XLarge（PML-1.0，700）",
        "RF-DETR-2XLarge（PML-1.0，880）",
        "LW-DETR-Tiny（程式碼 Apache-2.0／O365，640）",
        "LW-DETR-Small（程式碼 Apache-2.0／O365，640）",
        "LW-DETR-Medium（程式碼 Apache-2.0／O365，640）",
        "LW-DETR-Large（程式碼 Apache-2.0／O365，640）",
        "LW-DETR-XLarge（程式碼 Apache-2.0／O365，640）"
    ];
    public IReadOnlyList<string> InferModeNames { get; } = ["快速啟動", "極速推理（高精度）", "極速推理"];
    public IReadOnlyList<string> ScopeNames { get; } = ["所有", "名稱檢索", "視圖 Tag", "圖像 Tag", "訓練集", "測試集"];
    public IReadOnlyList<string> LevelNames { get; } = ["圖片級", "區域級"];
    public IReadOnlyList<string> DisplayNames { get; } = ["數量矩陣", "機率矩陣"];
    public IReadOnlyList<string> DeviceModeNames { get; } = ["Auto（有 CUDA 用 GPU，否則 CPU）", "CUDA（無顯卡時誠實失敗）", "CPU（強制 float32）"];

    public void SelectMatrixCell(ConfusionCellItem item)
    {
        JumpImages.Clear();
        foreach (var id in item.ImageIds)
        {
            var img = _session.ActiveProject?.Catalog.Images.FirstOrDefault(i => i.Id == id);
            JumpImages.Add(img is null ? id : img.FileName + "  (" + id + ")");
        }

        JumpHint = $"已篩選：人工「{item.GroundTruth}」／推理「{item.Prediction}」，共 {item.ImageIds.Count} 張。";
    }

    private void BrowsePretrainedModel()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "選擇既有已訓練模型或權重作為微調起跑權重",
            Filter = "預訓練模型 (*.vzmodel;*.pt)|*.vzmodel;*.pt|封裝產線模型 (*.vzmodel)|*.vzmodel|LibTorch 權重檔 (*.pt)|*.pt|所有檔案 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog() == true)
        {
            PretrainedModelPath = dlg.FileName;
            StatusText = $"已選取微調起跑權重：{Path.GetFileName(dlg.FileName)}。";
        }
    }

    private void BindCommands()
    {
        ProbeCommand = new RelayCommand(RefreshDevice);
        BrowsePretrainedModelCommand = new RelayCommand(BrowsePretrainedModel);
        ClearPretrainedModelCommand = new RelayCommand(() =>
        {
            PretrainedModelPath = "";
            StatusText = "已清空預訓練模型起跑權重設定。";
        });
        SplitRatioCommand = new RelayCommand(() => ApplySplit(false));
        SplitCountCommand = new RelayCommand(() => ApplySplit(true));
        RecommendCommand = new RelayCommand(Recommend);
        EstimateSpeedCommand = new RelayCommand(() => _ = EstimateSpeedAsync(), () => !_busy);
        StartTrainCommand = new RelayCommand(() => _ = StartTrainAsync(false), CanStartTrain);
        ResumeTrainCommand = new RelayCommand(() => _ = StartTrainAsync(true), () => !_busy);
        StopTrainCommand = new RelayCommand(() => { _stopRequested = true; VzAiStudio.App.Services.LongOperationHub.Shared.RequestStop(); });
        InferCommand = new RelayCommand(() => _ = InferAsync(), () => !_busy);
        RecalcCommand = new RelayCommand(Recalc);
        EvaluateCommand = new RelayCommand(Evaluate);
        JumpCorrectCommand = new RelayCommand(() => Jump(_eval?.Aggregate.CorrectImageIds, "正確預測"));
        JumpWrongCommand = new RelayCommand(() => Jump(_eval?.Aggregate.WrongImageIds, "錯誤預測"));
        JumpMissCommand = new RelayCommand(() => Jump(_eval?.Aggregate.MissImageIds, "漏檢"));
        JumpOverCommand = new RelayCommand(() => Jump(_eval?.Aggregate.OverImageIds, "過檢"));
        CloseCommand = new RelayCommand(() => RequestClose?.Invoke());
        SelfTestAutoCommand = new RelayCommand(() => _ = SelfTestAsync("auto"), () => !_busy);
        SelfTestCpuCommand = new RelayCommand(() => _ = SelfTestAsync("cpu"), () => !_busy);
        SelfTestCudaCommand = new RelayCommand(() => _ = SelfTestAsync("cuda"), () => !_busy);
    }

    private void RefreshDevice()
    {
        var probe = _session.DetectionTraining.Native.Probe();
        DeviceText = probe.DllLoaded
            ? $"API={_session.DetectionTraining.Native.GetApiVersion()}  LibTorch={(probe.HasLibTorch ? "是" : "否")}  CUDA={(probe.CudaAvailable ? "可用" : "不可用")}  {probe.Message}"
            : probe.Message;
        StatusText = DeviceText;
    }

    private void ApplySplit(bool byCount)
    {
        var project = RequireProject();
        var ids = VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId).Select(i => i.Id).ToList();
        _split = byCount
            ? DatasetSplitService.SplitByCount(ids, TrainCount, _nodeId)
            : DatasetSplitService.SplitByRatio(ids, TrainRatio, _nodeId);
        _session.DetectionTraining.SaveSplit(project.RootPath, _split);
        RefreshSplitSummary();
        StatusText = "已保存資料劃分。";
    }

    private void Recommend()
    {
        var project = RequireProject();
        var ids = VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId).Select(i => i.Id).ToList();
        _split.RecommendedImageIds = DatasetSplitService.RecommendTrainSet(ids, _split.TrainImageIds);
        _session.DetectionTraining.SaveSplit(project.RootPath, _split);
        RecommendHint = DatasetSplitService.MeetsRecommendedTrainRatio(_split.TrainImageIds.Count, ids.Count)
            ? $"已推薦 {_split.RecommendedImageIds.Count} 張。"
            : "訓練集比例低於建議的 5%，請增加訓練樣本。";
        StatusText = RecommendHint;
    }


    /// <summary>P2-2：訓練前以目前檢測檔位與參數執行真實原生前向速度預估（背景執行，不卡 UI、不寫檔）。</summary>
    private async Task EstimateSpeedAsync()
    {
        if (_busy)
            return;
        var project = RequireProject();
        _busy = true;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        SpeedEstimateText = "正在背景執行原生檢測前向速度實測（含 Conv+BN 融合），請稍候…";
        StatusText = "正在預估目標檢測推理速度…";
        try
        {
            var firstImg = project.Catalog.Images.FirstOrDefault(i => i.Width > 0 && i.Height > 0);
            int sampleW = firstImg?.Width ?? 0;
            int sampleH = firstImg?.Height ?? 0;
            int numClasses = Math.Max(1, _labels.Palette.Classes.Count);
            var cfg = _train;

            var estimator = new InferenceSpeedEstimatorService();
            var res = await Task.Run(() => estimator.EstimateDetection(cfg, sampleW, sampleH, numClasses));
            SpeedEstimateText = res.SummaryText;
            StatusText = res.Success
                ? $"檢測推理速度預估完成：{res.SpeedPresetDisplay} 單張 {res.MedianMs:F2} ms（約 {res.Fps:F1} FPS）"
                : res.ErrorMessage;
        }
        catch (Exception ex)
        {
            SpeedEstimateText = "預估失敗：" + ex.Message;
            StatusText = SpeedEstimateText;
        }
        finally
        {
            _busy = false;
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }

    private const string BusyMessage = "已有長時間作業執行中，請等待完成或先按底部進度區塊旁的「停止」。";

    private static void OnUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            action();
        else
            dispatcher.BeginInvoke(action);
    }

    private async Task StartTrainAsync(bool resume)
    {
        var project = RequireProject();
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        if (_busy || !hub.TryBegin("檢測訓練", "正在準備檢測訓練樣本…", out var token))
        {
            StatusText = BusyMessage;
            return;
        }

        _session.Logs.Info("開始訓練：檢測節點 " + _nodeId);
        _session.DetectionTraining.SaveTrain(project.RootPath, _nodeId, _train);
        _session.DetectionTraining.SaveThresholds(project.RootPath, _nodeId, _infer);
        _busy = true;
        _stopRequested = false;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        _train.TrainMode = resume ? TrainMode.Resume : TrainMode.Regular;
        if (resume && ExtraEpochs <= 0)
            _train.ExtraEpochs = Math.Max(1, Epochs);
        StatusText = resume ? "正在從續訓檢查點接續訓練…" : "正在準備檢測訓練樣本…";
        string outcome = "完成";
        string finalStatus = StatusText;
        try
        {
            var samples = await Task.Run(() => BuildTrainSamples(project), token);
            if (samples.Count == 0)
            {
                RequestNotice?.Invoke("訓練", "沒有可用的檢測訓練樣本。請先完成資料劃分與標注。");
                outcome = "失敗";
                finalStatus = "沒有可用的檢測訓練樣本。";
                StatusText = finalStatus;
                return;
            }

            if (!VzAiStudio.App.Services.GrayColorTrainUi.ConfirmIfNeeded(
                    System.Windows.Application.Current?.MainWindow,
                    _train.ChannelMode == ChannelMode.Grayscale,
                    samples.Select(s => s.Channels),
                    _session.Logs))
            {
                outcome = "已取消";
                finalStatus = "已取消訓練。";
                StatusText = finalStatus;
                return;
            }

            CurvePoints.Clear();
            hub.Report($"正在訓練 準備中（訓練樣本 {samples.Count} 個）…", 0, 0, "", force: true);
            var result = await Task.Run(() => _session.DetectionTraining.Train(
                project, _nodeId, _train, samples,
                () => _stopRequested || token.IsCancellationRequested,
                (epoch, total, loss, recall, precision) =>
                {
                    hub.Report($"正在訓練 第 {epoch}/{total} 輪  Loss={loss:0.####}", epoch, Math.Max(1, total), $"第 {epoch}/{total} 輪");
                    OnUi(() =>
                    {
                        StatusText = $"Epoch {epoch}/{total}  Loss={loss:0.####}";
                        CurvePoints.Add(new TrainingCurvePoint { Epoch = epoch, Loss = loss, PixelRecall = recall, PixelPrecision = precision });
                        CurveSummary = $"即時曲線：第 {epoch}/{total} 輪  Loss={loss:0.####}";
                        RequestRefreshCurves?.Invoke();
                    });
                }), token);
            if (!result.Success)
            {
                RequestNotice?.Invoke("訓練失敗", result.Message);
                StatusText = result.Message;
                outcome = "失敗";
                finalStatus = result.Message;
                _session.Logs.Error("檢測訓練", "訓練失敗：" + result.Message);
                return;
            }

            hub.Report("正在整理訓練結果…", 1, 1, "", force: true);
            LoadCurves();
            RefreshModelPresetSummary();
            _split = _session.DetectionTraining.LoadSplitOrDefault(project.RootPath, _nodeId);
            RecommendHint = "模型已更新，訓練推薦集已自動清空。";
            bool stopped = token.IsCancellationRequested || _stopRequested ||
                           (result.Json?.Contains("\"stopped\":true", StringComparison.Ordinal) ?? false);
            if (stopped)
            {
                bool saved = NativeSegmentationBridge.DidSaveCheckpoint(result.Json);
                StatusText = saved
                    ? "檢測訓練已停止。已保留最後一個完整輪次的檢查點，可稍後用「繼續訓練」接續。"
                    : "檢測訓練已停止。尚未完成任何新的完整輪次，既有模型與檢查點未被覆寫。";
                outcome = "已停止";
            }
            else
            {
                StatusText = resume ? "續訓完成，曲線已串接。" : "訓練完成，已寫入真實曲線與權重。";
            }
            finalStatus = StatusText;
        }
        catch (OperationCanceledException)
        {
            StatusText = "檢測訓練已停止。尚未進入原生訓練，既有模型未被修改。";
            outcome = "已停止";
            finalStatus = StatusText;
        }
        catch (Exception ex)
        {
            _session.Logs.Error("檢測訓練", "訓練發生例外：" + ex.Message, ex);
            RequestNotice?.Invoke("訓練失敗", ex.Message);
            StatusText = "訓練失敗：" + ex.Message;
            outcome = "失敗";
            finalStatus = StatusText;
        }
        finally
        {
            _busy = false;
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
            hub.Finish(outcome, finalStatus);
        }
        _session.Logs.Info("結束訓練：檢測節點 " + _nodeId + "，狀態：" + StatusText);
    }

    private async Task InferAsync()
    {
        var project = RequireProject();
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        if (_busy || !hub.TryBegin("檢測全資料夾推論", "正在準備推理…", out var token))
        {
            StatusText = BusyMessage;
            return;
        }

        _session.Logs.Info("開始推論：檢測節點 " + _nodeId);
        _busy = true;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        string outcome = "完成";
        string finalStatus = "推理完成。";
        try
        {
            _infer.ClassThresholds = ClassThresholds.ToList();
            _session.DetectionTraining.SaveThresholds(project.RootPath, _nodeId, _infer);
            var images = VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId).ToList();
            int total = images.Count;
            int done = 0;
            foreach (var image in images)
            {
                if (token.IsCancellationRequested)
                {
                    outcome = "已停止";
                    StatusText = $"檢測推理已停止：已處理 {done}/{total} 張。已完成的推理結果都已保存。";
                    finalStatus = StatusText;
                    return;
                }

                done++;
                hub.Report($"正在推理 影像 {done}/{total}：{image.FileName}", done - 1, total, $"影像 {done}/{total}");
                var path = ProjectService.ResolveImagePath(project.RootPath, image);
                if (!File.Exists(path))
                    continue;
                var error = await Task.Run(() =>
                {
                    BitmapSource bmp;
                    try { bmp = _loader.LoadFullImage(path); }
                    catch { return null; }
                    var rgb = RgbImageBufferConverter.FromBitmap(bmp);
                    var targets = UpstreamViewResolver.ResolveExecutionTargets(
                        project.Flow, _nodeId, image.Id, vcId => _session.ViewConverters.PeekOrDefault(project.RootPath, vcId));
                    foreach (var target in targets)
                    {
                        var cropped = ViewImageCropper.Crop(rgb, target.View);
                        var cacheId = targets.Count == 1 ? image.Id : UpstreamViewResolver.MakeSampleId(image.Id, target.ViewId);
                        var result = _session.DetectionTraining.InferImage(
                            project, _nodeId, cacheId, cropped.Rgb, cropped.Width, cropped.Height, 3, _infer, _train);
                        if (!result.Success)
                            return result.Message;
                    }
                    return null;
                }, token);
                if (error is not null)
                {
                    RequestNotice?.Invoke("推理失敗", error);
                    StatusText = error;
                    outcome = "失敗";
                    finalStatus = error;
                    return;
                }
                hub.Report($"正在推理 影像 {done}/{total}：{image.FileName}", done, total, $"影像 {done}/{total}");
            }

            hub.Report("正在整理推理結果並評估…", total, Math.Max(1, total), $"影像 {total}/{total}", force: true);
            await Task.Run(() => EvaluateCore(project), token);
            StatusText = "推理完成。變更閾值可即時重算，不必重跑 GPU。";
            finalStatus = StatusText;
        }
        catch (OperationCanceledException)
        {
            StatusText = "檢測推理已停止。已完成的推理結果都已保存，可再次啟動。";
            outcome = "已停止";
            finalStatus = StatusText;
        }
        catch (Exception ex)
        {
            _session.Logs.Error("檢測推論", "推理發生例外：" + ex.Message, ex);
            RequestNotice?.Invoke("推理失敗", ex.Message);
            StatusText = "推理失敗：" + ex.Message;
            outcome = "失敗";
            finalStatus = StatusText;
        }
        finally
        {
            _busy = false;
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
            hub.Finish(outcome, finalStatus);
        }
        _session.Logs.Info("結束推論：檢測節點 " + _nodeId + "，狀態：" + StatusText);
    }

    private void Recalc()
    {
        var project = RequireProject();
        _infer.ClassThresholds = ClassThresholds.ToList();
        _session.DetectionTraining.SaveThresholds(project.RootPath, _nodeId, _infer);
        Evaluate();
        StatusText = "已依新閾值重算結果與指標，未重跑 GPU。";
    }

    private async void Evaluate()
    {
        var project = RequireProject();
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        if (_busy || !hub.TryBegin("檢測評估", "正在準備評估…", out var token))
        {
            StatusText = BusyMessage;
            return;
        }

        _busy = true;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        _session.Logs.Info("開始評估：檢測節點 " + _nodeId);
        string outcome = "完成";
        string finalStatus = "已更新評估。";
        try
        {
            hub.Report("正在評估檢測結果…", 0, 0, "", force: true);
            await Task.Run(() => EvaluateCore(project), token);
            StatusText = "已更新評估。";
        }
        catch (OperationCanceledException)
        {
            StatusText = "檢測評估已停止。";
            outcome = "已停止";
            finalStatus = StatusText;
        }
        catch (Exception ex)
        {
            _session.Logs.Error("檢測評估", "評估發生例外：" + ex.Message, ex);
            StatusText = "評估失敗：" + ex.Message;
            outcome = "失敗";
            finalStatus = StatusText;
        }
        finally
        {
            _busy = false;
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
            hub.Finish(outcome, finalStatus);
        }
        _session.Logs.Info("結束評估：檢測節點 " + _nodeId + "，狀態：" + StatusText);
    }

    /// <summary>計算檢測評估，並回到 UI 執行緒更新表格。可在背景執行緒呼叫。</summary>
    private void EvaluateCore(OpenProjectState project)
    {
        var images = BuildEvalImages(project);
        var names = _labels.Palette.Classes.ToDictionary(c => c.Id, c => c.Name);
        var eval = DetectionEvaluationEngine.Evaluate(_nodeId, images, names);
        double map = DetectionEvaluationEngine.MeanAveragePrecision(images, names.Keys);
        OnUi(() =>
        {
            _eval = eval;
            EvalSummary =
                $"精確率（測試）={_eval.Aggregate.TestPrecision:0.###}  召回率（測試）={_eval.Aggregate.TestRecall:0.###}  " +
                $"mAP@0.5（IoU=0.5 區域指標）={map:0.###}  圖像正確={_eval.Aggregate.ImageCorrect}  錯誤={_eval.Aggregate.ImageWrong}  " +
                $"漏檢={_eval.Aggregate.RegionMiss}  過檢={_eval.Aggregate.RegionOver}";
            ClassRows.Clear();
            foreach (var row in _eval.ClassOverview)
                ClassRows.Add(row);
            RebuildMatrix();
        });
    }

    private void RebuildMatrix()
    {
        if (_eval is null)
            return;
        var project = RequireProject();
        var images = BuildEvalImages(project);
        var names = _labels.Palette.Classes.ToDictionary(c => c.Id, c => c.Name);
        var matrix = DetectionEvaluationEngine.BuildConfusion(
            images, names, (ConfusionScope)Math.Clamp(ScopeIndex, 0, 5),
            LevelIndex == 1 ? ConfusionLevel.Region : ConfusionLevel.Image,
            DisplayIndex == 1 ? ConfusionDisplayMode.Probability : ConfusionDisplayMode.Count,
            NameQuery, null, null);
        MatrixCells.Clear();
        foreach (var cell in matrix.Cells.Where(c => c.Count > 0))
        {
            MatrixCells.Add(new ConfusionCellItem
            {
                GroundTruth = cell.GroundTruth,
                Prediction = cell.Prediction,
                Display = DisplayIndex == 1 ? cell.Probability.ToString("0.###") : cell.Count.ToString(),
                ImageIds = cell.ImageIds
            });
        }
    }

    private List<DetectionEvalImage> BuildEvalImages(OpenProjectState project)
    {
        var list = new List<DetectionEvalImage>();
        foreach (var img in VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId))
        {
            var cache = _session.DetectionTraining.TryLoadPrediction(project.RootPath, _nodeId, img.Id);
            var pred = cache is null ? [] : DetectionNmsEngine.Apply(cache.RawBoxes, _infer);
            var gt = _session.Detections.LoadBoxes(project.RootPath, _nodeId, img.Id, ViewClipBuilder.FullViewId);
            list.Add(new DetectionEvalImage
            {
                ImageId = img.Id,
                FileName = img.FileName,
                ImageTagIds = img.TagIds?.ToList() ?? [],
                InTrainSet = _split.TrainImageIds.Contains(img.Id),
                InTestSet = _split.TestImageIds.Contains(img.Id),
                GroundTruth = gt,
                Prediction = pred
            });
        }

        return list;
    }

    private List<DetectionTrainSample> BuildTrainSamples(OpenProjectState project)
    {
        var samples = new List<DetectionTrainSample>();
        var ids = _split.TrainImageIds.Count > 0 ? _split.TrainImageIds : VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId).Select(i => i.Id).ToList();
        return ModuleViewSampleBuilder.BuildDetectionSamples(
            project,
            _nodeId,
            ids,
            id =>
            {
                var image = project.Catalog.Images.FirstOrDefault(i => i.Id == id);
                if (image is null) return null;
                var path = ProjectService.ResolveImagePath(project.RootPath, image);
                if (!File.Exists(path)) return null;
                try { return VzAiStudio.App.Services.TrainingImageCacheBridge.LoadForTraining(path, _loader); }
                catch { return null; }
            },
            _session.Detections,
            _session.ViewConverters);
    }

    private void LoadCurves()
    {
        var project = _session.ActiveProject;
        if (project is null)
            return;
        var path = Path.Combine(DetectionTrainingService.NodeDir(project.RootPath, _nodeId), StudioFormat.CurvesFileName);
        CurvePoints.Clear();
        if (!File.Exists(path))
        {
            CurveSummary = "尚無訓練曲線。";
            return;
        }

        var doc = Core.IO.JsonFileStore.Read<TrainingCurveDocument>(path, "檢測訓練曲線");
        foreach (var p in doc.Points)
            CurvePoints.Add(p);
        CurveSummary = $"已載入 {CurvePoints.Count} 輪真實曲線。";
        RequestRefreshCurves?.Invoke();
    }

    private void ReloadClassThresholds()
    {
        ClassThresholds.Clear();
        foreach (var cls in _labels.Palette.Classes)
        {
            var existing = _infer.ClassThresholds.FirstOrDefault(t => t.ClassId == cls.Id)
                           ?? new DetectionClassThreshold { ClassId = cls.Id };
            ClassThresholds.Add(existing);
        }
    }

    private async Task SelfTestAsync(string device)
    {
        _busy = true;
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "vz-det-self-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var result = await Task.Run(() => _session.DetectionTraining.Native.RunDetectionSelfTest(dir, device));
            RequestNotice?.Invoke("檢測自我測試", result.Success ? result.Message + "\n" + result.Json : result.Message);
            StatusText = result.Message;
        }
        finally
        {
            _busy = false;
        }
    }

    private void Jump(List<string>? ids, string title)
    {
        JumpImages.Clear();
        if (ids is null)
            return;
        foreach (var id in ids)
        {
            var img = _session.ActiveProject?.Catalog.Images.FirstOrDefault(i => i.Id == id);
            JumpImages.Add(img is null ? id : img.FileName + "  (" + id + ")");
        }

        JumpHint = $"{title}：{JumpImages.Count} 張。";
    }

    private void RefreshModelPresetSummary()
    {
        if (_session.ActiveProject is null)
            return;
        ModelPresetSummary = _session.DetectionTraining.ReadModelPresetSummary(_session.ActiveProject.RootPath, _nodeId);
    }

    private void RefreshSplitSummary()
    {
        SplitSummary = $"訓練 {_split.TrainImageIds.Count} 張／測試 {_split.TestImageIds.Count} 張／推薦 {_split.RecommendedImageIds.Count} 張。";
    }

    private bool CanStartTrain()
    {
        if (_busy)
            return false;
        if (YoloArchitectureHelper.IsYoloDetect(_train.Architecture))
            return YoloWeightCatalog.Probe(_train.Architecture).Ready;
        return CanUseSelectedDetrWeights();
    }

    private void NotifyModelUiChanged()
    {
        OnPropertyChanged(nameof(YoloHint));
        OnPropertyChanged(nameof(YoloHintVisible));
        OnPropertyChanged(nameof(DetrHint));
        OnPropertyChanged(nameof(DetrPanelVisibility));
        OnPropertyChanged(nameof(FineTuneHeadOnly));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        var project = _session.ActiveProject;
        if (project is null)
            return;
        _split = _session.DetectionTraining.LoadSplitOrDefault(project.RootPath, _nodeId);
        _split.RecommendedImageIds.Clear();
        _session.DetectionTraining.SaveSplit(project.RootPath, _split);
        RefreshSplitSummary();
        StatusText = "模型設定已變更，訓練推薦集已自動清空。";
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    private bool CanUseSelectedDetrWeights()
    {
        if (!DetectionArchitectureHelper.IsDetrFamily(_train.Architecture))
            return true;
        int classes = ResolveDetrUiClassCount();
        int channels = _train.ChannelMode == ChannelMode.Grayscale ? 1 : 3;
        return DetrWeightCatalog.Probe(_train.Architecture, classes, channels).Ready;
    }

    private int ResolveDetrUiClassCount()
    {
        int n = Math.Max(1, _labels.Palette.Classes.Count);
        foreach (var c in _labels.Palette.Classes)
            n = Math.Max(n, c.Id);
        return n;
    }

    private OpenProjectState RequireProject() =>
        _session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
}
