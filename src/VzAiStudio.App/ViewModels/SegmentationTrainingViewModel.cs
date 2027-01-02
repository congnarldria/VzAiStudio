using VzAiStudio.Core.IO;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Detection;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.App.ViewModels;

/// <summary>分割訓練／測試／評估視窗狀態。耗時運算不在 UI 執行緒執行。</summary>
public sealed partial class SegmentationTrainingViewModel : ViewModelBase
{
    private readonly StudioSession _session;
    private readonly string _nodeId;
    private readonly ImageLoaderService _loader = new();
    private readonly SegmentationAnnotationDocument _labels;
    private DatasetSplitDocument _split;
    private SegmentationTrainConfig _train = new();
    private SegmentationInferConfig _infer = new();
    private EvaluationReport? _eval;
    private ConfusionMatrixResult? _matrix;
    private string _statusText = "就緒";
    private string _deviceText = "尚未探測";
    private string _splitSummary = "";
    private string _recommendHint = "建議訓練集／全集 ≥ 5%，預設挑選 5%。模型一變，推薦集自動清空。";
    private string _curveSummary = "尚無訓練曲線。";
    private string _timingText = "";
    private string _evalSummary = "";
    private string _moreTableText = "";
    private string _jumpHint = "點擊綜合指標或混淆矩陣格子可列出對應影像。";
    private int _splitModeIndex;
    private double _trainRatio = 0.8;
    private int _trainCount = 1;
    private int _classBudget = 1;
    private bool _busy;
    private volatile bool _stopRequested;
    private string _jobKind = "";
    private int _jobTotalSteps;
    private DateTime _jobStartedUtc;
    private string _jobStepText = "";
    private string _jobRemainingText = "";
    private double _jobProgressPercent;
    private string _nameQuery = "";
    private int _scopeIndex;
    private int _levelIndex;
    private int _displayIndex;
    private string _selectedImageTagId = "";
    private string _selectedViewTagId = "";

    public SegmentationTrainingViewModel(StudioSession session, string nodeId)
    {
        _session = session;
        _nodeId = nodeId;
        var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        _labels = session.Segmentations.LoadOrCreate(project, nodeId);
        _split = session.Training.LoadSplitOrDefault(project.RootPath, nodeId);
        _infer = session.Training.LoadThresholdsOrDefault(project.RootPath, nodeId);
        // 先重讀工作區硬體檔，再把已儲存的訓練／推理裝置套到下拉，避免存成 CPU 後仍顯示 Auto。
        session.Hardware.Load(session.WorkspaceRoot);
        HardwareRuntime.ApplySavedDevice(_train, _infer);
        // P0-3：還原專案切片設定；沒有設定檔時改讀 model-meta.json，舊專案維持關閉。
        var nodeDirForTiling = SegmentationTrainingService.NodeDir(project.RootPath, nodeId);
        var savedTiling = SegmentationTileEngine.TryLoadProjectSettings(nodeDirForTiling);
        if (savedTiling is null)
        {
            var metaForTiling = session.Training.TryLoadMeta(project.RootPath, nodeId);
            if (metaForTiling is not null)
                savedTiling = metaForTiling.GetTileSettings();
        }
        if (savedTiling is not null)
        {
            _train.EnableTiling = savedTiling.EnableTiling;
            _train.TileWidth = savedTiling.TileWidth;
            _train.TileHeight = savedTiling.TileHeight;
            _train.TileOverlap = savedTiling.TileOverlap;
            _train.ForegroundTileRatio = savedTiling.ForegroundTileRatio;
        }
        // P0-6：還原輸入色彩前處理設定；沒有設定檔時改讀 model-meta.json，舊專案維持標準 RGB。
        var savedColor = SegmentationColorPreprocess.TryLoadProjectSettings(nodeDirForTiling);
        if (savedColor is not null)
            _train.ColorPreprocessMode = savedColor.ColorPreprocessMode;
        else
        {
            var metaForColor = session.Training.TryLoadMeta(project.RootPath, nodeId);
            if (metaForColor is not null)
                _train.ColorPreprocessMode = SegmentationColorPreprocess.Normalize(metaForColor.ColorPreprocessMode);
        }
        // P0-4：還原瑕疵貼紙增強設定；舊專案沒有設定檔時維持關閉。
        var savedCopyPaste = DefectCopyPasteAugmentor.TryLoadProjectSettings(nodeDirForTiling);
        if (savedCopyPaste is not null)
        {
            _train.EnableDefectCopyPaste = savedCopyPaste.EnableDefectCopyPaste;
            _train.CopyPasteAugmentedCopies = savedCopyPaste.CopyPasteAugmentedCopies;
            _train.CopyPasteMinForegroundLuma = savedCopyPaste.CopyPasteMinForegroundLuma;
        }
        // P1-1：還原損失設定；沒有設定檔時改讀 model-meta.json，舊專案維持標準 Focal + Dice、OHEM 關閉。
        var savedLoss = SegmentationLossSettings.TryLoadProjectSettings(nodeDirForTiling);
        if (savedLoss is null)
        {
            var metaForLoss = session.Training.TryLoadMeta(project.RootPath, nodeId);
            if (metaForLoss is not null)
            {
                savedLoss = new SegmentationLossSettings
                {
                    LossMode = metaForLoss.LossMode,
                    TverskyAlpha = metaForLoss.TverskyAlpha,
                    TverskyBeta = metaForLoss.TverskyBeta,
                    UsePixelOhem = metaForLoss.UsePixelOhem,
                    OhemTopKRatio = metaForLoss.OhemTopKRatio,
                    ClassWeightMode = metaForLoss.ClassWeightMode,
                    ClassWeights = metaForLoss.ClassWeights,
                    FocalAlphas = metaForLoss.FocalAlphas,
                    FocalGamma = metaForLoss.FocalGamma,
                    ClassWeightCap = metaForLoss.ClassWeightCap,
                    DiceMix = metaForLoss.DiceMix
                };
                savedLoss.Clamp();
            }
        }
        if (savedLoss is not null)
        {
            _train.LossMode = savedLoss.Mode;
            _train.TverskyAlpha = savedLoss.TverskyAlpha;
            _train.TverskyBeta = savedLoss.TverskyBeta;
            _train.UsePixelOhem = savedLoss.UsePixelOhem;
            _train.OhemTopKRatio = savedLoss.OhemTopKRatio;
            _train.ClassWeightMode = savedLoss.WeightMode;
            _train.ClassWeights = savedLoss.ClassWeights;
            _train.FocalAlphas = savedLoss.FocalAlphas;
            _train.FocalGamma = savedLoss.FocalGamma;
            _train.ClassWeightCap = savedLoss.ClassWeightCap;
            _train.DiceMix = savedLoss.DiceMix;
            if (savedLoss.ClassNames is { Count: > 0 })
                _train.ClassNames = savedLoss.ClassNames;
        }
        var existingMeta = session.Training.TryLoadMeta(project.RootPath, nodeId);
        if (existingMeta is not null)
        {
            _train.Backbone = SegmentationBackboneHelper.FromWireName(existingMeta.Backbone);
            _train.WidthMultiplier = existingMeta.WidthMultiplier > 0
                ? existingMeta.WidthMultiplier
                : (_train.Backbone == SegmentationBackbone.RepVggNarrow ? 0.5 : 1.0);
            if (existingMeta.LearningRate > 0 && double.IsFinite(existingMeta.LearningRate))
                _train.LearningRate = existingMeta.LearningRate;
            _train.LrScheduleMode = LrScheduleHelper.FromWireName(existingMeta.LrScheduleMode);
            _train.WarmupEpochs = Math.Max(0, existingMeta.WarmupEpochs);
            if (double.IsFinite(existingMeta.MinLrRatio) && existingMeta.MinLrRatio >= 0 && existingMeta.MinLrRatio <= 1)
                _train.MinLrRatio = existingMeta.MinLrRatio;
            if (!string.IsNullOrWhiteSpace(existingMeta.PretrainedModelPath))
                _train.PretrainedModelPath = existingMeta.PretrainedModelPath;
            _train.FineTuneLrScale = PretrainedWeightsLoader.ClampFineTuneLrScale(existingMeta.FineTuneLrScale);
        }
        var node = FlowGraph.FindNode(project.Flow, nodeId);
        NodeTitle = (node?.DisplayName ?? "分割") + " — 訓練／測試／評估";
        foreach (var img in VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId))
            Images.Add(img.FileName + "  (" + img.Id + ")");
        foreach (var tag in project.Tags.Tags)
        {
            if (tag.Kind == Core.Models.TagKind.Image)
                ImageTags.Add(tag);
            else
                ViewTags.Add(tag);
        }

