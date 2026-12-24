using System.Collections.ObjectModel;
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

namespace VzAiStudio.App.ViewModels;

/// <summary>分割訓練／測試／評估視窗狀態。耗時運算不在 UI 執行緒執行。</summary>
public sealed class SegmentationTrainingViewModel : ViewModelBase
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
        var node = FlowGraph.FindNode(project.Flow, nodeId);
        NodeTitle = (node?.DisplayName ?? "分割") + " — 訓練／測試／評估";
        foreach (var img in project.Catalog.Images)
            Images.Add(img.FileName + "  (" + img.Id + ")");
        foreach (var tag in project.Tags.Tags)
        {
            if (tag.Kind == Core.Models.TagKind.Image)
                ImageTags.Add(tag);
            else
                ViewTags.Add(tag);
        }

        BindCommands();
        RefreshDevice();
        RefreshSplitSummary();
        LoadCurves();
        LoadEval();
        RecommendHint = BuildRecommendHint();
    }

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
    public int ArchitectureIndex
    {
        get => (int)_train.Architecture;
        set { _train.Architecture = (SegmentationArchitecture)Math.Clamp(value, 0, 2); OnPropertyChanged(); NotifyModelUiChanged(); }
    }
    public bool StableTransform { get => _train.StableTransform; set { _train.StableTransform = value; OnPropertyChanged(); } }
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
    public double PixelThreshold { get => _infer.PixelThreshold; set { _infer.PixelThreshold = value; OnPropertyChanged(); } }
    public double RegionThreshold { get => _infer.RegionThreshold; set { _infer.RegionThreshold = value; OnPropertyChanged(); } }
    public bool AutoSplitEnabled { get => _infer.AutoSplit.Enabled; set { _infer.AutoSplit.Enabled = value; OnPropertyChanged(); } }

    public IReadOnlyList<string> ArchitectureNames { get; } = ["小缺陷模型（SmallDefect）", "綜合模型（Comprehensive）", "對比模型（Contrast，需雙圖）"];
    public IReadOnlyList<string> InferModeNames { get; } = ["快速啟動", "極速推理（高精度）", "極速推理"];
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
            var img = _session.ActiveProject?.Catalog.Images.FirstOrDefault(i => i.Id == id);
            JumpImages.Add(img is null ? id : img.FileName + "  (" + id + ")");
        }

        JumpHint = $"已篩選：人工「{item.GroundTruth}」／推理「{item.Prediction}」，共 {item.ImageIds.Count} 張。";
    }

    private void BindCommands()
    {
        ProbeCommand = new RelayCommand(RefreshDevice);
        SplitRatioCommand = new RelayCommand(() => ApplySplit(DatasetSplitMode.Ratio));
        SplitCountCommand = new RelayCommand(() => ApplySplit(DatasetSplitMode.Count));
        SplitBalanceCommand = new RelayCommand(() => ApplySplit(DatasetSplitMode.ClassBalance));
        RecommendCommand = new RelayCommand(Recommend);
        ClearRecommendCommand = new RelayCommand(ClearRecommend);
        StartTrainCommand = new RelayCommand(() => _ = StartTrainAsync(), () => !_busy);
        StopTrainCommand = new RelayCommand(() => _stopRequested = true);
        InferCommand = new RelayCommand(() => _ = InferAsync(), () => !_busy);
        RecalcCommand = new RelayCommand(RecalcThresholds);
        SaveAsLabelCommand = new RelayCommand(SaveAsLabel);
        EvaluateCommand = new RelayCommand(Evaluate);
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
        var ids = project.Catalog.Images.Select(i => i.Id).ToList();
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
        StatusText = "已保存資料劃分。";
    }

    private void Recommend()
    {
        var project = RequireProject();
        var ids = project.Catalog.Images.Select(i => i.Id).ToList();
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

    private async Task StartTrainAsync()
    {
        var project = RequireProject();
        if (_train.Architecture == SegmentationArchitecture.Contrast)
        {
            RequestNotice?.Invoke("對比模型", "對比模型需要雙圖參考。目前工作區是單圖，已誠實拒絕訓練。");
            return;
        }

        _busy = true;
        _stopRequested = false;
        StatusText = "正在準備訓練樣本…";
        try
        {
            var samples = await Task.Run(() => BuildTrainSamples(project));
            if (samples.Count == 0)
            {
                RequestNotice?.Invoke("訓練", "沒有可用的訓練樣本。請先完成資料劃分與標注。");
                return;
            }

            StatusText = "正在呼叫 LibTorch 訓練…";
            CurvePoints.Clear();
            var result = await Task.Run(() => _session.Training.Train(
                project, _nodeId, _train, samples,
                () => _stopRequested,
                (epoch, total, loss, recall, precision) =>
                {
                    System.Windows.Application.Current?.Dispatcher.Invoke(() =>
                    {
                        StatusText = $"Epoch {epoch}/{total}  Loss={loss:0.####}  Recall={recall:0.###}  Precision={precision:0.###}";
                        CurvePoints.Add(new TrainingCurvePoint
                        {
                            Epoch = epoch,
                            Loss = loss,
                            PixelRecall = recall,
                            PixelPrecision = precision
                        });
                        CurveSummary = $"即時曲線：第 {epoch}/{total} 輪  Loss={loss:0.####}";
                        RequestRefreshCurves?.Invoke();
                    });
                }));
            if (!result.Success)
            {
                RequestNotice?.Invoke("訓練失敗", result.Message);
                StatusText = result.Message;
                return;
            }

            LoadCurves();
            RecommendHint = BuildRecommendHint();
            StatusText = "訓練完成，已寫入真實曲線與權重。";
        }
        catch (Exception ex)
        {
            RequestNotice?.Invoke("訓練失敗", ex.Message);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task InferAsync()
    {
        var project = RequireProject();
        _busy = true;
        StatusText = "正在推理…";
        try
        {
            _infer.FeatureThresholds = FeatureRows.ToList();
            _session.Training.SaveThresholds(project.RootPath, _nodeId, _infer);
            var times = new List<double>();
            foreach (var image in project.Catalog.Images)
            {
                var path = ProjectService.ResolveImagePath(project.RootPath, image);
                if (!File.Exists(path))
                    continue;
                BitmapSource bmp;
                try { bmp = _loader.LoadFullImage(path); }
                catch { continue; }
                var rgb = RgbImageBufferConverter.FromBitmap(bmp);
                var result = await Task.Run(() => _session.Training.InferImage(
                    project, _nodeId, image.Id, rgb.Rgb, rgb.Width, rgb.Height, 3, _infer, _train));
                if (!result.Success)
                {
                    RequestNotice?.Invoke("推理失敗", result.Message);
                    StatusText = result.Message;
                    return;
                }

                var cached = _session.Training.TryLoadPrediction(project.RootPath, _nodeId, image.Id);
                if (cached is not null)
                    times.Add(cached.ElapsedMs);
            }

            var eval = _session.Training.TryLoadEval(project.RootPath, _nodeId) ?? new EvaluationReport { NodeId = _nodeId };
            eval.Timing.ImageAvgMs = times.Count == 0 ? 0 : times.Average();
            eval.Timing.ImageMaxMs = times.Count == 0 ? 0 : times.Max();
            _session.Training.SaveEval(project.RootPath, eval);
            StatusText = $"推理完成，共 {times.Count} 張。變更閾值可立即重算，不必重跑 GPU。";
        }
        catch (Exception ex)
        {
            RequestNotice?.Invoke("推理失敗", ex.Message);
        }
        finally
        {
            _busy = false;
        }
    }

    private void RecalcThresholds()
    {
        var project = RequireProject();
        _infer.FeatureThresholds = FeatureRows.ToList();
        _infer.Clamp();
        _session.Training.SaveThresholds(project.RootPath, _nodeId, _infer);
        int ok = 0;
        foreach (var image in project.Catalog.Images)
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
        foreach (var image in project.Catalog.Images)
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

    private void Evaluate()
    {
        var project = RequireProject();
        var samples = new List<EvaluationImageSample>();
        foreach (var image in project.Catalog.Images)
        {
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
        var timing = _session.Training.TryLoadEval(project.RootPath, _nodeId)?.Timing ?? new ModelTimingStats();
        _eval = SegmentationEvaluationEngine.Evaluate(_nodeId, samples, names, timing);
        _session.Training.SaveEval(project.RootPath, _eval);
        EvalSummary =
            $"訓練精確率 {_eval.Aggregate.TrainPrecision:P1}／召回率 {_eval.Aggregate.TrainRecall:P1}\n" +
            $"測試精確率 {_eval.Aggregate.TestPrecision:P1}／召回率 {_eval.Aggregate.TestRecall:P1}\n" +
            $"圖像正確 {_eval.Aggregate.ImageCorrect}（{_eval.Aggregate.ImageCorrectRatio:P1}）／錯誤 {_eval.Aggregate.ImageWrong}（{_eval.Aggregate.ImageWrongRatio:P1}）\n" +
            $"區域漏檢 {_eval.Aggregate.RegionMiss}／過檢 {_eval.Aggregate.RegionOver}";
        ClassRows.Clear();
        foreach (var row in _eval.ClassOverview)
            ClassRows.Add(row);
        MoreTableText = string.Join("\n", _eval.MoreTable.Select(r =>
            $"{r.SplitName}：像素召回 {r.PixelRecall:P1} 精確率 {r.PixelPrecision:P1} 標注數 {r.LabeledCount} 召回數 {r.RecalledCount} 區域精確率 {r.RegionPrecision:P1} 區域召回率 {r.RegionRecall:P1}"));
        TimingText = $"總耗時 {_eval.Timing.TotalMs:0} ms；單圖平均 {_eval.Timing.ImageAvgMs:0}／最大 {_eval.Timing.ImageMaxMs:0} ms；單輪平均 {_eval.Timing.EpochAvgMs:0}／最大 {_eval.Timing.EpochMaxMs:0} ms";
        RebuildMatrix();
        StatusText = "已更新評估。";
    }

    private void RebuildMatrix()
    {
        if (_eval is null)
            return;
        var project = _session.ActiveProject;
        if (project is null)
            return;
        var samples = new List<EvaluationImageSample>();
        foreach (var image in project.Catalog.Images)
        {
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
            var img = _session.ActiveProject?.Catalog.Images.FirstOrDefault(i => i.Id == id);
            JumpImages.Add(img is null ? id : img.FileName + "  (" + id + ")");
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

    private List<SegmentationTrainSample> BuildTrainSamples(OpenProjectState project)
    {
        var ids = _split.TrainImageIds.Count > 0 ? _split.TrainImageIds : project.Catalog.Images.Select(i => i.Id).ToList();
        var list = new List<SegmentationTrainSample>();
        foreach (var id in ids)
        {
            var image = project.Catalog.Images.FirstOrDefault(i => i.Id == id);
            if (image is null)
                continue;
            var path = ProjectService.ResolveImagePath(project.RootPath, image);
            if (!File.Exists(path))
                continue;
            BitmapSource bmp;
            try { bmp = _loader.LoadFullImage(path); }
            catch { continue; }
            var rgb = RgbImageBufferConverter.FromBitmap(bmp);
            var canvas = LoadTrainingCanvas(project, image.Id, rgb.Width, rgb.Height);
            list.Add(new SegmentationTrainSample
            {
                ImageId = image.Id,
                Width = rgb.Width,
                Height = rgb.Height,
                Channels = 3,
                Image = rgb.Rgb,
                Label = canvas.Defect,
                Focus = canvas.Focus,
                Ignore = canvas.Ignore
            });
        }

        return list;
    }

    private List<DatasetSplitService.ImageClassHint> BuildHints(OpenProjectState project)
    {
        var list = new List<DatasetSplitService.ImageClassHint>();
        foreach (var image in project.Catalog.Images)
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
        CurveSummary = curves.Points.Count == 0
            ? "尚無訓練曲線。"
            : $"共 {curves.Points.Count} 輪。最後 Loss={curves.Points[^1].Loss:0.####} Recall={curves.Points[^1].PixelRecall:0.###} Precision={curves.Points[^1].PixelPrecision:0.###}";
        RequestRefreshCurves?.Invoke();
        var eval = _session.Training.TryLoadEval(project.RootPath, _nodeId);
        if (eval is not null)
            TimingText = $"總耗時 {eval.Timing.TotalMs:0} ms；單輪平均 {eval.Timing.EpochAvgMs:0}／最大 {eval.Timing.EpochMaxMs:0} ms";
    }

    private void LoadEval()
    {
        var project = _session.ActiveProject;
        if (project is null)
            return;
        _eval = _session.Training.TryLoadEval(project.RootPath, _nodeId);
        if (_eval is not null)
            Evaluate();
    }

    private void RefreshSplitSummary()
    {
        SplitSummary = $"訓練 {_split.TrainImageIds.Count}／測試 {_split.TestImageIds.Count}／推薦 {_split.RecommendedImageIds.Count}";
        RecommendHint = BuildRecommendHint();
    }

    private string BuildRecommendHint()
    {
        var total = _session.ActiveProject?.Catalog.Images.Count ?? 0;
        var ok = DatasetSplitService.MeetsRecommendedTrainRatio(_split.TrainImageIds.Count, total);
        return (ok ? "訓練集比例已達建議的 5%。" : "建議訓練集／全集 ≥ 5%。") +
               " 預設挑選 5%。只要模型發生變化，推薦集必須自動清空。目前推薦 " + _split.RecommendedImageIds.Count + " 張。";
    }

    private void NotifyModelUiChanged()
    {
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
    private MaskCanvas LoadTrainingCanvas(OpenProjectState project, string imageId, int width, int height)
    {
        var merged = _session.Segmentations.LoadMergedCanvas(project.RootPath, _labels, imageId, Math.Max(1, width), Math.Max(1, height));
        foreach (var warning in merged.Unreadable)
        {
            if (_mergeWarnings.Add(warning))
                StatusText = "注意：" + warning;
        }

        if (merged.ConflictPixels > 0 && _mergeWarnings.Add("conflict:" + imageId))
            StatusText = $"注意：影像 {imageId} 有 {merged.ConflictPixels} 個像素在不同視圖標了不同類別，已保留先讀到的類別。";
        return merged.Canvas;
    }

    private readonly HashSet<string> _mergeWarnings = new(StringComparer.Ordinal);
}

public sealed class ConfusionCellItem
{
    public string GroundTruth { get; set; } = "";
    public string Prediction { get; set; } = "";
    public string Display { get; set; } = "";
    public List<string> ImageIds { get; set; } = new();
    public string Caption => $"標注 {GroundTruth} → 推理 {Prediction}：{Display}";
}
