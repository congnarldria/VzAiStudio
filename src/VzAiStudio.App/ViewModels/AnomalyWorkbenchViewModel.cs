using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.App.ViewModels;

/// <summary>第 10 階段六個模組共用工作台。業務邏輯在 Core，畫面只負責互動。</summary>
public sealed partial class AnomalyWorkbenchViewModel : ViewModelBase
{
    private readonly StudioSession _session;
    private readonly string _nodeId;
    private readonly string _typeId;
    private readonly ImageLoaderService _loader = new();
    private BitmapSource? _bitmap;
    private string _statusText = "就緒。";
    private string _resultText = "";
    private string _nodeTitle = "";
    private string _metricsText = "";
    private string _chartCaption = "得分分布圖";
    private double _threshold = 0.5;
    private ScoreDistributionResult? _chart;
    private LocationImageItem? _selectedImage;
    private int _modelModeIndex;
    private int _architectureIndex;
    private int _deviceModeIndex;
    private bool _logicDefect;
    private bool _tileTrain;
    private int _maxPrecision = 1;
    private int _epochs = 20;
    private int _batchSize = 8;
    private bool _resumeTrain;
    private int _extraEpochs = 5;
    private bool _flipVertical;
    private bool _flipHorizontal;
    private bool _rotate90;
    private bool _rotate180;
    private bool _cropOverflow;
    private bool _slightRotate;
    private bool _shiftVertical;
    private bool _shiftHorizontal;
    private bool _scaleAugment;
    private double _lighting;
    private double _contrast;
    private double _noise;
    private double _sharpen;
    private double _colorFilter;
    private double _lightingGradient;
    private int _representativeCount = 8;
    private int _fineness = 2;
    private int _registrationError = 2;
    private double _pixelThreshold = 0.45;
    private double _regionThreshold = 0.45;
    private double _minDefectDiameter = 1;
    private bool _autoDefectRadius = true;
    private double _defectRadius = 8;
    private bool _rotationAugment;
    private int _classId = 1;
    private string _className = "類別1";
    private string _pretrainedModelPath = "";
    private readonly List<ScoreSample> _samples = [];

    public AnomalyWorkbenchViewModel(StudioSession session, string nodeId, string typeId)
    {
        _session = session;
        _nodeId = nodeId;
        _typeId = typeId;
        var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
        NodeTitle = (FlowGraph.FindNode(project.Flow, nodeId)?.DisplayName ?? typeId) + " — " + TitleOf(typeId);
        foreach (var img in project.Catalog.Images)
            Images.Add(new LocationImageItem { Id = img.Id, FileName = img.FileName });
        if (Images.Count > 0) _selectedImage = Images[0];
        MarkOkCommand = new RelayCommand(() => Mark(UnsupervisedImageStatus.Ok));
        MarkNgCommand = new RelayCommand(() => Mark(UnsupervisedImageStatus.Ng));
        TrainCommand = new RelayCommand(() => _ = TrainAsync(), CanStartTrain);
        InferCommand = new RelayCommand(() => _ = InferAsync(), () => !_busy);
        RecalcCommand = new RelayCommand(Recalc);
        SuggestCommand = new RelayCommand(ApplySuggested);
        SaveCommand = new RelayCommand(Save);
        BackCommand = new RelayCommand(() => RequestClose?.Invoke());
        OpenMaskCommand = new RelayCommand(() => RequestOpenMask?.Invoke());
        BrowsePretrainedModelCommand = new RelayCommand(BrowsePretrainedModel);
        ClearPretrainedModelCommand = new RelayCommand(() =>
        {
            PretrainedModelPath = "";
            StatusText = "已清空預訓練模型起跑權重設定。";
        });
        StatusText = HintOf(typeId);
        LoadModuleState();
    }