        BindCommands();
        BindClassWeightCommands();
        RefreshDevice();
        RefreshSplitSummary();
        LoadCurves();
        LoadEval();
        RecommendHint = BuildRecommendHint();
        InitializeModelVersionAndReplayState(project);
        LoadSavedUiParameters(project.RootPath);
        RefreshClassWeightRows();
        RefreshProvenance();
        PropertyChanged += (_, _) => ParametersDirty = true;
    }

    /// <summary>訓練／推理參數在畫面修改後尚未寫入磁碟。</summary>
    public bool ParametersDirty { get; private set; }

    private const string UiTrainConfigFileName = "train-ui-config.json";

    private void LoadSavedUiParameters(string projectRoot)
    {
        try
        {
            var path = Path.Combine(SegmentationTrainingService.NodeDir(projectRoot, _nodeId), UiTrainConfigFileName);
            if (File.Exists(path))
            {
                var saved = JsonFileStore.Read<SegmentationTrainConfig>(path, "訓練參數");
                _train = saved;
                OnPropertyChanged(string.Empty);
            }
        }
        catch (Exception ex)
        {
            _session.Logs.Error("訓練參數", "讀取已保存的訓練參數失敗：\n" + ex, ex);
        }
        ParametersDirty = false;
    }

    /// <summary>把目前畫面上的訓練參數與推理參數寫入節點目錄。離開前選擇「儲存並離開」時呼叫。</summary>
    public void SaveUiParameters()
    {
        var project = _session.ActiveProject;
        if (project is null)
            return;
        var path = Path.Combine(SegmentationTrainingService.NodeDir(project.RootPath, _nodeId), UiTrainConfigFileName);
        CommitClassWeightSettings();
        JsonFileStore.Write(path, _train);
        _session.Training.SaveThresholds(project.RootPath, _nodeId, _infer);
        SyncFlowNodeLabelDecisionMode();
        ParametersDirty = false;
        _session.Logs.Info("已保存訓練／推理參數：節點 " + _nodeId);
    }

    /// <summary>把推理參數裡的分割判定方式寫回流程節點，讓右鍵選單與匯出看到同一設定。</summary>
    private void SyncFlowNodeLabelDecisionMode()
    {
        var project = _session.ActiveProject;
        if (project is null)
            return;
        var node = FlowGraph.FindNode(project.Flow, _nodeId);
        if (node is null)
            return;
        node.LabelDecisionMode = _infer.LabelDecisionMode;
        _session.Flows.Save(project.RootPath, project.Flow);
    }

    /// <summary>使用者選擇不保存時，切換工作區不再自動寫入。</summary>
    public void DiscardUiParameterChanges() => ParametersDirty = false;

    public event Action<string, string>? RequestNotice;
    public event Action? RequestClose;
    public event Action? RequestRefreshCurves;

    public string NodeTitle { get; }
    public ObservableCollection<string> Images { get; } = new();
    public ObservableCollection<string> JumpImages { get; } = new();
    public ObservableCollection<ConfusionCellItem> MatrixCells { get; } = new();
    public ObservableCollection<ClassOverviewRow> ClassRows { get; } = new();
    public ObservableCollection<TrainingCurvePoint> CurvePoints { get; } = new();
    public ObservableCollection<Core.Models.TagDefinition> ImageTags { get; } = new();
    public ObservableCollection<Core.Models.TagDefinition> ViewTags { get; } = new();
    public ObservableCollection<ClassFeatureThreshold> FeatureRows { get; } = new();

    public ICommand ProbeCommand { get; private set; } = null!;
    public ICommand SplitRatioCommand { get; private set; } = null!;
    public ICommand SplitCountCommand { get; private set; } = null!;
    public ICommand SplitBalanceCommand { get; private set; } = null!;
    public ICommand RecommendCommand { get; private set; } = null!;
    public ICommand ClearRecommendCommand { get; private set; } = null!;

    private string _speedEstimateText = "尚未預估；點擊「預估推理速度」可於訓練前實測單張耗時與 FPS。";
    public string SpeedEstimateText
    {
        get => _speedEstimateText;
        private set { _speedEstimateText = value; OnPropertyChanged(); }
    }

    public ICommand EstimateSpeedCommand { get; private set; } = null!;

    public ICommand StartTrainCommand { get; private set; } = null!;
    public ICommand StopTrainCommand { get; private set; } = null!;
    public ICommand InferCommand { get; private set; } = null!;
    public ICommand RecalcCommand { get; private set; } = null!;
    public ICommand SaveAsLabelCommand { get; private set; } = null!;
    public ICommand EvaluateCommand { get; private set; } = null!;
    public ICommand JumpCorrectCommand { get; private set; } = null!;
    public ICommand JumpWrongCommand { get; private set; } = null!;
    public ICommand JumpMissCommand { get; private set; } = null!;
    public ICommand JumpOverCommand { get; private set; } = null!;
    public ICommand CloseCommand { get; private set; } = null!;
    public ICommand SelfTestCommand { get; private set; } = null!;
    public ICommand SelfTestAutoCommand { get; private set; } = null!;
    public ICommand SelfTestCpuCommand { get; private set; } = null!;
    public ICommand SelfTestCudaCommand { get; private set; } = null!;

    /// <summary>目前分割節點識別碼，供流程列重用同一份訓練狀態。</summary>
    public string NodeId => _nodeId;
    public double LastMeasuredInferMs { get; private set; }
    public bool IsBusy => _busy;
    public string JobKind => _jobKind;
    public double JobProgressPercent => _jobProgressPercent;
    public string JobStepText => _jobStepText;
    public string JobRemainingText => _jobRemainingText;
    public event Action? JobProgressChanged;

    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }
    public string DeviceText { get => _deviceText; set => SetProperty(ref _deviceText, value); }
    public string SplitSummary { get => _splitSummary; set => SetProperty(ref _splitSummary, value); }
    public string RecommendHint { get => _recommendHint; set => SetProperty(ref _recommendHint, value); }
    public string CurveSummary { get => _curveSummary; set => SetProperty(ref _curveSummary, value); }
    public string TimingText { get => _timingText; set => SetProperty(ref _timingText, value); }
    public string EvalSummary { get => _evalSummary; set => SetProperty(ref _evalSummary, value); }
    public string MoreTableText { get => _moreTableText; set => SetProperty(ref _moreTableText, value); }
    public string JumpHint { get => _jumpHint; set => SetProperty(ref _jumpHint, value); }
    public int SplitModeIndex { get => _splitModeIndex; set => SetProperty(ref _splitModeIndex, value); }
    public double TrainRatio { get => _trainRatio; set => SetProperty(ref _trainRatio, value); }
    public int TrainCount { get => _trainCount; set => SetProperty(ref _trainCount, value); }
    public int ClassBudget { get => _classBudget; set => SetProperty(ref _classBudget, value); }
    public string NameQuery { get => _nameQuery; set => SetProperty(ref _nameQuery, value); }
    public int ScopeIndex { get => _scopeIndex; set { if (SetProperty(ref _scopeIndex, value)) RebuildMatrix(); } }
    public int LevelIndex { get => _levelIndex; set { if (SetProperty(ref _levelIndex, value)) RebuildMatrix(); } }
    public int DisplayIndex { get => _displayIndex; set { if (SetProperty(ref _displayIndex, value)) RebuildMatrix(); } }
    public string SelectedImageTagId { get => _selectedImageTagId; set { if (SetProperty(ref _selectedImageTagId, value)) RebuildMatrix(); } }
    public string SelectedViewTagId { get => _selectedViewTagId; set { if (SetProperty(ref _selectedViewTagId, value)) RebuildMatrix(); } }

    public int Epochs { get => _train.Epochs; set { _train.Epochs = value; OnPropertyChanged(); } }
    public int BatchSize { get => _train.BatchSize; set { _train.BatchSize = value; OnPropertyChanged(); } }
    public double HardExampleRate { get => _train.HardExampleRate; set { _train.HardExampleRate = value; OnPropertyChanged(); } }
    public int PrecisionLevel { get => _train.PrecisionLevel; set { _train.PrecisionLevel = value; OnPropertyChanged(); } }
    public bool AutoPrecision { get => _train.PrecisionMode == PrecisionLevelMode.AutoRecommend; set { _train.PrecisionMode = value ? PrecisionLevelMode.AutoRecommend : PrecisionLevelMode.Manual; OnPropertyChanged(); } }
    public int CustomWidth { get => _train.CustomInputWidth ?? 0; set { _train.CustomInputWidth = value > 0 ? value : null; OnPropertyChanged(); } }
    public int CustomHeight { get => _train.CustomInputHeight ?? 0; set { _train.CustomInputHeight = value > 0 ? value : null; OnPropertyChanged(); } }
    public int DeviceModeIndex
    {
        get => (int)_train.DeviceMode;
        set { _train.DeviceMode = (ComputeDeviceMode)Math.Clamp(value, 0, 2); OnPropertyChanged(); }
    }
    public int InferDeviceModeIndex
    {
        get => (int)_infer.DeviceMode;
        set { _infer.DeviceMode = (ComputeDeviceMode)Math.Clamp(value, 0, 2); OnPropertyChanged(); }
    }
    public int CpuThreads { get => _train.CpuThreads; set { _train.CpuThreads = value; _infer.CpuThreads = value; OnPropertyChanged(); } }
    public bool ChannelGray { get => _train.ChannelMode == ChannelMode.Grayscale; set { _train.ChannelMode = value ? ChannelMode.Grayscale : ChannelMode.Color; OnPropertyChanged(); } }
    public bool Incremental { get => _train.TrainMode == TrainMode.Incremental; set { _train.TrainMode = value ? TrainMode.Incremental : TrainMode.Regular; OnPropertyChanged(); } }

    public string PretrainedModelPath
    {
        get => _train.PretrainedModelPath ?? "";
        set
        {
            _train.PretrainedModelPath = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasPretrainedModel));
            OnPropertyChanged(nameof(EffectiveLearningRateText));
        }
    }

    public bool HasPretrainedModel => !string.IsNullOrWhiteSpace(_train.PretrainedModelPath);

    public double FineTuneLrScale
    {
        get => _train.FineTuneLrScale;
        set
        {
            _train.FineTuneLrScale = PretrainedWeightsLoader.ClampFineTuneLrScale(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(EffectiveLearningRateText));
        }
    }

    public string EffectiveLearningRateText => HasPretrainedModel
        ? $"微調實際起跑學習率：{_train.GetEffectiveLearningRate():0.######}（基礎 {_train.LearningRate:0.######} × {_train.FineTuneLrScale:0.##}）"
        : $"未指定預訓練權重（將以基礎學習率 {_train.LearningRate:0.######} 從頭訓練）";

    public ICommand? BrowsePretrainedModelCommand { get; private set; }
    public ICommand? ClearPretrainedModelCommand { get; private set; }
    public int ArchitectureIndex
    {
        get => (int)_train.Architecture;
        set { _train.Architecture = (SegmentationArchitecture)Math.Clamp(value, 0, ArchitectureNames.Count - 1); OnPropertyChanged(); OnPropertyChanged(nameof(YoloHint)); OnPropertyChanged(nameof(YoloHintVisible)); NotifyModelUiChanged(); }
    }

    public bool YoloHintVisible => YoloArchitectureHelper.IsYoloSeg(_train.Architecture) || RfDetrSegArchitectureHelper.IsRfDetrSeg(_train.Architecture);
    public string YoloHint
    {
        get
        {
            if (YoloArchitectureHelper.IsYoloSeg(_train.Architecture))
                return YoloWeightCatalog.Probe(_train.Architecture).Message;
            if (RfDetrSegArchitectureHelper.IsRfDetrSeg(_train.Architecture))
                return DetrWeightCatalog.ProbeSeg(_train.Architecture.ToString()).Message;
            return "";
        }
    }

    public int BackboneIndex
    {
        get => _train.Backbone switch
        {
            SegmentationBackbone.RepVgg => 1,
            SegmentationBackbone.RepVggNarrow => 2,
            _ => 0
        };
        set
        {
            _train.Backbone = value switch
            {
                1 => SegmentationBackbone.RepVgg,
                2 => SegmentationBackbone.RepVggNarrow,
                _ => SegmentationBackbone.StandardUNet
            };
            _train.WidthMultiplier = _train.Backbone == SegmentationBackbone.RepVggNarrow ? 0.5 : 1.0;
            OnPropertyChanged();
            NotifyModelUiChanged();
        }
    }

    public int LrScheduleModeIndex
    {
        get => _train.LrScheduleMode == LrScheduleMode.Constant ? 1 : 0;
        set
        {
            _train.LrScheduleMode = value == 1 ? LrScheduleMode.Constant : LrScheduleMode.CosineAnnealing;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsCosineLrSchedule));
        }
    }

    /// <summary>僅於餘弦退火排程時啟用暖身輪數與最低學習率比例輸入。</summary>
    public bool IsCosineLrSchedule => _train.LrScheduleMode == LrScheduleMode.CosineAnnealing;

    public int WarmupEpochs
    {
        get => _train.WarmupEpochs;
        set { _train.WarmupEpochs = Math.Clamp(value, 0, 10000); OnPropertyChanged(); }
    }

    public double MinLrRatio
    {
        get => _train.MinLrRatio;
        set
        {
            _train.MinLrRatio = double.IsFinite(value) ? Math.Clamp(value, 0.0, 1.0) : 0.05;
            OnPropertyChanged();
        }
    }
    public bool StableTransform { get => _train.StableTransform; set { _train.StableTransform = value; OnPropertyChanged(); } }
    public bool UseEma { get => _train.UseEma; set { _train.UseEma = value; OnPropertyChanged(); } }
    public double EmaDecay { get => _train.EmaDecay; set { _train.EmaDecay = value; OnPropertyChanged(); } }
    public bool KeepBestValidationCheckpoint { get => _train.KeepBestValidationCheckpoint; set { _train.KeepBestValidationCheckpoint = value; OnPropertyChanged(); } }

    // ===== P0-3 高解析切片（Tiling）訓練參數 =====
    public bool EnableTiling
    {
        get => _train.EnableTiling;
        set { _train.EnableTiling = value; OnPropertyChanged(); OnPropertyChanged(nameof(TilingOptionsEnabled)); }
    }
    /// <summary>未勾選切片時停用切片寬高與重疊輸入。</summary>
    public bool TilingOptionsEnabled => _train.EnableTiling;
    public int TileWidth { get => _train.TileWidth; set { _train.TileWidth = value; OnPropertyChanged(); } }
    public int TileHeight { get => _train.TileHeight; set { _train.TileHeight = value; OnPropertyChanged(); } }
    public int TileOverlap { get => _train.TileOverlap; set { _train.TileOverlap = value; OnPropertyChanged(); } }
    // ===== P0-6 輸入色彩強化 =====
    /// <summary>「輸入色彩強化」下拉選單項目。</summary>
    public IReadOnlyList<string> ColorPreprocessModeNames { get; } = new[] { "標準 RGB（預設）", "銹水色度強化（CIE Lab）", "螺牙週期紋理抑制（去正常牙紋）" };
    public int ColorPreprocessModeIndex
    {
        get => _train.ColorPreprocessMode switch
        {
            SegmentationColorPreprocessMode.RustLabChroma => 1,
            SegmentationColorPreprocessMode.ThreadPeriodicResidual => 2,
            _ => 0
        };
        set
        {
            _train.ColorPreprocessMode = value switch
            {
                1 => SegmentationColorPreprocessMode.RustLabChroma,
                2 => SegmentationColorPreprocessMode.ThreadPeriodicResidual,
                _ => SegmentationColorPreprocessMode.StandardRgb
            };
            OnPropertyChanged();
        }
    }

    // ===== P0-4 前景瑕疵貼紙（Copy-Paste）資料增強 =====
    public bool EnableDefectCopyPaste
    {
        get => _train.EnableDefectCopyPaste;
        set { _train.EnableDefectCopyPaste = value; OnPropertyChanged(); OnPropertyChanged(nameof(CopyPasteOptionsEnabled)); }
    }
    /// <summary>未勾選瑕疵貼紙增強時停用份數與亮度閾值輸入。</summary>
    public bool CopyPasteOptionsEnabled => _train.EnableDefectCopyPaste;
    public int CopyPasteAugmentedCopies { get => _train.CopyPasteAugmentedCopies; set { _train.CopyPasteAugmentedCopies = Math.Clamp(value, 1, 4); OnPropertyChanged(); } }
    public int CopyPasteMinForegroundLuma { get => _train.CopyPasteMinForegroundLuma; set { _train.CopyPasteMinForegroundLuma = Math.Clamp(value, 0, 128); OnPropertyChanged(); } }

    // ===== P1-1 損失函數模式與像素級困難樣本挖掘（OHEM） =====
    /// <summary>「損失函數模式」下拉選單項目。</summary>
    public IReadOnlyList<string> LossModeNames { get; } = new[]
    {
        "舊版 Focal + Dice（預設）",
        "高召回 Focal + Tversky",
        "加權交叉熵（CE）",
        "Focal（可調 gamma 與每類 alpha）",
        "Dice（每類加權）",
        "CE + Dice（比例可調）",
        "Focal + Dice（比例可調）"
    };
    public int LossModeIndex
    {
        get => (int)_train.LossMode;
        set
        {
            _train.LossMode = (SegmentationLossMode)Math.Clamp(value, 0, 6);
            OnPropertyChanged();
            OnPropertyChanged(nameof(TverskyOptionsEnabled));
            OnPropertyChanged(nameof(FocalOptionsEnabled));
            OnPropertyChanged(nameof(DiceMixEnabled));
        }
    }
    /// <summary>只有選擇高召回 Focal + Tversky 時才啟用 Alpha／Beta 輸入。</summary>
    public bool TverskyOptionsEnabled => _train.LossMode == SegmentationLossMode.FocalTversky;
    public double TverskyAlpha { get => _train.TverskyAlpha; set { _train.TverskyAlpha = value; OnPropertyChanged(); } }
    public double TverskyBeta { get => _train.TverskyBeta; set { _train.TverskyBeta = value; OnPropertyChanged(); } }
    public bool UsePixelOhem
    {
        get => _train.UsePixelOhem;
        set { _train.UsePixelOhem = value; OnPropertyChanged(); OnPropertyChanged(nameof(OhemOptionsEnabled)); }
    }
    /// <summary>未勾選 OHEM 時停用困難背景保留比例輸入。</summary>
    public bool OhemOptionsEnabled => _train.UsePixelOhem;
    public double OhemTopKRatio { get => _train.OhemTopKRatio; set { _train.OhemTopKRatio = value; OnPropertyChanged(); } }

    private string _bestCheckpointSummary = "";
    public string BestCheckpointSummary { get => _bestCheckpointSummary; private set => SetProperty(ref _bestCheckpointSummary, value); }
    /// <summary>曲線圖用來標出最佳輪；沒有最佳權重時為 null。</summary>
    public int? BestEpochForChart { get; private set; }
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
    public int InferencePrecisionModeIndex
    {
        get => _infer.PrecisionMode == InferencePrecisionMode.Fp32 ? 1 : 0;
        set
        {
            _infer.PrecisionMode = value == 1 ? InferencePrecisionMode.Fp32 : InferencePrecisionMode.Auto;
            OnPropertyChanged();
            OnPropertyChanged(nameof(InferNote));
        }
    }
    public bool FastDecisionMode
    {
        get => _infer.FastDecisionMode;
        set { _infer.FastDecisionMode = value; OnPropertyChanged(); }
    }
    public string InferNote => _infer.InferModeHonestyNote;
    public double PixelThreshold { get => _infer.PixelThreshold; set { _infer.PixelThreshold = value; OnPropertyChanged(); } }
    public double RegionThreshold { get => _infer.RegionThreshold; set { _infer.RegionThreshold = value; OnPropertyChanged(); } }
    public IReadOnlyList<string> LabelDecisionModeNames { get; } = ["argmax（先取最高類別）", "類別機率門檻（不必贏過背景）"];
    /// <summary>分割判定方式。0＝argmax，1＝類別機率門檻。預設 argmax，與工作站現行行為相同。</summary>
    public int LabelDecisionModeIndex
    {
        get => (int)_infer.LabelDecisionMode;
        set
        {
            _infer.LabelDecisionMode = value == 1 ? SegmentationLabelDecisionMode.ClassProbabilityThreshold : SegmentationLabelDecisionMode.ArgMax;
            OnPropertyChanged();
            SyncFlowNodeLabelDecisionMode();
        }
    }
    public bool AutoSplitEnabled { get => _infer.AutoSplit.Enabled; set { _infer.AutoSplit.Enabled = value; OnPropertyChanged(); } }

    // ===== P0-1 連通域後處理與缺陷過濾參數（直接綁定已保存的推理設定） =====
    public IReadOnlyList<string> MorphologyNames { get; } = ["不套用", "開運算（去雜點）", "閉運算（補細縫）", "先開後閉", "先閉後開"];
    public int MorphologyIndex { get => (int)_infer.MorphologyOperation; set { _infer.MorphologyOperation = (SegmentationMorphologyOperation)Math.Clamp(value, 0, 4); OnPropertyChanged(); } }
    public int MorphologyRadius { get => _infer.MorphologyRadius; set { _infer.MorphologyRadius = value; OnPropertyChanged(); } }
    public int PostMinArea { get => _infer.MinArea; set { _infer.MinArea = value; OnPropertyChanged(); } }
    public int PostMaxArea { get => _infer.MaxArea; set { _infer.MaxArea = value; OnPropertyChanged(); } }
    public double MinMeanConfidence { get => _infer.MinMeanConfidence; set { _infer.MinMeanConfidence = value; OnPropertyChanged(); } }
    public double MinAspectRatio { get => _infer.MinAspectRatio; set { _infer.MinAspectRatio = value; OnPropertyChanged(); } }
    public double PostMaxAspectRatio { get => _infer.MaxAspectRatio; set { _infer.MaxAspectRatio = value; OnPropertyChanged(); } }
    public double MinBackgroundGrayDiff { get => _infer.MinBackgroundGrayDiff; set { _infer.MinBackgroundGrayDiff = value; OnPropertyChanged(); } }

    /// <summary>顯示「已過濾」區域開關；切換時只重畫疊圖與清單，不改變判定。</summary>
    public bool ShowFilteredRegions
    {
        get => _infer.ShowFilteredRegions;
        set
        {
            _infer.ShowFilteredRegions = value;
            OnPropertyChanged();
            RefreshPostResult(save: true);
        }
    }

    private int _postImageIndex;
    public int PostImageIndex
    {
        get => _postImageIndex;
        set
        {
            if (SetProperty(ref _postImageIndex, value))
                RefreshPostResult(save: false);
        }
    }

    private string _postResultSummary = "尚未檢視後處理結果。請先執行推理，再選擇影像。";
    public string PostResultSummary { get => _postResultSummary; private set => SetProperty(ref _postResultSummary, value); }

    private BitmapSource? _postPreview;
    public BitmapSource? PostPreview { get => _postPreview; private set => SetProperty(ref _postPreview, value); }

    public ObservableCollection<string> PostRegionRows { get; } = new();
    public ICommand? RefreshPostResultCommand { get; private set; }

    public IReadOnlyList<string> ArchitectureNames { get; } =
    [
        "小缺陷模型（SmallDefect）",
        "綜合模型（Comprehensive）",
        "對比模型（Contrast，需雙圖）",
        "YOLO11n-seg（官方預訓練，LibTorch 微調）",
        "YOLO11s-seg（官方預訓練，LibTorch 微調）",
        "RF-DETR-Seg Nano（實例分割，輸入 312）",
        "RF-DETR-Seg Small（實例分割，輸入 384）",
        "RF-DETR-Seg Medium（實例分割，輸入 432）",
        "RF-DETR-Seg Large（實例分割，輸入 504）",
        "RF-DETR-Seg XLarge（實例分割，輸入 624）",
        "RF-DETR-Seg 2XLarge（實例分割，輸入 768）"
    ];
    public IReadOnlyList<string> BackboneNames { get; } = ["標準 UNet（預設）", "可重參數化 RepVGG（推論單卷積融合）", "輕量窄版 RepVGG（0.5×，產線極速）"];
    public IReadOnlyList<string> LrScheduleModeNames { get; } = ["餘弦退火（Cosine Annealing）", "固定學習率（Constant）"];
    public IReadOnlyList<string> InferModeNames { get; } = ["快速啟動", "極速推理（高精度）", "極速推理"];
    public IReadOnlyList<string> InferencePrecisionModeNames { get; } = ["自動（GPU 用 FP16、CPU 用 FP32）", "強制 FP32（單精度）"];
    public IReadOnlyList<string> SplitModeNames { get; } = ["比例劃分", "數量劃分", "自動類間均衡"];
    public IReadOnlyList<string> ScopeNames { get; } = ["所有", "名稱檢索", "視圖 Tag", "圖像 Tag", "訓練集", "測試集"];
    public IReadOnlyList<string> LevelNames { get; } = ["圖片級", "區域級"];
    public IReadOnlyList<string> DisplayNames { get; } = ["數量矩陣", "機率矩陣"];
    public IReadOnlyList<string> DeviceModeNames { get; } = ["Auto（有 CUDA 用 GPU，否則 CPU）", "CUDA（無顯卡時誠實失敗）", "CPU（強制 float32）"];

    public void SelectMatrixCell(ConfusionCellItem item)
    {
        JumpImages.Clear();
        foreach (var id in item.ImageIds)
        {
            JumpImages.Add(DescribeSample(id));
        }

        JumpHint = $"已篩選：人工「{item.GroundTruth}」／推理「{item.Prediction}」，共 {item.ImageIds.Count} 張。";
    }

    private void BrowsePretrainedModel()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "選擇既有模型作為微調起點（.vzseg.pt／.vzmodel）",
            Filter = "預訓練模型 (*.vzmodel;*.pt)|*.vzmodel;*.pt|封裝產線模型 (*.vzmodel)|*.vzmodel|LibTorch 權重檔 (*.pt)|*.pt|所有檔案 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog() == true)
        {
            PretrainedModelPath = dlg.FileName;
            StatusText = $"已選取微調起跑權重：{Path.GetFileName(dlg.FileName)}（實際起跑學習率 {_train.GetEffectiveLearningRate():0.######}）。" + AdoptPretrained(dlg.FileName);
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
        SplitRatioCommand = new RelayCommand(() => ApplySplit(DatasetSplitMode.Ratio));
        SplitCountCommand = new RelayCommand(() => ApplySplit(DatasetSplitMode.Count));
        SplitBalanceCommand = new RelayCommand(() => ApplySplit(DatasetSplitMode.ClassBalance));
        RecommendCommand = new RelayCommand(Recommend);
        ClearRecommendCommand = new RelayCommand(ClearRecommend);
        EstimateSpeedCommand = new RelayCommand(() => _ = EstimateSpeedAsync(), () => !_busy);
        StartTrainCommand = new RelayCommand(() => _ = StartTrainAsync(), CanStartTrain);
        StopTrainCommand = new RelayCommand(() => { _stopRequested = true; VzAiStudio.App.Services.LongOperationHub.Shared.RequestStop(); }, () => _busy);
        InferCommand = new RelayCommand(() => _ = InferAsync(), () => !_busy);
        RecalcCommand = new RelayCommand(RecalcThresholds);
        RefreshPostResultCommand = new RelayCommand(() => RefreshPostResult(save: true));
        SaveAsLabelCommand = new RelayCommand(SaveAsLabel);
        EvaluateCommand = new RelayCommand(Evaluate, () => !_busy);
        BindEvaluationUpgradeCommands();
        BindAutoSearchCommands();
        JumpCorrectCommand = new RelayCommand(() => Jump(_eval?.Aggregate.CorrectImageIds, "正確預測"));
        JumpWrongCommand = new RelayCommand(() => Jump(_eval?.Aggregate.WrongImageIds, "錯誤預測"));
        JumpMissCommand = new RelayCommand(() => Jump(_eval?.Aggregate.MissImageIds, "漏檢"));
        JumpOverCommand = new RelayCommand(() => Jump(_eval?.Aggregate.OverImageIds, "過檢"));
        CloseCommand = new RelayCommand(() => RequestClose?.Invoke());
        SelfTestCommand = new RelayCommand(() => _ = SelfTestAsync("auto"), () => !_busy);
        SelfTestAutoCommand = new RelayCommand(() => _ = SelfTestAsync("auto"), () => !_busy);
        SelfTestCpuCommand = new RelayCommand(() => _ = SelfTestAsync("cpu"), () => !_busy);
        SelfTestCudaCommand = new RelayCommand(() => _ = SelfTestAsync("cuda"), () => !_busy);
        ReloadFeatureRows();
    }

    private void ReloadFeatureRows()
    {
        FeatureRows.Clear();
        foreach (var cls in _labels.Palette.Classes)
        {
            var existing = _infer.FeatureThresholds.FirstOrDefault(f => f.ClassId == cls.Id) ?? new ClassFeatureThreshold { ClassId = cls.Id };
            FeatureRows.Add(existing);
        }

        _infer.FeatureThresholds = FeatureRows.ToList();
    }

    private void RefreshDevice()
    {
        var probe = _session.Training.Native.Probe();
        DeviceText = probe.DllLoaded
            ? $"LibTorch={(probe.HasLibTorch ? "是" : "否")}  CUDA={(probe.CudaAvailable ? "可用" : "不可用")}  nvcuda={(probe.NvCudaPresent ? "有" : "無")}  裝置={probe.DeviceName}  {probe.Message}"
            : probe.Message;
        StatusText = DeviceText;
    }

    private void ApplySplit(DatasetSplitMode mode)
    {
        var project = RequireProject();
        var ids = VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId).Select(i => i.Id).ToList();
        _split = mode switch
        {
            DatasetSplitMode.Count => DatasetSplitService.SplitByCount(ids, TrainCount, _nodeId),
            DatasetSplitMode.ClassBalance => DatasetSplitService.SplitByClassBalance(BuildHints(project), ClassBudget, _nodeId),
            _ => DatasetSplitService.SplitByRatio(ids, TrainRatio, _nodeId)
        };
        var meta = _session.Training.TryLoadMeta(project.RootPath, _nodeId);
        _split.ModelFingerprint = DatasetSplitService.BuildFingerprint(meta);
        _session.Training.SaveSplit(project.RootPath, _split);
        RefreshSplitSummary();
        StatusText = "已保存資料劃分。" + SplitProvenanceHint(project);
    }

    private void Recommend()
    {
        var project = RequireProject();
        var ids = VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId).Select(i => i.Id).ToList();
        _split.RecommendedImageIds = DatasetSplitService.RecommendTrainSet(ids, _split.TrainImageIds);
        _session.Training.SaveSplit(project.RootPath, _split);
        RecommendHint = BuildRecommendHint();
        StatusText = $"已推薦 {_split.RecommendedImageIds.Count} 張（預設 5%）。";
    }

    private void ClearRecommend()
    {
        var project = RequireProject();
        _split.RecommendedImageIds.Clear();
        _session.Training.SaveSplit(project.RootPath, _split);
        RecommendHint = BuildRecommendHint();
        StatusText = "已清空訓練推薦集。";
    }


    /// <summary>P2-2：訓練前以目前參數執行真實原生前向速度預估（背景執行，不卡 UI、不寫檔）。</summary>
    private async Task EstimateSpeedAsync()
    {
        if (_busy)
            return;
        var project = RequireProject();
        _busy = true;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        SpeedEstimateText = "正在背景執行原生前向速度實測（含 Conv+BN 融合），請稍候…";
        StatusText = "正在預估監督分割推理速度…";
        try
        {
            var firstImg = project.Catalog.Images.FirstOrDefault(i => i.Width > 0 && i.Height > 0);
            int sampleW = firstImg?.Width ?? 512;
            int sampleH = firstImg?.Height ?? 512;
            int numClasses = Math.Max(2, _labels.Palette.Classes.Count + 1);
            var cfg = _train;

            var estimator = new InferenceSpeedEstimatorService();
            var res = await Task.Run(() => estimator.EstimateSegmentation(cfg, sampleW, sampleH, numClasses));
            SpeedEstimateText = res.SummaryText;
            if (res.Success)
                LastMeasuredInferMs = res.EstimatedFullImageMs > 0 ? res.EstimatedFullImageMs : res.MedianMs;
            StatusText = res.Success
                ? $"推理速度預估完成：單次 {res.MedianMs:F2} ms" + (res.TilingEnabled ? $"（{res.TileCount} 片整圖約 {res.EstimatedFullImageMs:F1} ms）" : $"（約 {res.Fps:F1} FPS）")
                : res.ErrorMessage;
            JobProgressChanged?.Invoke();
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

    private async Task StartTrainAsync()
    {
        var project = RequireProject();
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        if (_busy || !hub.TryBegin("分割訓練", "正在準備訓練樣本…", out var token))
        {
            if (_busy)
                StatusText = "已有作業執行中，請等待完成或先按「停止」。";
            else
                StatusText = "已有其他長時間作業執行中，請等待完成或先按「停止」。";
            return;
        }

        _session.Logs.Info("開始訓練：分割節點 " + _nodeId);
        if (_train.Architecture == SegmentationArchitecture.Contrast)
        {
            RequestNotice?.Invoke("對比模型", "對比模型需要雙圖參考。目前工作區是單圖，已誠實拒絕訓練。");
            hub.Finish("失敗", "對比模型需要雙圖參考，已拒絕訓練。");
            return;
        }

        _busy = true;
        _stopRequested = false;
        BeginJob("train", Math.Max(1, _train.Epochs), "正在準備訓練樣本…");
        StatusText = "正在準備訓練樣本…";
        string outcome = "完成";
        string finalStatus = StatusText;
        try
        {
            EnsureSplitBeforeTrain(project);
            CommitClassWeightSettings();
            var samples = await Task.Run(() => BuildTrainSamples(project), token);
            var valSamples = await Task.Run(() => BuildValidationSamples(project), token);
            var replayPool = await Task.Run(() => BuildReplayPoolIfNeeded(project, samples), token);
            if (samples.Count == 0)
            {
                RequestNotice?.Invoke("訓練", "沒有可用的訓練樣本。請先完成資料劃分與標注。");
                outcome = "失敗";
                finalStatus = "沒有可用的訓練樣本。";
                StatusText = finalStatus;
                return;
            }

            if (!GrayColorTrainUi.ConfirmIfNeeded(
                    System.Windows.Application.Current?.MainWindow,
                    _train.ChannelMode == ChannelMode.Grayscale,
                    samples.Concat(valSamples).Select(s => s.Channels),
                    _session.Logs))
            {
                outcome = "已取消";
                finalStatus = "已取消訓練。";
                StatusText = finalStatus;
                return;
            }

            StatusText = valSamples.Count > 0
                ? $"正在訓練 準備中（訓練 {samples.Count} 張／驗證 {valSamples.Count} 張）…"
                : $"正在訓練 準備中（訓練 {samples.Count} 張，無驗證集）…";
            hub.Report(StatusText, 0, 0, "", force: true);
            CurvePoints.Clear();
            int lastEpochLogged = -1;
            var result = await Task.Run(() => _session.Training.Train(
                project, _nodeId, _train, samples,
                () => _stopRequested || token.IsCancellationRequested,
                null,
                validationSamples: valSamples, replaySamplePool: replayPool,
                detailedProgress: p =>
                {
                    // 以「已完成輪數＋本輪批次比例」計算真實進度；批次進度不寫入曲線。
                    double doneEpochs = p.IsBatch
                        ? Math.Max(0, p.Epoch - 1) + p.EpochFraction
                        : p.Epoch;
                    TrainingCurvePoint? point = null;
                    if (!p.IsBatch)
                    {
                        try
                        {
                            using var doc = System.Text.Json.JsonDocument.Parse(string.IsNullOrWhiteSpace(p.Json) ? "{}" : p.Json);
                            point = SegmentationTrainingService.ReadCurvePoint(doc.RootElement);
                        }
                        catch (System.Text.Json.JsonException)
                        {
                            point = new TrainingCurvePoint
                            {
                                Epoch = p.Epoch,
                                Loss = p.Loss,
                                PixelRecall = double.IsFinite(p.Recall) ? p.Recall : 0,
                                PixelPrecision = double.IsFinite(p.Precision) ? p.Precision : 0,
                                PixelRecallAvailable = double.IsFinite(p.Recall),
                                PixelPrecisionAvailable = double.IsFinite(p.Precision)
                            };
                        }
                    }

                    string recallText = point is null
                        ? ""
                        : FormatMetric(point.PixelRecallAvailable, point.PixelRecall, point.PixelRecallUnavailableReason);
                    string precisionText = point is null
                        ? ""
                        : FormatMetric(point.PixelPrecisionAvailable, point.PixelPrecision, point.PixelPrecisionUnavailableReason);
                    string text = p.IsBatch
                        ? $"正在訓練 第 {p.Epoch}/{p.TotalEpochs} 輪，批次 {p.Batch}/{p.Batches}  Loss={p.Loss:0.####}"
                        : $"正在訓練 第 {p.Epoch}/{p.TotalEpochs} 輪  Loss={p.Loss:0.####}  Recall={recallText}  Precision={precisionText}";
                    hub.Report(text, doneEpochs, Math.Max(1, p.TotalEpochs), $"第 {p.Epoch}/{p.TotalEpochs} 輪");
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                        ReportJobProgress((int)Math.Round(doneEpochs), Math.Max(1, p.TotalEpochs), $"第 {p.Epoch}/{p.TotalEpochs} 輪"));
                    if (p.IsBatch || point is null)
                        return;
                    if (p.Epoch != lastEpochLogged)
                        lastEpochLogged = p.Epoch;
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        StatusText = $"Epoch {p.Epoch}/{p.TotalEpochs}  Loss={p.Loss:0.####}  Recall={recallText}  Precision={precisionText}";
                        CurvePoints.Add(point);
                        CurveSummary = $"即時曲線：第 {p.Epoch}/{p.TotalEpochs} 輪  Loss={p.Loss:0.####}";
                        RequestRefreshCurves?.Invoke();
                    });
                }));

            bool stopped = token.IsCancellationRequested || _stopRequested ||
                           (result.Json?.Contains("\"stopped\":true", StringComparison.Ordinal) ?? false);
            if (!result.Success)
            {
                RequestNotice?.Invoke("訓練失敗", result.Message);
                StatusText = result.Message;
                outcome = "失敗";
                finalStatus = result.Message;
                _session.Logs.Error("分割訓練", "訓練失敗：" + result.Message);
                return;
            }

            _split = _session.Training.LoadSplitOrDefault(project.RootPath, _nodeId);
            RefreshSplitSummary();
            LoadCurves();
            LoadEval();
            RecommendHint = BuildRecommendHint();
            RefreshModelVersions();
            RefreshProvenance();
            if (stopped)
            {
                bool saved = NativeSegmentationBridge.DidSaveCheckpoint(result.Json);
                StatusText = saved
                    ? "訓練已停止。已保留最後一個完整輪次的檢查點，可稍後用「繼續訓練／加輪次」接續。"
                    : "訓練已停止。尚未完成任何新的完整輪次，既有模型與檢查點未被覆寫。";
                outcome = "已停止";
                finalStatus = StatusText;
            }
            else
            {
                var eval = _session.Training.TryLoadEval(project.RootPath, _nodeId);
                StatusText = "訓練完成，已寫入真實曲線、權重、資料劃分、評估報告與模型版本快照。" + ProvenanceSuffix(project);
                if (!string.IsNullOrWhiteSpace(eval?.Aggregate.ForegroundWarning))
                {
                    StatusText += " " + eval!.Aggregate.ForegroundWarning;
                    RequestNotice?.Invoke("訓練完成", eval.Aggregate.ForegroundWarning);
                }
                finalStatus = StatusText;
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = "訓練已停止。尚未進入原生訓練，既有模型未被修改。";
            outcome = "已停止";
            finalStatus = StatusText;
        }
        catch (Exception ex)
        {
            _session.Logs.Error("分割訓練", "訓練發生例外：" + ex.Message, ex);
            RequestNotice?.Invoke("訓練失敗", ex.Message);
            StatusText = "訓練失敗：" + ex.Message;
            outcome = "失敗";
            finalStatus = StatusText;
        }
        finally
        {
            EndJob();
            hub.Finish(outcome, finalStatus);
        }
        _session.Logs.Info("結束訓練：分割節點 " + _nodeId + "，狀態：" + StatusText);
    }

    private async Task InferAsync()
    {
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        var project = RequireProject();
        if (_busy || !hub.TryBegin("分割全資料夾推論", "正在準備推理…", out var token))
        {
            StatusText = "已有長時間作業執行中，請等待完成或先按「停止」。";
            return;
        }

        _session.Logs.Info("開始推論：分割節點 " + _nodeId);
        _busy = true;
        _stopRequested = false;
        int inferTotal = Math.Max(1, VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId).Count());
        BeginJob("infer", inferTotal, "正在推理…");
        StatusText = "正在推理…";
        string outcome = "完成";
        string finalStatus = StatusText;
        try
        {
            _infer.FeatureThresholds = FeatureRows.ToList();
            _session.Training.SaveThresholds(project.RootPath, _nodeId, _infer);
            var times = new List<double>();
            int fastNgCount = 0;
            // 上游啟用動態裁切時逐一個體推理；極速判定只支援整張圖，此時改走一般推理。
            var dynamicCore = VzAiStudio.Core.Viewing.DynamicCropResolver.FindActive(project, _nodeId) is null
                ? null : new VzAiStudio.Core.Inference.OneClickInferenceService(_session);
            // 定位目標需要區域數量，也不走只回報 OK／NG 的極速判定。
            bool locateTarget = FlowNodeRoles.IsLocateTarget(project, _nodeId);
            bool fastMode = _infer.FastDecisionMode && dynamicCore is null && !locateTarget;
            int targetTotal = 0, missingTargets = 0;
            var images = VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId).ToList();
            int total = images.Count;
            int done = 0;
            _session.Training.PreloadRfDetrSeg(project, _nodeId, _infer);
            foreach (var image in images)
            {
                if (token.IsCancellationRequested)
                {
                    outcome = "已停止";
                    StatusText = $"推理已停止：已完成 {done}/{total} 張。已完成的推理結果都已保存，可再次啟動繼續。";
                    finalStatus = StatusText;
                    return;
                }

                var path = ProjectService.ResolveImagePath(project.RootPath, image);
                done++;
                hub.Report($"正在推理 影像 {done}/{total}：{image.FileName}", done - 1, total, $"影像 {done}/{total}");
                if (!File.Exists(path))
                    continue;

                // 讀圖與轉 RGB 也放到背景執行緒，避免大圖解碼卡住 UI。
                var loaded = await Task.Run(() =>
                {
                    try
                    {
                        var bmp = _loader.LoadFullImage(path);
                        return RgbImageBufferConverter.FromBitmap(bmp);
                    }
                    catch
                    {
                        return null;
                    }
                }, token);
                if (loaded is null)
                    continue;
                var rgb = loaded;
                if (fastMode)
                {
                    var fast = await Task.Run(() => _session.Training.InferImageFast(
                        project, _nodeId, rgb.Rgb, rgb.Width, rgb.Height, 3, _infer));
                    if (!fast.Success)
                    {
                        RequestNotice?.Invoke("推理失敗", fast.Message);
                        StatusText = fast.Message;
                        outcome = "失敗";
                        finalStatus = fast.Message;
                        return;
                    }
                    times.Add(fast.ElapsedMs);
                    if (fast.Items.Any(it => it.IsNg))
                        fastNgCount++;
                }
                else
                {
                    var result = dynamicCore is not null
                        ? await Task.Run(() => dynamicCore.InferSegmentationInDynamicViews(project, _nodeId, image.Id, rgb, _infer))
                        : await Task.Run(() => _session.Training.InferImage(
                        project, _nodeId, image.Id, rgb.Rgb, rgb.Width, rgb.Height, 3, _infer, _train));
                    if (!result.Success)
                    {
                        RequestNotice?.Invoke("推理失敗", result.Message);
                        StatusText = result.Message;
                        outcome = "失敗";
                        finalStatus = result.Message;
                        return;
                    }

                    var cached = _session.Training.TryLoadPrediction(project.RootPath, _nodeId, image.Id);
                    if (cached is not null)
                        times.Add(cached.ElapsedMs);
                    if (locateTarget && cached is not null)
                    {
                        int found = await Task.Run(() => FlowNodeRoles.CountTargets(project, _nodeId,
                            _session.Training.RecalcFromCache(project.RootPath, _nodeId, image.Id, _infer).Regions.Select(r => ((int)r.ClassId, (int)r.Area))));
                        targetTotal += found;
                        if (found == 0) missingTargets++;
                    }
                }
                hub.Report($"正在推理 影像 {done}/{total}：{image.FileName}", done, total, $"影像 {done}/{total}");
                ReportJobProgress(done, total, $"推論 {done}/{total} 張");
            }

            // 最後一張推理完成後仍要整理並寫入耗時統計；如實顯示目前階段，避免停在「影像 N/N 100%」看起來像卡住。
            hub.Report("正在整理推理結果…", total, Math.Max(1, total), $"影像 {total}/{total}", force: true);
            StatusText = "正在整理推理結果…";
            var timesSnapshot = times.ToList();
            var eval = await Task.Run(() =>
            {
                var loadedEval = _session.Training.TryLoadEval(project.RootPath, _nodeId) ?? new EvaluationReport { NodeId = _nodeId };
                loadedEval.Timing.ImageAvgMs = timesSnapshot.Count == 0 ? 0 : timesSnapshot.Average();
                loadedEval.Timing.ImageMaxMs = timesSnapshot.Count == 0 ? 0 : timesSnapshot.Max();
                _session.Training.SaveEval(project.RootPath, loadedEval);
                return loadedEval;
            });
            StatusText = fastMode
                ? $"極速判定完成，共 {times.Count} 張（NG {fastNgCount}／OK {times.Count - fastNgCount}，平均 {eval.Timing.ImageAvgMs:0.0} ms）。此模式不輸出熱圖，需檢視熱圖或重調閾值請關閉極速判定。"
                : locateTarget
                ? $"定位目標推理完成，共 {times.Count} 張，找到 {targetTotal} 個個體" + (missingTargets > 0 ? $"，其中 {missingTargets} 張找不到個體。" : "。")
                : $"推理完成，共 {times.Count} 張。變更閾值可立即重算，不必重跑 GPU。";
            finalStatus = StatusText;
        }
        catch (OperationCanceledException)
        {
            StatusText = "推理已停止。已完成的推理結果都已保存，可再次啟動。";
            outcome = "已停止";
            finalStatus = StatusText;
        }
        catch (Exception ex)
        {
            _session.Logs.Error("分割推論", "推理發生例外：" + ex.Message, ex);
            RequestNotice?.Invoke("推理失敗", ex.Message);
            outcome = "失敗";
            finalStatus = "推理失敗：" + ex.Message;
        }
        finally
        {
            EndJob();
            hub.Finish(outcome, finalStatus);
        }
        _session.Logs.Info("結束推論：分割節點 " + _nodeId + "，狀態：" + StatusText);
    }

    /// <summary>開始一筆長時間作業，並立刻通知流程列與底部進度列。</summary>
    private void BeginJob(string kind, int totalSteps, string stepText)
    {
        _jobKind = kind;
        _jobTotalSteps = Math.Max(1, totalSteps);
        _jobStartedUtc = DateTime.UtcNow;
        _jobStepText = stepText;
        _jobProgressPercent = 0;
        _jobRemainingText = FlowNodeTimeEstimator.FormatRemaining(null);
        NotifyJobProgress();
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>依已完成步數與真實經過時間更新進度與剩餘時間。</summary>
    private void ReportJobProgress(int completed, int total, string stepText)
    {
        _jobTotalSteps = Math.Max(1, total);
        _jobStepText = stepText;
        _jobProgressPercent = FlowNodeTimeEstimator.ProgressPercent(completed, _jobTotalSteps);
        double elapsedMs = (DateTime.UtcNow - _jobStartedUtc).TotalMilliseconds;
        _jobRemainingText = FlowNodeTimeEstimator.FormatRemaining(
            FlowNodeTimeEstimator.RemainingMs(elapsedMs, completed, _jobTotalSteps));
        StatusText = $"{stepText}  {_jobRemainingText}";
        NotifyJobProgress();
    }

    /// <summary>結束長時間作業並恢復閒置狀態。</summary>
    private void EndJob()
    {
        _busy = false;
        _jobKind = "";
        _jobTotalSteps = 0;
        _jobProgressPercent = 0;
        _jobStepText = "";
        _jobRemainingText = "";
        NotifyJobProgress();
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    private void NotifyJobProgress()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(JobKind));
        OnPropertyChanged(nameof(JobProgressPercent));
        OnPropertyChanged(nameof(JobStepText));
        OnPropertyChanged(nameof(JobRemainingText));
        JobProgressChanged?.Invoke();
    }

    private void RecalcThresholds()
    {
        var project = RequireProject();
        _infer.FeatureThresholds = FeatureRows.ToList();
        _infer.Clamp();
        _session.Training.SaveThresholds(project.RootPath, _nodeId, _infer);
        int ok = 0;
        foreach (var image in VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId))
        {
            if (!_session.Training.HasPrediction(project.RootPath, _nodeId, image.Id))
                continue;
            _session.Training.RecalcFromCache(project.RootPath, _nodeId, image.Id, _infer);
            ok++;
        }

        StatusText = ok == 0
            ? "沒有推理快取，無法只改閾值重算。請先執行推理。"
            : $"已依新閾值重算 {ok} 張，未重跑 GPU 推理。";
        Evaluate();
    }

    private void SaveAsLabel()
    {
        var project = RequireProject();
        int applied = 0;
        string last = "目前尚無測試結果可保存為標注。請先執行推理。";
        foreach (var image in VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId))
        {
            if (!_session.Training.HasPrediction(project.RootPath, _nodeId, image.Id))
                continue;
            var canvas = LoadTrainingCanvas(project, image.Id,
                Math.Max(1, image.Width), Math.Max(1, image.Height));
            var editor = new SegmentationEditorState(_labels, canvas);
            var result = SaveTestResultAsLabel.Execute(
                _session.Training, _session.Segmentations, project, _labels, image.Id, ViewClipBuilder.FullViewId, canvas, editor, _infer);
            last = result.Message;
            if (result.Applied)
                applied++;
        }

        var message = applied == 0 ? last : $"已將 {applied} 張測試結果寫回缺陷標注圖層。";
        RequestNotice?.Invoke("保存測試結果為標注", message);
        StatusText = message;
    }

    private async void Evaluate()
    {
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        var project = RequireProject();
        if (_busy || !hub.TryBegin("分割評估", "正在準備評估…", out var token))
        {
            StatusText = "已有長時間作業執行中，請等待完成或先按「停止」。";
            return;
        }

        _busy = true;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        _session.Logs.Info("開始評估：分割節點 " + _nodeId);
        string outcome = "完成";
        string finalStatus = "已更新評估。";
        try
        {
            _infer.FeatureThresholds = FeatureRows.ToList();
            var infer = _infer;
            var images = VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId).ToList();
            int total = images.Count;
            var computed = await Task.Run(() =>
            {
                var samples = new List<EvaluationImageSample>();
                var evalCrop = VzAiStudio.Core.Viewing.DynamicCropResolver.FindActive(project, _nodeId);
                int done = 0;
                foreach (var image in images)
                {
                    token.ThrowIfCancellationRequested();
                    done++;
                    hub.Report($"正在評估 影像 {done}/{total}：{image.FileName}", done - 1, total, $"影像 {done}/{total}");
                    if (evalCrop is { } ec)
                    {
                        samples.AddRange(VzAiStudio.Core.Viewing.InstanceSampleBuilder.BuildEval(project, _session.Training, _nodeId, ec, image,
                            (w, h) => LoadTrainingCanvas(project, image.Id, w, h), _split, infer, false));
                        continue;
                    }
                    if (image.Width <= 0 || image.Height <= 0)
                        continue;
                    var canvas = LoadTrainingCanvas(project, image.Id, image.Width, image.Height);
                    ushort[] pred = new ushort[image.Width * image.Height];
                    if (_session.Training.HasPrediction(project.RootPath, _nodeId, image.Id))
                        pred = _session.Training.RecalcFromCache(project.RootPath, _nodeId, image.Id, infer).Mask;
                    samples.Add(new EvaluationImageSample
                    {
                        ImageId = image.Id,
                        FileName = image.FileName,
                        ImageTagIds = image.TagIds?.ToList() ?? [],
                        ViewTagIds = CollectViewTags(project, image.Id),
                        InTrainSet = _split.TrainImageIds.Contains(image.Id),
                        InTestSet = _split.TestImageIds.Contains(image.Id),
                        Width = image.Width,
                        Height = image.Height,
                        GroundTruth = canvas.Defect,
                        Prediction = pred,
                        Ignore = canvas.Ignore
                    });
                    hub.Report($"正在評估 影像 {done}/{total}：{image.FileName}", done, total, $"影像 {done}/{total}");
                }

                token.ThrowIfCancellationRequested();
                // 逐張讀取結束後仍有彙總、混淆矩陣與詳細指標要算；進度如實標示目前階段。
                hub.Report("正在整理評估結果…", total, Math.Max(1, total), $"影像 {total}/{total}", force: true);
                var names = _labels.Palette.Classes.ToDictionary(c => c.Id, c => c.Name);
                var timing = _session.Training.TryLoadEval(project.RootPath, _nodeId)?.Timing ?? new ModelTimingStats();
                var report = SegmentationEvaluationEngine.Evaluate(_nodeId, samples, names, timing);
                report.BySource = VzAiStudio.Core.ExternalData.SourceEvaluation.Evaluate(project, _nodeId, samples, names);
                token.ThrowIfCancellationRequested();
                hub.Report("正在計算詳細評估指標與閾值曲線…", total, Math.Max(1, total), $"影像 {total}/{total}", force: true);
                var detailedSamples = BuildDetailedSamples(project, token, hub);
                token.ThrowIfCancellationRequested();
                var detailed = SegmentationEvaluationEngine.EvaluateDetailed(detailedSamples, infer);
                token.ThrowIfCancellationRequested();
                return (report, detailed, count: evalCrop is null ? -1 : samples.Count);
            }, token);

            _eval = computed.report;
            _session.Training.SaveEval(project.RootPath, _eval);
            EvalSummary =
                $"訓練精確率 {PixelMetricCalculator.FormatPercent(_eval.Aggregate.TrainPrecisionAvailable, _eval.Aggregate.TrainPrecision, _eval.Aggregate.TrainPrecisionUnavailableReason)}／召回率 {PixelMetricCalculator.FormatPercent(_eval.Aggregate.TrainRecallAvailable, _eval.Aggregate.TrainRecall, _eval.Aggregate.TrainRecallUnavailableReason)}\n" +
                $"測試精確率 {PixelMetricCalculator.FormatPercent(_eval.Aggregate.TestPrecisionAvailable, _eval.Aggregate.TestPrecision, _eval.Aggregate.TestPrecisionUnavailableReason)}／召回率 {PixelMetricCalculator.FormatPercent(_eval.Aggregate.TestRecallAvailable, _eval.Aggregate.TestRecall, _eval.Aggregate.TestRecallUnavailableReason)}\n" +
                $"圖像正確 {_eval.Aggregate.ImageCorrect}（{_eval.Aggregate.ImageCorrectRatio:P1}）／錯誤 {_eval.Aggregate.ImageWrong}（{_eval.Aggregate.ImageWrongRatio:P1}）\n" +
                $"區域漏檢 {_eval.Aggregate.RegionMiss}／過檢 {_eval.Aggregate.RegionOver}" +
                ImageCorrectNote(_eval) +
                (string.IsNullOrWhiteSpace(_eval.Aggregate.ForegroundWarning) ? "" : "\n" + _eval.Aggregate.ForegroundWarning) +
                (_eval.BySource is null ? "" : "\n依來源分開統計：\n" + VzAiStudio.Core.ExternalData.SourceEvaluation.Describe(_eval.BySource));
            ClassRows.Clear();
            foreach (var row in _eval.ClassOverview)
                ClassRows.Add(row);
            MoreTableText = string.Join("\n", _eval.MoreTable.Select(FormatMoreRow));
            TimingText = $"總耗時 {_eval.Timing.TotalMs:0} ms；單圖平均 {_eval.Timing.ImageAvgMs:0}／最大 {_eval.Timing.ImageMaxMs:0} ms；單輪平均 {_eval.Timing.EpochAvgMs:0}／最大 {_eval.Timing.EpochMaxMs:0} ms";
            RebuildMatrix();
            ApplyDetailedEvaluation(computed.detailed);
            StatusText = computed.count < 0 ? "已更新評估。" : $"已更新評估：以個體為單位，共 {computed.count} 個樣本。";
            finalStatus = StatusText;
        }
        catch (OperationCanceledException)
        {
            StatusText = "評估已停止。先前已保存的評估結果未被修改。";
            outcome = "已停止";
            finalStatus = StatusText;
        }
        catch (Exception ex)
        {
            _session.Logs.Error("分割評估", "評估發生例外：" + ex.Message, ex);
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
        _session.Logs.Info("結束評估：分割節點 " + _nodeId + "，狀態：" + StatusText);
    }


    private void RebuildMatrix()
    {
        if (_eval is null)
            return;
        var project = _session.ActiveProject;
        if (project is null)
            return;
        var samples = new List<EvaluationImageSample>();
        var evalCrop = VzAiStudio.Core.Viewing.DynamicCropResolver.FindActive(project, _nodeId);
        foreach (var image in VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId))
        {
            if (evalCrop is { } ec)
            {
                samples.AddRange(VzAiStudio.Core.Viewing.InstanceSampleBuilder.BuildEval(project, _session.Training, _nodeId, ec, image,
                    (w, h) => LoadTrainingCanvas(project, image.Id, w, h), _split, _infer, false));
                continue;
            }
            if (image.Width <= 0 || image.Height <= 0)
                continue;
            var canvas = LoadTrainingCanvas(project, image.Id, image.Width, image.Height);
            ushort[] pred = new ushort[image.Width * image.Height];
            if (_session.Training.HasPrediction(project.RootPath, _nodeId, image.Id))
                pred = _session.Training.RecalcFromCache(project.RootPath, _nodeId, image.Id, _infer).Mask;
            samples.Add(new EvaluationImageSample
            {
                ImageId = image.Id,
                FileName = image.FileName,
                ImageTagIds = image.TagIds?.ToList() ?? [],
                ViewTagIds = CollectViewTags(project, image.Id),
                InTrainSet = _split.TrainImageIds.Contains(image.Id),
                InTestSet = _split.TestImageIds.Contains(image.Id),
                Width = image.Width,
                Height = image.Height,
                GroundTruth = canvas.Defect,
                Prediction = pred,
                Ignore = canvas.Ignore
            });
        }

        var names = _labels.Palette.Classes.ToDictionary(c => c.Id, c => c.Name);
        _matrix = SegmentationEvaluationEngine.BuildConfusion(
            samples, names, (ConfusionScope)ScopeIndex, (ConfusionLevel)LevelIndex, (ConfusionDisplayMode)DisplayIndex,
            NameQuery, SelectedImageTagId, SelectedViewTagId);
        MatrixCells.Clear();
        foreach (var cell in _matrix.Cells.OrderBy(c => c.GroundTruth).ThenBy(c => c.Prediction))
        {
            MatrixCells.Add(new ConfusionCellItem
            {
                GroundTruth = cell.GroundTruth,
                Prediction = cell.Prediction,
                ImageIds = cell.ImageIds,
                Display = DisplayIndex == 1 ? cell.Probability.ToString("P1") : cell.Count.ToString()
            });
        }
    }

    private void Jump(List<string>? ids, string title)
    {
        JumpImages.Clear();
        foreach (var id in ids ?? [])
        {
            JumpImages.Add(DescribeSample(id));
        }

        JumpHint = title + " 對應影像清單。";
    }

    private async Task SelfTestAsync(string deviceMode)
    {
        _busy = true;
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "VzAiStudioSelfTest", Guid.NewGuid().ToString("N"));
            var result = await Task.Run(() => _session.Training.Native.RunSelfTest(dir, deviceMode));
            RequestNotice?.Invoke("LibTorch 自我測試（" + deviceMode + "）", result.Success ? result.Json : result.Message);
        }
        finally
        {
            _busy = false;
        }
    }

    private List<string> CollectViewTags(OpenProjectState project, string imageId)
    {
        var tags = new List<string>();
        foreach (var edge in FlowGraph.Incoming(project.Flow, _nodeId))
        {
            var node = FlowGraph.FindNode(project.Flow, edge.FromNodeId);
            if (node is null || !string.Equals(node.TypeId, ToolRegistry.ViewConverterTypeId, StringComparison.OrdinalIgnoreCase))
                continue;
            var doc = _session.ViewConverters.PeekOrDefault(project.RootPath, node.Id);
            if (doc.Images.TryGetValue(imageId, out var state))
            {
                foreach (var view in state.Views)
                    tags.AddRange(view.ViewTagIds ?? []);
            }
        }

        return tags.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>尚未劃分時依預設 80% 寫入真實訓練／測試清單，避免 split.json 空白。</summary>
    private void EnsureSplitBeforeTrain(OpenProjectState project)
    {
        var ids = project.Catalog.Images.Select(i => i.Id).ToList();
        var ensured = DatasetSplitService.EnsureSplit(_split, ids, _nodeId, TrainRatio);
        if (ensured.TrainImageIds.Count == _split.TrainImageIds.Count &&
            ensured.TestImageIds.Count == _split.TestImageIds.Count)
            return;
        _split = ensured;
        _session.Training.SaveSplit(project.RootPath, _split);
        RefreshSplitSummary();
    }

    private static string FormatMetric(bool available, double value, string reason) =>
        available ? value.ToString("0.###") : "無法計算：" + (string.IsNullOrWhiteSpace(reason) ? "分母為 0" : reason);

    /// <summary>舊報告若標注數為 0 仍寫召回率 1，顯示時改成無法計算。</summary>
    private static string FormatMoreRow(EvaluationMoreRow r)
    {
        bool pixelRecallOk = r.PixelRecallAvailable && r.LabeledCount > 0;
        bool regionRecallOk = r.RegionRecallAvailable && r.LabeledCount > 0;
        string pixelRecallReason = pixelRecallOk
            ? r.PixelRecallUnavailableReason
            : (string.IsNullOrWhiteSpace(r.PixelRecallUnavailableReason) ? PixelMetricCalculator.NoGroundTruthForegroundReason : r.PixelRecallUnavailableReason);
        string regionRecallReason = regionRecallOk
            ? r.RegionRecallUnavailableReason
            : (string.IsNullOrWhiteSpace(r.RegionRecallUnavailableReason) ? "標註中沒有前景區域，區域召回率無法計算" : r.RegionRecallUnavailableReason);
        return $"{r.SplitName}：像素召回 {PixelMetricCalculator.FormatPercent(pixelRecallOk, r.PixelRecall, pixelRecallReason)} 精確率 {PixelMetricCalculator.FormatPercent(r.PixelPrecisionAvailable, r.PixelPrecision, r.PixelPrecisionUnavailableReason)} 標注數 {r.LabeledCount} 召回數 {r.RecalledCount} 區域精確率 {PixelMetricCalculator.FormatPercent(r.RegionPrecisionAvailable, r.RegionPrecision, r.RegionPrecisionUnavailableReason)} 區域召回率 {PixelMetricCalculator.FormatPercent(regionRecallOk, r.RegionRecall, regionRecallReason)}";
    }

    /// <summary>圖級全對只代表 OK／NG 一致；沒有前景標註時不可當成缺陷都檢出。</summary>
    private static string ImageCorrectNote(EvaluationReport eval)
    {
        if (eval.Aggregate.ImageCorrect <= 0)
            return "";
        if (eval.Aggregate.TestRecallAvailable || eval.Aggregate.TrainRecallAvailable)
            return "";
        return "\n圖級正確只代表 OK／NG 判定一致；像素召回無法計算時，不能把全對當成缺陷都檢出。";
    }

    private List<SegmentationTrainSample> BuildTrainSamples(OpenProjectState project)
    {
        var ids = _split.TrainImageIds.Count > 0 ? _split.TrainImageIds : VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId).Select(i => i.Id).ToList();
        return BuildSamplesForIds(project, FlowNodeImageScopes.Filter(project, _nodeId, ids));
    }

    private List<SegmentationTrainSample> BuildValidationSamples(OpenProjectState project)
    {
        if (_split.TestImageIds.Count == 0)
            return [];
        return BuildSamplesForIds(project, FlowNodeImageScopes.Filter(project, _nodeId, _split.TestImageIds));
    }

    private List<SegmentationTrainSample> BuildSamplesForIds(OpenProjectState project, IReadOnlyList<string> ids)
    {
        var list = new List<SegmentationTrainSample>();
        var dynamicCrop = VzAiStudio.Core.Viewing.DynamicCropResolver.FindActive(project, _nodeId);
        var dynamicCore = dynamicCrop is null ? null : new VzAiStudio.Core.Inference.OneClickInferenceService(_session);
        foreach (var id in ids)
        {
            var image = project.Catalog.Images.FirstOrDefault(i => i.Id == id);
            if (image is null)
                continue;
            var path = ProjectService.ResolveImagePath(project.RootPath, image);
            if (!File.Exists(path))
                continue;
            var loadedRgb = VzAiStudio.App.Services.TrainingImageCacheBridge.TryLoadForTraining(path, _loader);
            if (loadedRgb is null)
                continue;
            var rgb = loadedRgb;
            var canvas = LoadTrainingCanvas(project, image.Id, rgb.Width, rgb.Height);
            if (dynamicCrop is { } dc && dynamicCore is not null)
            {
                // 第二段分割以「原圖＋視圖 id」為單位，每個個體是獨立樣本。
                var crop = VzAiStudio.Core.Viewing.DynamicCropResolver.Resolve(project, dc.Id, dc.Doc, image.Id, rgb,
                    src => dynamicCore.InferDecoded(project, src, image.Id, image.Id, image.Id, rgb));
                list.AddRange(VzAiStudio.Core.Viewing.InstanceSampleBuilder.BuildTrain(image.Id, rgb, canvas, crop.Views));
                continue;
            }
            var sample = new SegmentationTrainSample
            {
                ImageId = image.Id,
                Width = rgb.Width,
                Height = rgb.Height,
                Channels = rgb.ModelChannels,
                Image = rgb.ModelBytes,
                Label = canvas.Defect,
                Focus = canvas.Focus,
                Ignore = canvas.Ignore
            };
            list.Add(sample);
        }

        return list;
    }

    private List<DatasetSplitService.ImageClassHint> BuildHints(OpenProjectState project)
    {
        var list = new List<DatasetSplitService.ImageClassHint>();
        foreach (var image in VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId))
        {
            var hint = new DatasetSplitService.ImageClassHint { ImageId = image.Id };
            if (image.Width > 0 && image.Height > 0)
            {
                var canvas = LoadTrainingCanvas(project, image.Id, image.Width, image.Height);
                foreach (var v in canvas.Defect.Where(x => x != 0).Distinct())
                    hint.DefectClassIds.Add((byte)v);
                hint.IsOk = hint.DefectClassIds.Count == 0;
            }

            list.Add(hint);
        }

        return list;
    }

    private void LoadCurves()
    {
        var project = _session.ActiveProject;
        if (project is null)
            return;
        var curves = _session.Training.LoadCurvesOrDefault(project.RootPath, _nodeId);
        CurvePoints.Clear();
        foreach (var p in curves.Points)
            CurvePoints.Add(p);
        var last = curves.Points.Count == 0 ? null : curves.Points[^1];
        CurveSummary = last is null
            ? "尚無訓練曲線。"
            : $"共 {curves.Points.Count} 輪。最後 Loss={last.Loss:0.####} Recall={FormatMetric(last.PixelRecallAvailable, last.PixelRecall, last.PixelRecallUnavailableReason)} Precision={FormatMetric(last.PixelPrecisionAvailable, last.PixelPrecision, last.PixelPrecisionUnavailableReason)}";
        RequestRefreshCurves?.Invoke();
        var eval = _session.Training.TryLoadEval(project.RootPath, _nodeId);
        if (eval is not null)
            TimingText = $"總耗時 {eval.Timing.TotalMs:0} ms；單輪平均 {eval.Timing.EpochAvgMs:0}／最大 {eval.Timing.EpochMaxMs:0} ms";
        var meta = _session.Training.TryLoadMeta(project.RootPath, _nodeId);
        BestEpochForChart = meta is not null && meta.BestEpoch > 0 ? meta.BestEpoch : null;
        if (meta is not null && meta.BestEpoch > 0)
        {
            var srcLabel = string.Equals(meta.BestWeightSource, "ema", StringComparison.OrdinalIgnoreCase) ? "EMA 平滑權重" : "原始權重";
            BestCheckpointSummary = meta.BestValLoss.HasValue
                ? $"已採用最佳檢查點：第 {meta.BestEpoch} 輪（{srcLabel}）  最佳驗證損失={meta.BestValLoss.Value:0.####}" +
                  (meta.BestValDice.HasValue ? $"  驗證 Dice={meta.BestValDice.Value:0.###}" : "") +
                  $"  驗證樣本={meta.ValidationSampleCount} 張"
                : $"最終權重：第 {meta.BestEpoch} 輪（{srcLabel}，無驗證集）";
        }
        else
        {
            BestCheckpointSummary = "";
        }
    }

    /// <summary>
    /// 建構時只讀回上次已保存的評估報告並顯示摘要。
    /// 不可在這裡呼叫 Evaluate()：右側「訓練參數／推理參數」分頁是延遲建立本 ViewModel 的，
    /// 若建構時重新評估，使用者只是點分頁就會啟動長時間作業（回歸：點推理參數分頁自動開始評估）。
    /// 重新評估只能由使用者按「評估指標」等按鈕觸發。
    /// </summary>
    private void LoadEval()
    {
        var project = _session.ActiveProject;
        if (project is null)
            return;
        _eval = _session.Training.TryLoadEval(project.RootPath, _nodeId);
        if (_eval is null)
            return;

        EvalSummary =
            $"上次保存的評估：訓練精確率 {_eval.Aggregate.TrainPrecision:P1}／召回率 {_eval.Aggregate.TrainRecall:P1}\n" +
            $"測試精確率 {_eval.Aggregate.TestPrecision:P1}／召回率 {_eval.Aggregate.TestRecall:P1}\n" +
            $"圖像正確 {_eval.Aggregate.ImageCorrect}（{_eval.Aggregate.ImageCorrectRatio:P1}）／錯誤 {_eval.Aggregate.ImageWrong}（{_eval.Aggregate.ImageWrongRatio:P1}）\n" +
            $"區域漏檢 {_eval.Aggregate.RegionMiss}／過檢 {_eval.Aggregate.RegionOver}（要更新請按「評估指標」）";
        ClassRows.Clear();
        foreach (var row in _eval.ClassOverview)
            ClassRows.Add(row);
        MoreTableText = string.Join("\n", _eval.MoreTable.Select(r =>
            $"{r.SplitName}：像素召回 {r.PixelRecall:P1} 精確率 {r.PixelPrecision:P1} 標注數 {r.LabeledCount} 召回數 {r.RecalledCount} 區域精確率 {r.RegionPrecision:P1} 區域召回率 {r.RegionRecall:P1}"));
        TimingText = $"總耗時 {_eval.Timing.TotalMs:0} ms；單圖平均 {_eval.Timing.ImageAvgMs:0}／最大 {_eval.Timing.ImageMaxMs:0} ms；單輪平均 {_eval.Timing.EpochAvgMs:0}／最大 {_eval.Timing.EpochMaxMs:0} ms";

        // 混淆矩陣直接使用上次保存的結果，不重新讀取全部標注與推理快取。
        if (_eval.LastMatrix is not null)
        {
            _matrix = _eval.LastMatrix;
            MatrixCells.Clear();
            foreach (var cell in _matrix.Cells.Where(c => c.Count > 0).OrderBy(c => c.GroundTruth).ThenBy(c => c.Prediction))
            {
                MatrixCells.Add(new ConfusionCellItem
                {
                    GroundTruth = cell.GroundTruth,
                    Prediction = cell.Prediction,
                    ImageIds = cell.ImageIds,
                    Display = cell.Count.ToString()
                });
            }
        }
    }

    private void RefreshSplitSummary()
    {
        SplitSummary = $"訓練 {_split.TrainImageIds.Count}／測試 {_split.TestImageIds.Count}／推薦 {_split.RecommendedImageIds.Count}";
        RecommendHint = BuildRecommendHint();
    }

    private string BuildRecommendHint()
    {
        var total = _session.ActiveProject is { } cur ? FlowNodeImageScopes.ImagesFor(cur, _nodeId).Count : 0;
        var ok = DatasetSplitService.MeetsRecommendedTrainRatio(_split.TrainImageIds.Count, total);
        return (ok ? "訓練集比例已達建議的 5%。" : "建議訓練集／全集 ≥ 5%。") +
               " 預設挑選 5%。只要模型發生變化，推薦集必須自動清空。目前推薦 " + _split.RecommendedImageIds.Count + " 張。";
    }

    private bool CanStartTrain()
    {
        if (_busy)
            return false;
        if (YoloArchitectureHelper.IsYoloSeg(_train.Architecture))
            return YoloWeightCatalog.Probe(_train.Architecture).Ready;
        if (RfDetrSegArchitectureHelper.IsRfDetrSeg(_train.Architecture))
            return DetrWeightCatalog.ProbeSeg(_train.Architecture.ToString()).Ready;
        return true;
    }

    private void NotifyModelUiChanged()
    {
        OnPropertyChanged(nameof(YoloHint));
        OnPropertyChanged(nameof(YoloHintVisible));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        var project = _session.ActiveProject;
        if (project is null)
            return;
        _session.Training.NotifyModelChanged(project.RootPath, _nodeId);
        _split = _session.Training.LoadSplitOrDefault(project.RootPath, _nodeId);
        RefreshSplitSummary();
        StatusText = "模型設定已變更，訓練推薦集已自動清空。";
    }

    private OpenProjectState RequireProject() =>
        _session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");

    /// <summary>
    /// 訓練／測試／評估讀取標註：合併同一影像所有視圖分頁（含 full 與已套用視圖）的遮罩。
    /// 分割預設在「已套用視圖」分頁標註，若只讀 full 會漏掉這些標註。
    /// 尺寸不符且有內容的舊檔不會被刪除，會在狀態列提示未併入。
    /// </summary>
    /// <summary>評估可能在背景執行緒讀取標註，狀態文字一律回到 UI 執行緒更新。</summary>
    private void SetStatusTextSafe(string text)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            StatusText = text;
        else
            dispatcher.BeginInvoke(() => StatusText = text);
    }

    private MaskCanvas LoadTrainingCanvas(OpenProjectState project, string imageId, int width, int height)
    {
        var merged = _session.Segmentations.LoadMergedCanvas(project.RootPath, _labels, imageId, Math.Max(1, width), Math.Max(1, height));
        foreach (var warning in merged.Unreadable)
        {
            if (_mergeWarnings.Add(warning))
                SetStatusTextSafe("注意：" + warning);
        }

        if (merged.ConflictPixels > 0 && _mergeWarnings.Add("conflict:" + imageId))
            SetStatusTextSafe($"注意：影像 {imageId} 有 {merged.ConflictPixels} 個像素在不同視圖標了不同類別，已保留先讀到的類別。");
        return merged.Canvas;
    }

    private readonly HashSet<string> _mergeWarnings = new(StringComparer.Ordinal);
    /// <summary>
    /// P0-1：依目前參數對選定影像的推理快取重算後處理，並如實畫出有效缺陷與已過濾區域。
    /// 沒有快取時誠實提示，不產生假框。
    /// </summary>
    private void RefreshPostResult(bool save)
    {
        var project = _session.ActiveProject;
        PostRegionRows.Clear();
        PostPreview = null;
        if (project is null)
            return;
        if (PostImageIndex < 0 || PostImageIndex >= VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId).Count)
        {
            PostResultSummary = "請選擇要檢視的影像。";
            return;
        }

        var image = VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId)[PostImageIndex];
        try
        {
            _infer.FeatureThresholds = FeatureRows.ToList();
            _infer.Clamp();
            if (save)
                _session.Training.SaveThresholds(project.RootPath, _nodeId, _infer);

            if (!_session.Training.HasPrediction(project.RootPath, _nodeId, image.Id))
            {
                PostResultSummary = $"{image.FileName}：沒有推理快取，無法顯示後處理結果。請先執行推理。";
                return;
            }

            var applied = _session.Training.RecalcFromCache(project.RootPath, _nodeId, image.Id, _infer);
            var names = _labels.Palette.Classes.ToDictionary(c => c.Id, c => c.Name);
            string Name(byte id) => names.TryGetValue(id, out var n) ? n : $"類別{id}";
            string Metrics(PredictedRegion r) =>
                $"面積 {r.Area}／平均信心 {r.Score:0.###}／長寬比 {r.AspectRatio:0.##}" +
                (r.BackgroundGrayDiff >= 0 ? $"／背景灰階差 {r.BackgroundGrayDiff:0.##}" : "");

            bool locate = FlowNodeRoles.IsLocateTarget(project, _nodeId);
            foreach (var r in applied.Regions)
                PostRegionRows.Add($"{(locate ? "個體" : "有效缺陷")}｜{Name(r.ClassId)}｜位置 ({r.MinX},{r.MinY})｜{Metrics(r)}");
            if (_infer.ShowFilteredRegions)
                foreach (var r in applied.FilteredRegions)
                    PostRegionRows.Add($"已過濾｜{Name(r.ClassId)}｜位置 ({r.MinX},{r.MinY})｜{Metrics(r)}｜原因：{r.FilterReason}");

            string judge = applied.Regions.Count == 0 ? "OK" : "NG";
            string locateText = locate
                ? FlowNodeRoles.DescribeTargets(FlowNodeRoles.CountTargets(project, _nodeId, applied.Regions.Select(r => ((int)r.ClassId, (int)r.Area))))
                : "";
            PostResultSummary = (locate ? $"{image.FileName}：{locateText}，已過濾 {applied.FilteredRegions.Count} 個（定位目標，不算缺陷）。" : $"{image.FileName}：有效缺陷 {applied.Regions.Count} 個，已過濾 {applied.FilteredRegions.Count} 個，判定 {judge}（依有效缺陷計算）。") +
                (!_infer.ShowFilteredRegions && applied.FilteredRegions.Count > 0 ? "（已關閉「已過濾」顯示）" : "") +
                (applied.BackgroundGrayDiffSkipped ? "背景灰階差：讀不到同尺寸原圖灰階，已略過此條件。" : "");

            var path = ProjectService.ResolveImagePath(project.RootPath, image);
            if (File.Exists(path))
            {
                var rgb = RgbImageBufferConverter.FromBitmap(_loader.LoadFullImage(path));
                PostPreview = BuildPostPreview(rgb.Rgb, rgb.Width, rgb.Height, applied, _infer.ShowFilteredRegions);
            }
        }
        catch (Exception ex)
        {
            PostResultSummary = "後處理結果檢視失敗：" + ex.Message;
        }
    }

    /// <summary>畫出原圖疊加：有效缺陷紅色半透明；已過濾區域灰色半透明＋灰色虛線外接框與「已過濾」文字。</summary>
    private static BitmapSource BuildPostPreview(byte[] rgb, int width, int height, ThresholdApplyResult applied, bool showFiltered)
    {
        var visual = new System.Windows.Media.DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var baseBmp = RgbImageBufferConverter.ToBitmap(new VzAiStudio.Core.Segmentation.RgbImageBuffer(width, height, rgb, false));
            dc.DrawImage(baseBmp, new Rect(0, 0, width, height));

            var red = new SolidColorBrush(Color.FromArgb(110, 230, 40, 40));
            red.Freeze();
            for (int y = 0; y < height; y++)
            {
                int x = 0;
                while (x < width)
                {
                    if (applied.Mask[y * width + x] == 0) { x++; continue; }
                    int start = x;
                    while (x < width && applied.Mask[y * width + x] != 0) x++;
                    dc.DrawRectangle(red, null, new Rect(start, y, x - start, 1));
                }
            }

            if (showFiltered)
            {
                var grayPen = new Pen(new SolidColorBrush(Color.FromRgb(170, 170, 170)), 1) { DashStyle = DashStyles.Dash };
                grayPen.Freeze();
                var grayFill = new SolidColorBrush(Color.FromArgb(90, 150, 150, 150));
                grayFill.Freeze();
                var typeface = new Typeface("Microsoft JhengHei");
                foreach (var r in applied.FilteredRegions)
                {
                    foreach (var idx in r.PixelIndices)
                        dc.DrawRectangle(grayFill, null, new Rect(idx % width, idx / width, 1, 1));
                    var rect = new Rect(r.MinX - 1, r.MinY - 1, r.MaxX - r.MinX + 3, r.MaxY - r.MinY + 3);
                    dc.DrawRectangle(null, grayPen, rect);
                    var text = new FormattedText("已過濾：" + r.FilterReason, System.Globalization.CultureInfo.GetCultureInfo("zh-TW"),
                        FlowDirection.LeftToRight, typeface, Math.Max(9, width / 60.0), Brushes.LightGray, 1.0);
                    dc.DrawText(text, new Point(r.MinX, Math.Max(0, r.MinY - text.Height)));
                }
            }
        }

        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        target.Freeze();
        return target;
    }
}
public sealed class ConfusionCellItem
{
    public string GroundTruth { get; set; } = "";
    public string Prediction { get; set; } = "";
    public string Display { get; set; } = "";
    public List<string> ImageIds { get; set; } = new();
    public string Caption => $"標注 {GroundTruth} → 推理 {Prediction}：{Display}";
}
