using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Classification;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.App.ViewModels;

/// <summary>分類訓練／測試／評估，含 CAM 熱力圖與中斷續訓。</summary>
public sealed class ClassificationTrainingViewModel : ViewModelBase
{
    private readonly StudioSession _session;
    private readonly string _nodeId;
    private readonly ImageLoaderService _loader = new();
    private readonly ClassificationAnnotationDocument _labels;
    private DatasetSplitDocument _split;
    private ClassificationTrainConfig _train = new();
    private ClassificationInferConfig _infer = new();
    private EvaluationReport? _eval;
    private string _statusText = "就緒";
    private string _deviceText = "尚未探測";
    private string _splitSummary = "";
    private string _recommendHint = "建議訓練集／全集 ≥ 5%。模型一變，推薦集自動清空。";
    private string _curveSummary = "尚無訓練曲線。";
    private string _evalSummary = "";
    private string _jumpHint = "點擊混淆矩陣格子可列出對應影像。";
    private string _heatmapHint = "熱力圖為真實 CAM：由最後一層特徵圖與對應類別權重直接算出。";
    private double _trainRatio = 0.8;
    private int _trainCount = 1;
    private int _classBudget = 1;
    private bool _busy;
    private volatile bool _stopRequested;
    private int _scopeIndex;
    private int _displayIndex;
    private string _nameQuery = "";

    public ClassificationTrainingViewModel(StudioSession session, string nodeId)
    {
        _session = session;
        _nodeId = nodeId;
        var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        _labels = session.Classifications.LoadOrCreate(project, nodeId);
        _split = session.ClassificationTraining.LoadSplitOrDefault(project.RootPath, nodeId);
        _infer = session.ClassificationTraining.LoadInferOrDefault(project.RootPath, nodeId);
        _train = session.ClassificationTraining.LoadTrainOrDefault(project.RootPath, nodeId);
        var node = FlowGraph.FindNode(project.Flow, nodeId);
        NodeTitle = (node?.DisplayName ?? "分類") + " — 訓練／測試／評估";
        BindCommands();
        RefreshDevice();
        RefreshSplitSummary();
        LoadCurves();
    }

    public event Action<string, string>? RequestNotice;
    public event Action? RequestClose;
    public event Action? RequestRefreshCurves;

    public string NodeTitle { get; }
    public ObservableCollection<ConfusionCellItem> MatrixCells { get; } = new();
    public ObservableCollection<ClassOverviewRow> ClassRows { get; } = new();
    public ObservableCollection<TrainingCurvePoint> CurvePoints { get; } = new();
    public ObservableCollection<string> JumpImages { get; } = new();