    public event Action? RequestClose;
    public event Action? RequestOpenMask;
    public event Action<string, string>? RequestNotice;
    public string NodeTitle { get => _nodeTitle; set => SetProperty(ref _nodeTitle, value); }
    public string StatusText { get => _statusText; set => OnUi(() => SetProperty(ref _statusText, value)); }
    /// <summary>訓練與推理在背景執行緒執行，屬性變更通知必須回到 UI 執行緒。</summary>
    private static void OnUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            action();
        else
            dispatcher.BeginInvoke(action);
    }

    public string ResultText { get => _resultText; set => OnUi(() => SetProperty(ref _resultText, value)); }
    public string MetricsText { get => _metricsText; set => SetProperty(ref _metricsText, value); }
    public string ChartCaption { get => _chartCaption; set => SetProperty(ref _chartCaption, value); }
    public BitmapSource? CurrentBitmap { get => _bitmap; set => SetProperty(ref _bitmap, value); }
    public ObservableCollection<LocationImageItem> Images { get; } = new();
    public ObservableCollection<string> JumpImages { get; } = new();
    public LocationImageItem? SelectedImage
    {
        get => _selectedImage;
        set => SetProperty(ref _selectedImage, value);
    }
    public ScoreDistributionResult? Chart { get => _chart; set => SetProperty(ref _chart, value); }
    public double Threshold
    {
        get => _threshold;
        set
        {
            // 建模完成後可能從背景執行緒寫入建議閾值，統一回到 UI 執行緒更新與重算。
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.CheckAccess())
            {
                dispatcher.Invoke(() => Threshold = value);
                return;
            }
            if (SetProperty(ref _threshold, value))
                Recalc();
        }
    }

    public bool LogicDefect
    {
        get => _logicDefect;
        set
        {
            if (SetProperty(ref _logicDefect, value))
            {
                OnPropertyChanged(nameof(ScoreMax));
                Recalc();
            }
        }
    }
    public int ModelModeIndex
    {
        get => _modelModeIndex;
        set { if (SetProperty(ref _modelModeIndex, value)) NotifyModelModeChanged(); }
    }
    public int ArchitectureIndex { get => _architectureIndex; set => SetProperty(ref _architectureIndex, value); }
    public bool TileTrain { get => _tileTrain; set => SetProperty(ref _tileTrain, value); }
    public int MaxPrecision { get => _maxPrecision; set => SetProperty(ref _maxPrecision, value); }
    public int Epochs { get => _epochs; set => SetProperty(ref _epochs, value); }
    public int BatchSize { get => _batchSize; set => SetProperty(ref _batchSize, value); }
    public int DeviceModeIndex { get => _deviceModeIndex; set => SetProperty(ref _deviceModeIndex, value); }
    public bool ResumeTrain { get => _resumeTrain; set => SetProperty(ref _resumeTrain, value); }
    public int ExtraEpochs { get => _extraEpochs; set => SetProperty(ref _extraEpochs, value); }
    public bool FlipVertical { get => _flipVertical; set => SetProperty(ref _flipVertical, value); }
    public bool FlipHorizontal { get => _flipHorizontal; set => SetProperty(ref _flipHorizontal, value); }
    public bool Rotate90 { get => _rotate90; set => SetProperty(ref _rotate90, value); }
    public bool Rotate180 { get => _rotate180; set => SetProperty(ref _rotate180, value); }
    public bool CropOverflow { get => _cropOverflow; set => SetProperty(ref _cropOverflow, value); }
    public bool SlightRotate { get => _slightRotate; set => SetProperty(ref _slightRotate, value); }
    public bool ShiftVertical { get => _shiftVertical; set => SetProperty(ref _shiftVertical, value); }
    public bool ShiftHorizontal { get => _shiftHorizontal; set => SetProperty(ref _shiftHorizontal, value); }
    public bool ScaleAugment { get => _scaleAugment; set => SetProperty(ref _scaleAugment, value); }
    public double Lighting { get => _lighting; set => SetProperty(ref _lighting, value); }
    public double Contrast { get => _contrast; set => SetProperty(ref _contrast, value); }
    public double Noise { get => _noise; set => SetProperty(ref _noise, value); }
    public double Sharpen { get => _sharpen; set => SetProperty(ref _sharpen, value); }
    public double ColorFilter { get => _colorFilter; set => SetProperty(ref _colorFilter, value); }
    public double LightingGradient { get => _lightingGradient; set => SetProperty(ref _lightingGradient, value); }
    public int RepresentativeCount { get => _representativeCount; set => SetProperty(ref _representativeCount, value); }
    public int Fineness { get => _fineness; set => SetProperty(ref _fineness, value); }
    public int RegistrationError { get => _registrationError; set => SetProperty(ref _registrationError, value); }
    public double PixelThreshold { get => _pixelThreshold; set => SetProperty(ref _pixelThreshold, value); }
    public double RegionThreshold { get => _regionThreshold; set => SetProperty(ref _regionThreshold, value); }
    public double MinDefectDiameter { get => _minDefectDiameter; set => SetProperty(ref _minDefectDiameter, value); }
    public bool AutoDefectRadius { get => _autoDefectRadius; set => SetProperty(ref _autoDefectRadius, value); }
    public double DefectRadius { get => _defectRadius; set => SetProperty(ref _defectRadius, value); }
    public bool RotationAugment { get => _rotationAugment; set => SetProperty(ref _rotationAugment, value); }
    public int ClassId { get => _classId; set => SetProperty(ref _classId, value); }
    public string ClassName { get => _className; set => SetProperty(ref _className, value); }
    public double ScoreMax => LogicDefect && _typeId == "unsuper-segment" && !IsPatchCoreSelected && !IsEfficientAdSelected ? 2 : 1;
    public Visibility TrainPanelVisibility => _typeId is "unsuper-segment" or "unsuper-classify" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LogicPanelVisibility => _typeId is "unsuper-segment" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ElSegPanelVisibility => _typeId is "el-unsuper-segment" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SegPostPanelVisibility => _typeId is "unsuper-segment" or "el-unsuper-segment" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ElClsPanelVisibility => _typeId is "el-classify" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ClsPanelVisibility => _typeId is "unsuper-classify" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MaskButtonVisibility => _typeId is "unsuper-segment" or "el-unsuper-segment" ? Visibility.Visible : Visibility.Collapsed;
    public string[] DeviceModeNames { get; } = ["Auto", "CUDA", "CPU"];
    public string[] ModelModeNames { get; private set; } = ["快速重建模式（預設）", "高精度 DRAEM 雙子網路（Perlin 合成異常）"];
    public string[] ArchitectureNames { get; } = ["Simple", "Complex"];

    public ICommand MarkOkCommand { get; }
    public ICommand MarkNgCommand { get; }
    public ICommand TrainCommand { get; }
    public ICommand BrowsePretrainedModelCommand { get; }
    public ICommand ClearPretrainedModelCommand { get; }
    public string PretrainedModelPath
    {
        get => _pretrainedModelPath;
        set
        {
            if (SetProperty(ref _pretrainedModelPath, value ?? ""))
                OnPropertyChanged(nameof(HasPretrainedModel));
        }
    }
    public bool HasPretrainedModel => !string.IsNullOrWhiteSpace(_pretrainedModelPath);
    public ICommand InferCommand { get; }
    public ICommand RecalcCommand { get; }
    public ICommand SuggestCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand BackCommand { get; }
    public ICommand OpenMaskCommand { get; }

    public void LoadSelected()
    {
        if (SelectedImage is null) return;
        var project = _session.ActiveProject!;
        CurrentBitmap = _loader.LoadFullImage(ProjectService.ResolveImagePath(project.RootPath, project.Catalog.Images.First(i => i.Id == SelectedImage.Id)));
        if (UsesNativeChannelModel && _typeId == "unsuper-segment") Recalc();
    }

    public void JumpToBin(int binIndex)
    {
        JumpImages.Clear();
        if (Chart is null) return;
        foreach (var id in ScoreDistributionEngine.ImagesInBin(Chart, binIndex))
        {
            var img = Images.FirstOrDefault(i => i.Id == id);
            JumpImages.Add(img?.DisplayText ?? id);
        }

        StatusText = $"已跳到區間 {binIndex}，共 {JumpImages.Count} 張。";
    }

    private void LoadModuleState()
    {
        var project = _session.ActiveProject!;
        if (_typeId == "el-unsuper-segment")
        {
            var doc = _session.ElLightweight.LoadUnsuperSeg(project, _nodeId);
            RepresentativeCount = doc.Config.RepresentativeCount;
            Fineness = doc.Config.Fineness;
            RegistrationError = doc.Config.RegistrationError;
            PixelThreshold = doc.Config.PixelScoreThreshold;
            RegionThreshold = doc.Config.RegionScoreThreshold;
            Threshold = PixelThreshold;
        }
        else if (_typeId == "unsuper-segment")
        {
            var infer = _session.UnsuperSegTraining.LoadInferOrDefault(project.RootPath, _nodeId);
            var trainCfg = _session.UnsuperSegTraining.LoadTrainConfigOrDefault(project.RootPath, _nodeId);
            Threshold = infer.PixelThreshold;
            PixelThreshold = infer.PixelThreshold;
            RegionThreshold = infer.RegionThreshold;
            MinDefectDiameter = infer.MinDefectDiameter;
            LogicDefect = infer.LogicDefect || trainCfg.LogicDefect;
            LoadPatchCoreState(trainCfg.PatchCore);
            LoadEfficientAdState(trainCfg.EfficientAd);
            ModelModeIndex = trainCfg.ModelMode == UnsupervisedSegModelMode.EfficientAd ? 3 : trainCfg.ModelMode == UnsupervisedSegModelMode.PatchCore ? 2 : trainCfg.ModelMode == UnsupervisedSegModelMode.Draem ? 1 : 0;
            ArchitectureIndex = trainCfg.Architecture == UnsupervisedArchitecture.Complex ? 1 : 0;
            TileTrain = trainCfg.TileTrain;
            MaxPrecision = trainCfg.MaxPrecision;
            Epochs = trainCfg.Epochs;
            BatchSize = trainCfg.BatchSize;
            DeviceModeIndex = (int)trainCfg.DeviceMode;
            ExtraEpochs = trainCfg.ExtraEpochs;
        }
        else if (_typeId == "unsuper-classify")
        {
            Threshold = _session.UnsuperClsTraining.LoadInferOrDefault(project.RootPath, _nodeId).NgThreshold;
            LoadPatchCoreState(null);
            LoadEfficientAdState(null);
        }
    }

    private void Mark(UnsupervisedImageStatus status)
    {
        if (SelectedImage is null) return;
        var project = _session.ActiveProject!;
        if (_typeId == "unsuper-segment")
        {
            var doc = _session.UnsuperSegs.LoadOrCreate(project, _nodeId);
            _session.UnsuperSegs.Mark(project.RootPath, doc, SelectedImage.Id, status);
        }
        else if (_typeId == "unsuper-classify")
        {
            var doc = _session.UnsuperClses.LoadOrCreate(project, _nodeId);
            _session.UnsuperClses.Mark(project.RootPath, doc, SelectedImage.Id, status);
        }
        else if (_typeId == "el-classify")
        {
            var doc = _session.ElLightweight.LoadClassify(project, _nodeId);
            doc.Images[SelectedImage.Id] = new ElClassifyLabel { ImageId = SelectedImage.Id, ClassId = ClassId, ClassName = ClassName };
            _session.ElLightweight.SaveDocument(project.RootPath, _nodeId, Core.Format.StudioFormat.ElClassifyDocumentFileName, doc);
        }
        else
        {
            MarkElStatus(status);
        }

        StatusText = $"已將 {SelectedImage.FileName} 標為 {(status == UnsupervisedImageStatus.Ok ? "OK" : "NG")}。";
    }

    private void MarkElStatus(UnsupervisedImageStatus status)
    {
        var project = _session.ActiveProject!;
        if (_typeId == "el-unsuper-segment")
        {
            var doc = _session.ElLightweight.LoadUnsuperSeg(project, _nodeId);
            doc.Images[SelectedImage!.Id] = new UnsupervisedImageRecord { ImageId = SelectedImage.Id, Status = status };
            _session.ElLightweight.SaveDocument(project.RootPath, _nodeId, Core.Format.StudioFormat.ElUnsuperSegDocumentFileName, doc);
        }
        else if (_typeId == "el-unsuper-classify")
        {
            var doc = _session.ElLightweight.LoadUnsuperCls(project, _nodeId);
            doc.Images[SelectedImage!.Id] = new UnsupervisedImageRecord { ImageId = SelectedImage.Id, Status = status };
            _session.ElLightweight.SaveDocument(project.RootPath, _nodeId, Core.Format.StudioFormat.ElUnsuperClsDocumentFileName, doc);
        }
        else if (_typeId == "el-anomaly-classify")
        {
            var doc = _session.ElLightweight.LoadAnomaly(project, _nodeId);
            doc.Images[SelectedImage!.Id] = new UnsupervisedImageRecord { ImageId = SelectedImage.Id, Status = status };
            _session.ElLightweight.SaveDocument(project.RootPath, _nodeId, Core.Format.StudioFormat.ElAnomalyDocumentFileName, doc);
        }
    }

    private bool _busy;

    private async Task TrainAsync()
    {
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        if (_busy || !hub.TryBegin(TitleOf(_typeId) + "訓練／建模", "正在準備訓練樣本…", out var token))
        {
            StatusText = "已有長時間作業執行中，請等待完成或先按底部進度區塊旁的「停止」。";
            return;
        }

        _session.Logs.Info("開始訓練：非監督節點 " + _nodeId);
        _busy = true;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        string outcome = "完成";
        string finalStatus = "訓練完成。";
        try
        {
            hub.Report("正在準備訓練樣本…", 0, 0, "", force: true);
            if (_typeId is "unsuper-segment" or "unsuper-classify")
                await Task.Run(() => TrainDeep(token, hub), token);
            else
                await Task.Run(() => TrainEl(token, hub), token);
            finalStatus = StatusText;
            if (token.IsCancellationRequested)
                outcome = "已停止";
        }
        catch (OperationCanceledException)
        {
            StatusText = "訓練已停止。尚未完成的建模結果不會寫入，既有模型未被修改。";
            outcome = "已停止";
            finalStatus = StatusText;
        }
        catch (Exception ex)
        {
            _session.Logs.Error("非監督訓練", "訓練發生例外：" + ex.Message, ex);
            RequestNotice?.Invoke(TitleOf(_typeId), ex.Message);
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
        _session.Logs.Info("結束訓練：非監督節點 " + _nodeId + "，狀態：" + StatusText);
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
            StatusText = $"已選取微調起跑權重：{System.IO.Path.GetFileName(dlg.FileName)}。";
        }
    }

    private void TrainDeep(CancellationToken token, VzAiStudio.App.Services.LongOperationHub hub)
    {
        if (IsPatchCoreSelected) { TrainPatchCore(token, hub); return; }
        if (IsEfficientAdSelected) { TrainEfficientAd(token, hub); return; }
        var project = _session.ActiveProject!;
        var samples = CollectTrainSamples();
        token.ThrowIfCancellationRequested();
        if (!ConfirmMixedFormatOnUi(samples.Select(s => s.Channels), modelIsGrayscale: false))
            return;
        hub.Report("正在訓練…", 0, 0, "", force: true);
        var trainIds = samples.Where(s => s.Status != UnsupervisedImageStatus.Ng).Select(s => s.ImageId).ToList();
        if (_typeId == "unsuper-segment")
        {
            var cfg = new UnsupervisedSegTrainConfig
            {
                ModelMode = ModelModeIndex == 1 ? UnsupervisedSegModelMode.Draem : UnsupervisedSegModelMode.Autoencoder,
                Architecture = ArchitectureIndex == 1 ? UnsupervisedArchitecture.Complex : UnsupervisedArchitecture.Simple,
                LogicDefect = LogicDefect,
                TileTrain = TileTrain,
                MaxPrecision = MaxPrecision,
                Epochs = Epochs,
                BatchSize = BatchSize,
                DeviceMode = (ComputeDeviceMode)Math.Clamp(DeviceModeIndex, 0, 2),
                TrainMode = ResumeTrain ? TrainMode.Resume : TrainMode.Regular,
                ExtraEpochs = ExtraEpochs,
                Geometry = BuildGeometry(),
                Preprocess = BuildPreprocess(),
                PretrainedModelPath = string.IsNullOrWhiteSpace(PretrainedModelPath) ? null : PretrainedModelPath.Trim()
            };
            var result = _session.UnsuperSegTraining.Train(project, _nodeId, cfg, samples, trainIds,
                () => token.IsCancellationRequested,
                (epoch, total, loss, rec, prec) => hub.Report($"正在訓練 第 {epoch}/{total} 輪  Loss={loss:0.####}", epoch, Math.Max(1, total), $"第 {epoch}/{total} 輪"));
            if (token.IsCancellationRequested || (result.Json?.Contains("\"stopped\":true", StringComparison.Ordinal) ?? false))
            {
                bool saved = NativeSegmentationBridge.DidSaveCheckpoint(result.Json);
                StatusText = saved
                    ? "非監督分割訓練已停止。已保留最後一個完整輪次的檢查點。"
                    : "非監督分割訓練已停止。尚未完成任何新的完整輪次，既有模型未被覆寫。";
                return;
            }
            if (result.Success) { _trainedWithPatchCore = false; _trainedWithEfficientAd = false; }
            StatusText = result.Success ? "非監督分割訓練完成。" : result.Message;
            if (!result.Success) RequestNotice?.Invoke("非監督分割", result.Message);
        }
        else
        {
            MaybeWarnViewChange();
            var cfg = new UnsupervisedClsTrainConfig
            {
                Architecture = ArchitectureIndex == 1 ? UnsupervisedArchitecture.Complex : UnsupervisedArchitecture.Simple,
                Epochs = Epochs,
                BatchSize = BatchSize,
                DeviceMode = (ComputeDeviceMode)Math.Clamp(DeviceModeIndex, 0, 2),
                TrainMode = ResumeTrain ? TrainMode.Resume : TrainMode.Regular,
                ExtraEpochs = ExtraEpochs,
                Geometry = BuildGeometry(),
                Preprocess = BuildPreprocess(),
                PretrainedModelPath = string.IsNullOrWhiteSpace(PretrainedModelPath) ? null : PretrainedModelPath.Trim()
            };
            var result = _session.UnsuperClsTraining.Train(project, _nodeId, cfg, samples, trainIds,
                () => token.IsCancellationRequested,
                (epoch, total, loss, rec, prec) => hub.Report($"正在訓練 第 {epoch}/{total} 輪  Loss={loss:0.####}", epoch, Math.Max(1, total), $"第 {epoch}/{total} 輪"));
            if (token.IsCancellationRequested || (result.Json?.Contains("\"stopped\":true", StringComparison.Ordinal) ?? false))
            {
                StatusText = "非監督分類訓練已停止。已完成的完整輪次結果以原生訓練寫出的權重為準。";
                return;
            }
            if (result.Success) { _trainedWithPatchCore = false; _trainedWithEfficientAd = false; }
            StatusText = result.Success ? "非監督分類訓練完成。" : result.Message;
            if (!result.Success) RequestNotice?.Invoke("非監督分類", result.Message);
        }
    }

    private void TrainEl(CancellationToken token, VzAiStudio.App.Services.LongOperationHub hub)
    {
        hub.Report("正在建模（純 CPU）…", 0, 0, "", force: true);
        var ok = CollectOkImages();
        token.ThrowIfCancellationRequested();
        if (!ConfirmMixedFormatOnUi(ok.Select(s => s.Channels), modelIsGrayscale: false))
            return;
        var project = _session.ActiveProject!;
        if (_typeId == "el-unsuper-segment")
        {
            var cfg = new ElUnsupervisedSegConfig
            {
                RepresentativeCount = RepresentativeCount,
                Fineness = Fineness,
                RegistrationError = RegistrationError,
                PixelScoreThreshold = PixelThreshold,
                RegionScoreThreshold = RegionThreshold
            };
            var model = ElUnsupervisedSegEngine.Build(ok, cfg);
            _session.ElLightweight.SaveModel(project.RootPath, _nodeId, "el-unsuper-seg-model.json", model);
            Threshold = model.RecommendedPixelThreshold;
            StatusText = $"EL 非監督分割建模完成（純 CPU）。建議像素閾值 {model.RecommendedPixelThreshold:0.000}。";
        }
        else if (_typeId == "el-classify")
        {
            var doc = _session.ElLightweight.LoadClassify(project, _nodeId);
            var samples = new List<ElClassifySample>();
            foreach (var img in project.Catalog.Images)
            {
                if (!doc.Images.TryGetValue(img.Id, out var lab) || lab.ClassId <= 0) continue;
                var rgb = LoadRgb(img.Id);
                samples.Add(new ElClassifySample
                {
                    ImageId = img.Id, ClassId = lab.ClassId, ClassName = lab.ClassName,
                    Width = rgb.Width, Height = rgb.Height, Channels = rgb.ModelChannels, Image = rgb.ModelBytes
                });
            }

            if (!ConfirmMixedFormatOnUi(samples.Select(s => s.Channels), modelIsGrayscale: false))
                return;
            var model = ElClassificationEngine.Build(samples, RotationAugment);
            doc.RecommendedThreshold = model.RecommendedThreshold;
            _session.ElLightweight.SaveDocument(project.RootPath, _nodeId, Core.Format.StudioFormat.ElClassifyDocumentFileName, doc);
            _session.ElLightweight.SaveModel(project.RootPath, _nodeId, "el-classify-model.json", model);
            StatusText = $"EL 分類建模完成。推薦閾值 {model.RecommendedThreshold:0.000}。每類樣本：" +
                         string.Join("，", model.SampleCounts.Select(kv => $"{kv.Key}={kv.Value}"));
        }
        else if (_typeId == "el-unsuper-classify")
        {
            MaybeWarnViewChange();
            var model = ElUnsupervisedClsEngine.Build(ok);
            _session.ElLightweight.SaveModel(project.RootPath, _nodeId, "el-unsuper-cls-model.json", model);
            Threshold = model.RecommendedNgThreshold;
            StatusText = $"EL 非監督分類建模完成。建議 NG 閾值 {model.RecommendedNgThreshold:0.000}。";
        }
        else
        {
            MaybeWarnViewChange();
            var model = ElAnomalyClsEngine.Build(ok);
            _session.ElLightweight.SaveModel(project.RootPath, _nodeId, "el-anomaly-cls-model.json", model);
            Threshold = model.RecommendedThreshold;
            StatusText = $"EL 異常分類建模完成。建議閾值 {model.RecommendedThreshold:0.000}。";
        }
    }

    private async Task InferAsync()
    {
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        if (_busy || !hub.TryBegin(TitleOf(_typeId) + "全資料夾推論", "正在準備推理…", out var token))
        {
            StatusText = "已有長時間作業執行中，請等待完成或先按底部進度區塊旁的「停止」。";
            return;
        }

        _busy = true;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        _session.Logs.Info("開始推論：非監督節點 " + _nodeId);
        string outcome = "完成";
        string finalStatus = "推理完成。";
        try
        {
            var project = _session.ActiveProject!;
            var images = project.Catalog.Images.ToList();
            int total = images.Count;
            var computed = await Task.Run(() =>
            {
                var list = new List<ScoreSample>();
                int done = 0;
                foreach (var img in images)
                {
                    if (token.IsCancellationRequested)
                        return (list, true);
                    done++;
                    hub.Report($"正在推理 影像 {done}/{total}：{img.FileName}", done - 1, total, $"影像 {done}/{total}");
                    var rgb = LoadRgb(img.Id);
                    double score = InferOne(img.Id, rgb);
                    list.Add(new ScoreSample
                    {
                        ImageId = img.Id,
                        DisplayName = img.FileName,
                        Score = score,
                        Label = LabelOf(img.Id)
                    });
                    hub.Report($"正在推理 影像 {done}/{total}：{img.FileName}", done, total, $"影像 {done}/{total}");
                }
                return (list, false);
            }, token);

            if (computed.Item2)
            {
                // 停止時不覆蓋原本的得分清單，避免只剩部分結果。
                outcome = "已停止";
                StatusText = $"推理已停止：已完成 {computed.list.Count}/{total} 張。原本顯示的得分分布未被取代，可再次啟動推理。";
                finalStatus = StatusText;
                return;
            }

            hub.Report("正在整理推理結果…", total, Math.Max(1, total), $"影像 {total}/{total}", force: true);
            if (_typeId is "unsuper-segment" or "unsuper-classify")
            {
                _trainedWithPatchCore = ReadPatchInfo() is not null;
                _trainedWithEfficientAd = !_trainedWithPatchCore && ReadEfficientAdInfo() is not null;
            }
            _samples.Clear();
            foreach (var sample in computed.list)
                _samples.Add(sample);
            Recalc();
            StatusText = "推理完成。變更閾值只重算統計，不會重跑 GPU。" + _inferDeviceMessage;
            finalStatus = StatusText;
        }
        catch (OperationCanceledException)
        {
            StatusText = "推理已停止。原本顯示的得分分布未被取代。";
            outcome = "已停止";
            finalStatus = StatusText;
        }
        catch (Exception ex)
        {
            _session.Logs.Error("非監督推論", "推理發生例外：" + ex.Message, ex);
            RequestNotice?.Invoke(TitleOf(_typeId), ex.Message);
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
        _session.Logs.Info("結束推論：非監督節點 " + _nodeId + "，狀態：" + StatusText);
    }

    private double InferOne(string imageId, RgbImageBuffer rgb)
    {
        var project = _session.ActiveProject!;
        var sample = new ElImageSample { ImageId = imageId, Width = rgb.Width, Height = rgb.Height, Channels = rgb.ModelChannels, Image = rgb.ModelBytes };
        if (_typeId == "unsuper-segment")
        {
            var infer = new UnsupervisedSegInferConfig
            {
                PixelThreshold = Threshold,
                RegionThreshold = RegionThreshold,
                MinDefectDiameter = MinDefectDiameter,
                LogicDefect = LogicDefect,
                DeviceMode = (ComputeDeviceMode)Math.Clamp(DeviceModeIndex, 0, 2)
            };
            var call = _session.UnsuperSegTraining.InferImage(project, _nodeId, imageId, InferPixels(rgb), rgb.Width, rgb.Height, InferChannels(rgb), infer);
            if (!call.Success) throw new InvalidOperationException(call.Message);
            _inferDeviceMessage = PatchCoreSupport.DeviceMessage(call.Json);
            return _session.UnsuperSegTraining.TryLoadScoreCache(project.RootPath, _nodeId, imageId)?.ImageScore ?? 0;
        }

        if (_typeId == "unsuper-classify")
        {
            var infer = new UnsupervisedClsInferConfig
            {
                NgThreshold = Threshold,
                AutoDefectRadius = AutoDefectRadius,
                DefectRadius = DefectRadius,
                DeviceMode = (ComputeDeviceMode)Math.Clamp(DeviceModeIndex, 0, 2)
            };
            var call = _session.UnsuperClsTraining.InferImage(project, _nodeId, imageId, InferPixels(rgb), rgb.Width, rgb.Height, InferChannels(rgb), infer);
            if (!call.Success) throw new InvalidOperationException(call.Message);
            _inferDeviceMessage = PatchCoreSupport.DeviceMessage(call.Json);
            return _session.UnsuperClsTraining.TryLoadPrediction(project.RootPath, _nodeId, imageId)?.Score ?? 0;
        }

        if (_typeId == "el-unsuper-segment")
        {
            var model = _session.ElLightweight.TryLoadModel<ElUnsupervisedSegModel>(project.RootPath, _nodeId, "el-unsuper-seg-model.json")
                        ?? throw new InvalidOperationException("尚未建模。");
            var map = ElUnsupervisedSegEngine.InferScoreMap(model, sample, RegistrationError);
            return map.DefaultIfEmpty(0).Max();
        }

        if (_typeId == "el-classify")
        {
            var model = _session.ElLightweight.TryLoadModel<ElClassificationModel>(project.RootPath, _nodeId, "el-classify-model.json")
                        ?? throw new InvalidOperationException("尚未建模。");
            var hit = ElClassificationEngine.Infer(model, sample, Threshold);
            ResultText = $"{hit.ClassName} 得分 {hit.Score:0.000}";
            return hit.Score;
        }

        if (_typeId == "el-unsuper-classify")
        {
            var model = _session.ElLightweight.TryLoadModel<ElUnsupervisedClsModel>(project.RootPath, _nodeId, "el-unsuper-cls-model.json")
                        ?? throw new InvalidOperationException("尚未建模。");
            return ElUnsupervisedClsEngine.Infer(model, sample, Threshold).Score;
        }

        var anomaly = _session.ElLightweight.TryLoadModel<ElAnomalyClsModel>(project.RootPath, _nodeId, "el-anomaly-cls-model.json")
                      ?? throw new InvalidOperationException("尚未建模。");
        var ar = ElAnomalyClsEngine.Infer(anomaly, sample, Threshold);
        ResultText = $"{ar.Judgment} 異常 {ar.Score:0.000} 正常得分 {ar.NormalScore:0.000}";
        return ar.Score;
    }

    private void Recalc()
    {
        if (_samples.Count == 0) return;
        double scoreMax = ScoreMax;
        Chart = ScoreDistributionEngine.Build(_samples, Threshold, scoreMax);
        var m = Chart.Metrics;
        MetricsText = $"OK {m.OkCount}／NG {m.NgCount}／未標注 {m.UnlabeledCount}；TP {m.TruePositive} FP {m.FalsePositive} TN {m.TrueNegative} FN {m.FalseNegative}；P {m.Precision:0.000} R {m.Recall:0.000}";
        ChartCaption = $"得分分布圖（上限 0..{scoreMax:0}）綠＝OK 紅＝NG 灰＝未標注";

        if (_typeId == "unsuper-segment")
        {
            var project = _session.ActiveProject!;
            var infer = new UnsupervisedSegInferConfig
            {
                PixelThreshold = Threshold,
                RegionThreshold = RegionThreshold,
                MinDefectDiameter = MinDefectDiameter,
                LogicDefect = LogicDefect
            };
            _session.UnsuperSegTraining.SaveInfer(project.RootPath, _nodeId, infer);
            if (SelectedImage is not null)
            {
                try
                {
                    var post = _session.UnsuperSegTraining.RecalcFromCache(project.RootPath, _nodeId, SelectedImage.Id, infer);
                    ResultText = $"區域 {post.Regions.Count}（不含類別），影像得分 {post.ImageScore:0.000}，判定 {(post.IsNg ? "NG" : "OK")}";
                    ShowRegions(post);
                }
                catch
                {
                    // 尚未推理時略過重算。
                }
            }
        }
        else if (_typeId == "el-unsuper-segment" && SelectedImage is not null)
        {
            var project = _session.ActiveProject!;
            var model = _session.ElLightweight.TryLoadModel<ElUnsupervisedSegModel>(project.RootPath, _nodeId, "el-unsuper-seg-model.json");
            if (model is not null)
            {
                var rgb = LoadRgb(SelectedImage.Id);
                var map = ElUnsupervisedSegEngine.InferScoreMap(model, new ElImageSample { Image = rgb.ModelBytes, Width = rgb.Width, Height = rgb.Height, Channels = rgb.ModelChannels }, RegistrationError);
                var post = ElUnsupervisedSegEngine.ApplyThresholds(map, rgb.Width, rgb.Height, new ElUnsupervisedSegConfig
                {
                    PixelScoreThreshold = Threshold,
                    RegionScoreThreshold = RegionThreshold,
                    RegistrationError = RegistrationError
                });
                ResultText = $"EL 區域 {post.Regions.Count}，判定 {(post.IsNg ? "NG" : "OK")}。調整閾值未重建模。";
            }
        }
        else if (_typeId == "el-anomaly-classify" && SelectedImage is not null)
        {
            var project = _session.ActiveProject!;
            var model = _session.ElLightweight.TryLoadModel<ElAnomalyClsModel>(project.RootPath, _nodeId, "el-anomaly-cls-model.json");
            if (model is not null)
            {
                var rgb = LoadRgb(SelectedImage.Id);
                var ar = ElAnomalyClsEngine.Infer(model, new ElImageSample { Image = rgb.ModelBytes, Width = rgb.Width, Height = rgb.Height, Channels = rgb.ModelChannels }, Threshold);
                ResultText = $"{ar.Judgment} 異常 {ar.Score:0.000} 正常得分 NormalScore={ar.NormalScore:0.000}";
            }
        }
    }

    private void ApplySuggested()
    {
        if (Chart is null) Recalc();
        if (Chart is null) return;
        Threshold = Chart.SuggestedMaxF1 > 0 ? Chart.SuggestedMaxF1 : Chart.SuggestedOkPercentile;
        StatusText = $"已套用建議閾值 {Threshold:0.000}（OK 99% 分位 {Chart.SuggestedOkPercentile:0.000}，最大 F1 {Chart.SuggestedMaxF1:0.000}）。";
    }

    private void Save()
    {
        StatusText = "已保存目前參數與標注。";
        Recalc();
    }

    private List<UnsupervisedTrainSample> CollectTrainSamples()
    {
        var project = _session.ActiveProject!;
        var list = new List<UnsupervisedTrainSample>();
        foreach (var img in project.Catalog.Images)
        {
            var rgb = LoadRgb(img.Id);
            list.Add(new UnsupervisedTrainSample
            {
                ImageId = img.Id,
                Width = rgb.Width,
                Height = rgb.Height,
                Channels = rgb.ModelChannels,
                Image = rgb.ModelBytes,
                Status = LabelOf(img.Id) == ScoreLabelKind.Ng ? UnsupervisedImageStatus.Ng : UnsupervisedImageStatus.Ok
            });
        }

        return list;
    }

    private List<ElImageSample> CollectOkImages()
    {
        var project = _session.ActiveProject!;
        var list = new List<ElImageSample>();
        foreach (var img in project.Catalog.Images)
        {
            if (LabelOf(img.Id) == ScoreLabelKind.Ng) continue;
            var rgb = LoadRgb(img.Id);
            list.Add(new ElImageSample { ImageId = img.Id, Width = rgb.Width, Height = rgb.Height, Channels = rgb.ModelChannels, Image = rgb.ModelBytes });
        }

        if (list.Count == 0)
            throw new InvalidOperationException("請先準備 OK 圖。");
        return list;
    }

    private ScoreLabelKind LabelOf(string imageId)
    {
        var project = _session.ActiveProject!;
        UnsupervisedImageStatus status = UnsupervisedImageStatus.Unlabeled;
        if (_typeId == "unsuper-segment")
        {
            var doc = _session.UnsuperSegs.LoadOrCreate(project, _nodeId);
            if (doc.Images.TryGetValue(imageId, out var rec)) status = rec.Status;
        }
        else if (_typeId == "unsuper-classify")
        {
            var doc = _session.UnsuperClses.LoadOrCreate(project, _nodeId);
            if (doc.Images.TryGetValue(imageId, out var rec)) status = rec.Status;
        }
        else if (_typeId == "el-unsuper-segment")
        {
            var doc = _session.ElLightweight.LoadUnsuperSeg(project, _nodeId);
            if (doc.Images.TryGetValue(imageId, out var rec)) status = rec.Status;
        }
        else if (_typeId == "el-unsuper-classify")
        {
            var doc = _session.ElLightweight.LoadUnsuperCls(project, _nodeId);
            if (doc.Images.TryGetValue(imageId, out var rec)) status = rec.Status;
        }
        else if (_typeId == "el-anomaly-classify")
        {
            var doc = _session.ElLightweight.LoadAnomaly(project, _nodeId);
            if (doc.Images.TryGetValue(imageId, out var rec)) status = rec.Status;
        }

        return status switch
        {
            UnsupervisedImageStatus.Ok => ScoreLabelKind.Ok,
            UnsupervisedImageStatus.Ng => ScoreLabelKind.Ng,
            _ => ScoreLabelKind.Unlabeled
        };
    }


    /// <summary>非監督訓練在背景執行緒準備樣本，提示對話框切回 UI 執行緒顯示。回傳 false 表示使用者取消。</summary>
    private bool ConfirmMixedFormatOnUi(IEnumerable<int> sampleChannels, bool modelIsGrayscale)
    {
        bool ok = true;
        void Run() => ok = VzAiStudio.App.Services.GrayColorTrainUi.ConfirmIfNeeded(
            System.Windows.Application.Current?.MainWindow, modelIsGrayscale, sampleChannels, _session.Logs);
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            dispatcher.Invoke(Run);
        else
            Run();
        if (!ok)
            StatusText = "已取消訓練。";
        return ok;
    }

    private RgbImageBuffer LoadRgb(string imageId)
    {
        var project = _session.ActiveProject!;
        return VzAiStudio.App.Services.TrainingImageCacheBridge.LoadForTraining(
            ProjectService.ResolveImagePath(project.RootPath, project.Catalog.Images.First(i => i.Id == imageId)), _loader);
    }

    private void MaybeWarnViewChange()
    {
        var project = _session.ActiveProject!;
        var node = FlowGraph.FindNode(project.Flow, _nodeId);
        if (node is null) return;
        var incoming = FlowGraph.Incoming(project.Flow, _nodeId).FirstOrDefault();
        if (incoming is null) return;
        try
        {
            var views = _session.ViewConverters.LoadOrCreate(project, incoming.FromNodeId);
            var detect = ViewChangeDetector.DetectDocument(views);
            if (detect.IsLargeChange)
                RequestNotice?.Invoke("視圖變更警告", detect.Summary);
        }
        catch
        {
            // 無視圖檔時不阻擋。
        }
    }

    private GeometryAugmentConfig BuildGeometry() => new()
    {
        FlipVertical = FlipVertical,
        FlipHorizontal = FlipHorizontal,
        Rotate90 = Rotate90,
        Rotate180 = Rotate180,
        CropOverflow = CropOverflow,
        SlightRotate = SlightRotate,
        ShiftVertical = ShiftVertical,
        ShiftHorizontal = ShiftHorizontal,
        Scale = ScaleAugment
    };

    private PreprocessAugmentConfig BuildPreprocess() => new()
    {
        Lighting = Lighting,
        Contrast = Contrast,
        Noise = Noise,
        Sharpen = Sharpen,
        ColorFilter = ColorFilter,
        LightingGradient = LightingGradient
    };

    private static string TitleOf(string typeId) => typeId switch
    {
        "unsuper-segment" => "非監督分割",
        "unsuper-classify" => "非監督分類",
        "el-unsuper-segment" => "EL 非監督分割",
        "el-classify" => "EL 分類",
        "el-unsuper-classify" => "EL 非監督分類",
        "el-anomaly-classify" => "EL 異常分類",
        _ => typeId
    };

    private static string HintOf(string typeId) => typeId switch
    {
        "unsuper-segment" => "只用 OK 圖訓練。測試集才標缺陷。邏輯類缺陷時得分上限改為 0..2。",
        "unsuper-classify" => "只學 OK 圖，輸出整張 OK／NG。分數 < NG 閾值為 OK。",
        "el-unsuper-segment" => "5～10 張 OK 圖即可。無顯卡、無 LibTorch 秒跑。調整閾值不重建模。",
        "el-classify" => "少量標注樣本。得分閾值 0 使用自動推薦值。無顯卡秒跑。",
        "el-unsuper-classify" => "少量 OK 圖整圖判定。無顯卡秒跑。",
        "el-anomaly-classify" => "分塊空間網格，可抓局部錯料。輸出正常結果得分 NormalScore。",
        _ => ""
    };
}