    public ICommand ProbeCommand { get; private set; } = null!;
    public ICommand SplitRatioCommand { get; private set; } = null!;
    public ICommand SplitCountCommand { get; private set; } = null!;
    public ICommand SplitBalanceCommand { get; private set; } = null!;
    public ICommand RecommendCommand { get; private set; } = null!;
    public ICommand StartTrainCommand { get; private set; } = null!;
    public ICommand ResumeTrainCommand { get; private set; } = null!;
    public ICommand IncrementalTrainCommand { get; private set; } = null!;
    public ICommand StopTrainCommand { get; private set; } = null!;
    public ICommand InferCommand { get; private set; } = null!;
    public ICommand EvaluateCommand { get; private set; } = null!;
    public ICommand JumpCorrectCommand { get; private set; } = null!;
    public ICommand JumpWrongCommand { get; private set; } = null!;
    public ICommand CloseCommand { get; private set; } = null!;
    public ICommand SelfTestAutoCommand { get; private set; } = null!;
    public ICommand SelfTestCpuCommand { get; private set; } = null!;
    public ICommand SelfTestCudaCommand { get; private set; } = null!;

    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }
    public string DeviceText { get => _deviceText; set => SetProperty(ref _deviceText, value); }
    public string SplitSummary { get => _splitSummary; set => SetProperty(ref _splitSummary, value); }
    public string RecommendHint { get => _recommendHint; set => SetProperty(ref _recommendHint, value); }
    public string CurveSummary { get => _curveSummary; set => SetProperty(ref _curveSummary, value); }
    public string EvalSummary { get => _evalSummary; set => SetProperty(ref _evalSummary, value); }
    public string JumpHint { get => _jumpHint; set => SetProperty(ref _jumpHint, value); }
    public string HeatmapHint { get => _heatmapHint; set => SetProperty(ref _heatmapHint, value); }
    public double TrainRatio { get => _trainRatio; set => SetProperty(ref _trainRatio, value); }
    public int TrainCount { get => _trainCount; set => SetProperty(ref _trainCount, value); }
    public int ClassBudget { get => _classBudget; set => SetProperty(ref _classBudget, value); }
    public int ScopeIndex { get => _scopeIndex; set { if (SetProperty(ref _scopeIndex, value)) RebuildMatrix(); } }
    public int DisplayIndex { get => _displayIndex; set { if (SetProperty(ref _displayIndex, value)) RebuildMatrix(); } }
    public string NameQuery { get => _nameQuery; set { if (SetProperty(ref _nameQuery, value)) RebuildMatrix(); } }

    public int Epochs { get => _train.Epochs; set { _train.Epochs = value; OnPropertyChanged(); } }
    public int BatchSize { get => _train.BatchSize; set { _train.BatchSize = value; OnPropertyChanged(); } }
    public int InputWidth { get => _train.InputWidth; set { _train.InputWidth = value; OnPropertyChanged(); } }
    public int InputHeight { get => _train.InputHeight; set { _train.InputHeight = value; OnPropertyChanged(); } }
    public int ExtraEpochs { get => _train.ExtraEpochs; set { _train.ExtraEpochs = value; OnPropertyChanged(); } }
    public int DeviceModeIndex { get => (int)_train.DeviceMode; set { _train.DeviceMode = (ComputeDeviceMode)Math.Clamp(value, 0, 2); _infer.DeviceMode = _train.DeviceMode; OnPropertyChanged(); } }
    public int CpuThreads { get => _train.CpuThreads; set { _train.CpuThreads = value; _infer.CpuThreads = value; OnPropertyChanged(); } }
    public bool ChannelGray { get => _train.ChannelMode == ChannelMode.Grayscale; set { _train.ChannelMode = value ? ChannelMode.Grayscale : ChannelMode.Color; OnPropertyChanged(); } }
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
    public int ArchitectureIndex { get => (int)_train.Architecture; set { _train.Architecture = (ClassificationArchitecture)Math.Clamp(value, 0, 2); OnPropertyChanged(); NotifyModelUiChanged(); } }
    public bool DetectSmall { get => _train.DetectSmallObjects; set { _train.DetectSmallObjects = value; OnPropertyChanged(); } }
    public bool Contrastive { get => _train.ContrastiveLearning; set { _train.ContrastiveLearning = value; OnPropertyChanged(); } }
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
    public bool ShowHeatmap { get => _infer.ShowHeatmap; set { _infer.ShowHeatmap = value; OnPropertyChanged(); } }

    public IReadOnlyList<string> ArchitectureNames { get; } = ["快速模型（Fast）", "高精度模型（HighPrecision）", "精細分類（FineGrained）"];
    public IReadOnlyList<string> InferModeNames { get; } = ["快速啟動", "極速推理（高精度）", "極速推理"];
    public IReadOnlyList<string> ScopeNames { get; } = ["所有", "名稱檢索", "視圖 Tag", "圖像 Tag", "訓練集", "測試集"];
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
            Title = "選擇既有模型作為微調起點（.vzmodel／.pt）",
            Filter = "預訓練模型 (*.vzmodel;*.pt)|*.vzmodel;*.pt|封裝產線模型 (*.vzmodel)|*.vzmodel|LibTorch 權重檔 (*.pt)|*.pt|所有檔案 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog() == true)
        {
            PretrainedModelPath = dlg.FileName;
            var hint = VzAiStudio.Core.Training.PartialWeightLoad.DescribeMismatch(
                VzAiStudio.Core.Training.PartialWeightLoad.TryRead(dlg.FileName),
                ChannelGray ? "Gray" : "Color",
                Math.Max(2, _labels.Palette.Classes.Count),
                _train.Architecture.ToString());
            StatusText = $"已選取母模型：{Path.GetFileName(dlg.FileName)}。實際起跑學習率將乘上微調倍率。";
            if (!string.IsNullOrWhiteSpace(hint) && hint.Contains("不同", StringComparison.Ordinal))
            {
                StatusText += " " + hint.Replace(Environment.NewLine, " ");
                _session.Logs.Info("分類微調：" + hint);
                RequestNotice?.Invoke("母模型結構不完全相同", hint);
            }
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
        StartTrainCommand = new RelayCommand(() => _ = StartTrainAsync(TrainMode.Regular), () => !_busy);
        IncrementalTrainCommand = new RelayCommand(() => _ = StartTrainAsync(TrainMode.Incremental), () => !_busy);
        ResumeTrainCommand = new RelayCommand(() => _ = StartTrainAsync(TrainMode.Resume), () => !_busy);
        StopTrainCommand = new RelayCommand(() => { _stopRequested = true; VzAiStudio.App.Services.LongOperationHub.Shared.RequestStop(); });
        InferCommand = new RelayCommand(() => _ = InferAsync(), () => !_busy);
        EvaluateCommand = new RelayCommand(Evaluate);
        JumpCorrectCommand = new RelayCommand(() => Jump(_eval?.Aggregate.CorrectImageIds, "正確預測"));
        JumpWrongCommand = new RelayCommand(() => Jump(_eval?.Aggregate.WrongImageIds, "錯誤預測"));
        CloseCommand = new RelayCommand(() => RequestClose?.Invoke());
        SelfTestAutoCommand = new RelayCommand(() => _ = SelfTestAsync("auto"), () => !_busy);
        SelfTestCpuCommand = new RelayCommand(() => _ = SelfTestAsync("cpu"), () => !_busy);
        SelfTestCudaCommand = new RelayCommand(() => _ = SelfTestAsync("cuda"), () => !_busy);
    }

    private void RefreshDevice()
    {
        var probe = _session.ClassificationTraining.Native.Probe();
        DeviceText = probe.DllLoaded
            ? $"API={_session.ClassificationTraining.Native.GetApiVersion()}  LibTorch={(probe.HasLibTorch ? "是" : "否")}  CUDA={(probe.CudaAvailable ? "可用" : "不可用")}  {probe.Message}"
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
            DatasetSplitMode.ClassBalance => DatasetSplitService.SplitByClassBalance(BuildHints(), ClassBudget, _nodeId),
            _ => DatasetSplitService.SplitByRatio(ids, TrainRatio, _nodeId)
        };
        _session.ClassificationTraining.SaveSplit(project.RootPath, _split);
        RefreshSplitSummary();
        StatusText = "已保存資料劃分。";
    }

    private List<DatasetSplitService.ImageClassHint> BuildHints()
    {
        var hints = new List<DatasetSplitService.ImageClassHint>();
        foreach (var img in _labels.Images.Values)
        {
            if (img.Status != ClassificationImageStatus.Labeled)
                continue;
            hints.Add(new DatasetSplitService.ImageClassHint
            {
                ImageId = img.ImageId,
                DefectClassIds = [img.ClassId]
            });
        }

        return hints;
    }

    private void Recommend()
    {
        var project = RequireProject();
        var ids = VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId).Select(i => i.Id).ToList();
        _split.RecommendedImageIds = DatasetSplitService.RecommendTrainSet(ids, _split.TrainImageIds);
        _session.ClassificationTraining.SaveSplit(project.RootPath, _split);
        RecommendHint = DatasetSplitService.MeetsRecommendedTrainRatio(_split.TrainImageIds.Count, ids.Count)
            ? $"已推薦 {_split.RecommendedImageIds.Count} 張。"
            : "訓練集比例低於建議的 5%，請增加訓練樣本。";
        StatusText = RecommendHint;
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

    private async Task StartTrainAsync(TrainMode mode)
    {
        var project = RequireProject();
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        if (_busy || !hub.TryBegin("分類訓練", "正在準備分類訓練樣本…", out var token))
        {
            StatusText = BusyMessage;
            return;
        }

        _session.Logs.Info("開始訓練：分類節點 " + _nodeId);
        _session.ClassificationTraining.SaveTrain(project.RootPath, _nodeId, _train);
        _session.ClassificationTraining.SaveInfer(project.RootPath, _nodeId, _infer);
        var guard = ContrastiveLearningGuard.Evaluate(Contrastive, _labels.Images.Values);
        if (!guard.Allowed)
        {
            RequestNotice?.Invoke("對比學習", guard.Message);
            hub.Finish("失敗", guard.Message);
            return;
        }

        _busy = true;
        _stopRequested = false;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        _train.TrainMode = mode;
        if (mode == TrainMode.Resume && ExtraEpochs <= 0)
            _train.ExtraEpochs = Math.Max(1, Epochs);
        string outcome = "完成";
        string finalStatus = "訓練完成。";
        try
        {
            var samples = await Task.Run(() => BuildTrainSamples(project), token);
            if (samples.Count == 0)
            {
                RequestNotice?.Invoke("訓練", "沒有可用的分類訓練樣本。請先點標籤完成標注並劃分資料。");
                outcome = "失敗";
                finalStatus = "沒有可用的分類訓練樣本。";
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
            var result = await Task.Run(() => _session.ClassificationTraining.Train(
                project, _nodeId, _train, _labels, samples,
                () => _stopRequested || token.IsCancellationRequested,
                (epoch, total, loss, acc, err) =>
                {
                    hub.Report($"正在訓練 第 {epoch}/{total} 輪  Loss={loss:0.####}  準確率={acc:0.###}", epoch, Math.Max(1, total), $"第 {epoch}/{total} 輪");
                    OnUi(() =>
                    {
                        StatusText = $"Epoch {epoch}/{total}  Loss={loss:0.####}  Acc={acc:0.###}";
                        CurvePoints.Add(new TrainingCurvePoint { Epoch = epoch, Loss = loss, PixelRecall = acc, PixelPrecision = err });
                        CurveSummary = $"即時曲線：第 {epoch}/{total} 輪  Loss={loss:0.####}  準確率={acc:0.###}";
                        RequestRefreshCurves?.Invoke();
                    });
                }), token);
            if (!result.Success)
            {
                RequestNotice?.Invoke("訓練失敗", result.Message);
                StatusText = result.Message;
                outcome = "失敗";
                finalStatus = result.Message;
                _session.Logs.Error("分類訓練", "訓練失敗：" + result.Message);
                return;
            }

            hub.Report("正在整理訓練結果…", 1, 1, "", force: true);
            LoadCurves();
            _split = _session.ClassificationTraining.LoadSplitOrDefault(project.RootPath, _nodeId);
            RecommendHint = "模型已更新，訓練推薦集已自動清空。";
            bool stopped = token.IsCancellationRequested || _stopRequested ||
                           (result.Json?.Contains("\"stopped\":true", StringComparison.Ordinal) ?? false);
            if (stopped)
            {
                bool saved = NativeSegmentationBridge.DidSaveCheckpoint(result.Json);
                StatusText = saved
                    ? "分類訓練已停止。已保留最後一個完整輪次的檢查點，可稍後用「繼續訓練」接續。"
                    : "分類訓練已停止。尚未完成任何新的完整輪次，既有模型與檢查點未被覆寫。";
                outcome = "已停止";
            }
            else
            {
                StatusText = mode == TrainMode.Resume ? "續訓完成，曲線已串接。" : "訓練完成，已寫入真實曲線與權重。";
            }
            finalStatus = StatusText;
        }
        catch (OperationCanceledException)
        {
            StatusText = "分類訓練已停止。尚未進入原生訓練，既有模型未被修改。";
            outcome = "已停止";
            finalStatus = StatusText;
        }
        catch (Exception ex)
        {
            _session.Logs.Error("分類訓練", "訓練發生例外：" + ex.Message, ex);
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
        _session.Logs.Info("結束訓練：分類節點 " + _nodeId + "，狀態：" + StatusText);
    }

    private async Task InferAsync()
    {
        var project = RequireProject();
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        if (_busy || !hub.TryBegin("分類全資料夾推論", "正在準備推理…", out var token))
        {
            StatusText = BusyMessage;
            return;
        }

        _session.Logs.Info("開始推論：分類節點 " + _nodeId);
        _busy = true;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        string outcome = "完成";
        string finalStatus = "推理完成。";
        try
        {
            _session.ClassificationTraining.SaveInfer(project.RootPath, _nodeId, _infer);
            var images = VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId).ToList();
            int total = images.Count;
            int done = 0;
            int failed = 0;
            string lastError = "";
            foreach (var image in images)
            {
                if (token.IsCancellationRequested)
                {
                    outcome = "已停止";
                    StatusText = $"分類推理已停止：已處理 {done}/{total} 張。已完成的推理結果都已保存。";
                    finalStatus = StatusText;
                    return;
                }

                done++;
                hub.Report($"正在推理 影像 {done}/{total}：{image.FileName}", done - 1, total, $"影像 {done}/{total}");
                var path = ProjectService.ResolveImagePath(project.RootPath, image);
                if (!File.Exists(path))
                    continue;

                // 讀圖、裁切與原生推理都在背景執行緒，避免卡住 UI。
                var error = await Task.Run(() =>
                {
                    System.Windows.Media.Imaging.BitmapSource bmp;
                    try { bmp = _loader.LoadFullImage(path); }
                    catch { return null; }
                    var rgb = RgbImageBufferConverter.FromBitmap(bmp);
                    var targets = UpstreamViewResolver.ResolveExecutionTargets(
                        project.Flow, _nodeId, image.Id, vcId => _session.ViewConverters.PeekOrDefault(project.RootPath, vcId));
                    foreach (var target in targets)
                    {
                        var cropped = ViewImageCropper.Crop(rgb, target.View);
                        var ignore = _session.Classifications.LoadIgnore(project.RootPath, _nodeId, image.Id, target.ViewId, cropped.Width, cropped.Height);
                        var pixels = (byte[])cropped.Rgb.Clone();
                        ClassificationService.WeakenIgnore(pixels, cropped.Width, cropped.Height, 3, ignore);
                        var cacheId = targets.Count == 1 ? image.Id : UpstreamViewResolver.MakeSampleId(image.Id, target.ViewId);
                        var result = _session.ClassificationTraining.InferImage(
                            project, _nodeId, cacheId, pixels, cropped.Width, cropped.Height, 3, _infer, _train);
                        if (!result.Success)
                            return result.Message;
                    }
                    return null;
                }, token);
                if (error is not null)
                {
                    failed++;
                    lastError = error;
                }
                hub.Report($"正在推理 影像 {done}/{total}：{image.FileName}", done, total, $"影像 {done}/{total}");
            }

            if (failed > 0 && failed == done)
            {
                RequestNotice?.Invoke("推理失敗", lastError);
                StatusText = lastError;
                outcome = "失敗";
                finalStatus = lastError;
                return;
            }

            hub.Report("正在整理推理結果並評估…", total, Math.Max(1, total), $"影像 {total}/{total}", force: true);
            await Task.Run(() => EvaluateCore(project), token);
            StatusText = failed == 0
                ? "推理完成。CAM 熱力圖已寫入快取，可在分類標注畫面疊層查看。"
                : $"推理完成，但有 {failed} 張失敗：{lastError}";
            finalStatus = StatusText;
        }
        catch (OperationCanceledException)
        {
            StatusText = "分類推理已停止。已完成的推理結果都已保存，可再次啟動。";
            outcome = "已停止";
            finalStatus = StatusText;
        }
        catch (Exception ex)
        {
            _session.Logs.Error("分類推論", "推理發生例外：" + ex.Message, ex);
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
        _session.Logs.Info("結束推論：分類節點 " + _nodeId + "，狀態：" + StatusText);
    }

    private async void Evaluate()
    {
        var project = RequireProject();
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        if (_busy || !hub.TryBegin("分類評估", "正在準備評估…", out var token))
        {
            StatusText = BusyMessage;
            return;
        }

        _busy = true;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        _session.Logs.Info("開始評估：分類節點 " + _nodeId);
        string outcome = "完成";
        string finalStatus = "已更新評估。";
        try
        {
            hub.Report("正在評估分類結果…", 0, 0, "", force: true);
            await Task.Run(() => EvaluateCore(project), token);
            StatusText = "已更新評估。";
        }
        catch (OperationCanceledException)
        {
            StatusText = "分類評估已停止。";
            outcome = "已停止";
            finalStatus = StatusText;
        }
        catch (Exception ex)
        {
            _session.Logs.Error("分類評估", "評估發生例外：" + ex.Message, ex);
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
        _session.Logs.Info("結束評估：分類節點 " + _nodeId + "，狀態：" + StatusText);
    }

    /// <summary>計算評估並回到 UI 執行緒更新表格。可在背景執行緒呼叫。</summary>
    private void EvaluateCore(OpenProjectState project)
    {
        var images = new List<ClassificationEvalImage>();
        foreach (var img in VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId))
        {
            _labels.Images.TryGetValue(img.Id, out var rec);
            var pred = _session.ClassificationTraining.TryLoadPrediction(project.RootPath, _nodeId, img.Id);
            images.Add(new ClassificationEvalImage
            {
                ImageId = img.Id,
                FileName = img.FileName,
                ImageTagIds = img.TagIds?.ToList() ?? [],
                InTrainSet = _split.TrainImageIds.Contains(img.Id),
                InTestSet = _split.TestImageIds.Contains(img.Id),
                GroundTruth = rec?.ClassId ?? 0,
                Prediction = pred?.PredictedClassId ?? 0
            });
        }

        var names = _labels.Palette.Classes.ToDictionary(c => c.Id, c => c.Name);
        var eval = ClassificationEvaluationEngine.Evaluate(_nodeId, images, names);
        OnUi(() =>
        {
            _eval = eval;
            EvalSummary =
                $"整體準確率（測試）={_eval.Aggregate.TestPrecision:0.###}  訓練準確率={_eval.Aggregate.TrainPrecision:0.###}  " +
                $"正確={_eval.Aggregate.ImageCorrect}  錯誤={_eval.Aggregate.ImageWrong}";
            ClassRows.Clear();
            foreach (var row in _eval.ClassOverview)
                ClassRows.Add(row);
            RebuildMatrix();
        });
    }

    private void RebuildMatrix()
    {
        var project = RequireProject();
        var images = new List<ClassificationEvalImage>();
        foreach (var img in VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId))
        {
            _labels.Images.TryGetValue(img.Id, out var rec);
            var pred = _session.ClassificationTraining.TryLoadPrediction(project.RootPath, _nodeId, img.Id);
            images.Add(new ClassificationEvalImage
            {
                ImageId = img.Id,
                FileName = img.FileName,
                InTrainSet = _split.TrainImageIds.Contains(img.Id),
                InTestSet = _split.TestImageIds.Contains(img.Id),
                GroundTruth = rec?.ClassId ?? 0,
                Prediction = pred?.PredictedClassId ?? 0
            });
        }

        var names = _labels.Palette.Classes.ToDictionary(c => c.Id, c => c.Name);
        var matrix = ClassificationEvaluationEngine.BuildConfusion(
            images, names, (ConfusionScope)Math.Clamp(ScopeIndex, 0, 5),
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

    private List<ClassificationTrainSample> BuildTrainSamples(OpenProjectState project)
    {
        var samples = new List<ClassificationTrainSample>();
        var ids = _split.TrainImageIds.Count > 0 ? _split.TrainImageIds : VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId).Select(i => i.Id).ToList();
        foreach (var id in ids)
        {
            if (!_labels.Images.TryGetValue(id, out var rec) || rec.Status != ClassificationImageStatus.Labeled)
                continue;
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
            byte[]? reference = null;
            if (!string.IsNullOrWhiteSpace(rec.ReferenceImageId))
            {
                var refImg = project.Catalog.Images.FirstOrDefault(i => i.Id == rec.ReferenceImageId);
                if (refImg is not null)
                {
                    var refPath = ProjectService.ResolveImagePath(project.RootPath, refImg);
                    if (File.Exists(refPath))
                    {
                        try { reference = VzAiStudio.App.Services.TrainingImageCacheBridge.LoadForTraining(refPath, _loader).Rgb; }
                        catch { /* 參考圖讀取失敗則略過對比輸入 */ }
                    }
                }
            }

            var targets = UpstreamViewResolver.ResolveExecutionTargets(
                project.Flow, _nodeId, id, vcId => _session.ViewConverters.PeekOrDefault(project.RootPath, vcId));
            foreach (var target in targets)
            {
                byte classId = ClassificationService.GetViewClassId(_labels, id, target.ViewId);
                if (classId == 0)
                    continue;
                var cropped = ViewImageCropper.Crop(rgb, target.View);
                int ch = cropped.ModelChannels;
                var pixels = cropped.IsGrayscale ? cropped.ToGrayscaleBytes() : (byte[])cropped.Rgb.Clone();
                var ignore = _session.Classifications.LoadIgnore(project.RootPath, _nodeId, id, target.ViewId, cropped.Width, cropped.Height);
                ClassificationService.WeakenIgnore(pixels, cropped.Width, cropped.Height, ch, ignore);
                samples.Add(new ClassificationTrainSample
                {
                    ImageId = UpstreamViewResolver.MakeSampleId(id, target.ViewId),
                    Width = cropped.Width,
                    Height = cropped.Height,
                    Channels = ch,
                    Image = pixels,
                    ClassId = classId,
                    ReferenceImage = reference
                });
            }
        }

        return samples;
    }

    private void LoadCurves()
    {
        var project = _session.ActiveProject;
        if (project is null)
            return;
        var path = Path.Combine(ClassificationTrainingService.NodeDir(project.RootPath, _nodeId), StudioFormat.CurvesFileName);
        CurvePoints.Clear();
        if (!File.Exists(path))
        {
            CurveSummary = "尚無訓練曲線。";
            return;
        }

        var doc = Core.IO.JsonFileStore.Read<TrainingCurveDocument>(path, "分類訓練曲線");
        foreach (var p in doc.Points)
            CurvePoints.Add(p);
        CurveSummary = $"已載入 {CurvePoints.Count} 輪真實曲線（準確率／誤差）。";
        RequestRefreshCurves?.Invoke();
    }

    private async Task SelfTestAsync(string device)
    {
        _busy = true;
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "vz-cls-self-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var result = await Task.Run(() => _session.ClassificationTraining.Native.RunClassificationSelfTest(dir, device));
            RequestNotice?.Invoke("分類自我測試", result.Success ? result.Message + "\n" + result.Json : result.Message);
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

    private void RefreshSplitSummary()
    {
        SplitSummary = $"訓練 {_split.TrainImageIds.Count} 張／測試 {_split.TestImageIds.Count} 張／推薦 {_split.RecommendedImageIds.Count} 張。";
    }

    private void NotifyModelUiChanged()
    {
        var project = _session.ActiveProject;
        if (project is null)
            return;
        _split = _session.ClassificationTraining.LoadSplitOrDefault(project.RootPath, _nodeId);
        _split.RecommendedImageIds.Clear();
        _session.ClassificationTraining.SaveSplit(project.RootPath, _split);
        RefreshSplitSummary();
        StatusText = "模型設定已變更，訓練推薦集已自動清空。";
    }

    private OpenProjectState RequireProject() =>
        _session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
}
