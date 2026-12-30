using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;

namespace VzAiStudio.App.ViewModels;

/// <summary>定位／裝配檢查訓練、推理與評估。無 TensorRT，誠實註記。</summary>
public sealed class LocationTrainingViewModel : ViewModelBase
{
    private readonly StudioSession _session;
    private readonly string _nodeId;
    private readonly bool _assembly;
    private readonly ImageLoaderService _loader = new();
    private readonly LocationTrainConfig _train = new();
    private readonly LocationInferConfig _infer = new();
    private string _statusText = "就緒";
    private string _deviceText = "尚未探測";
    private string _curveSummary = "尚無訓練曲線。";
    private string _evalSummary = "";
    private volatile bool _stopRequested;

    public LocationTrainingViewModel(StudioSession session, string nodeId, bool assembly)
    {
        _session = session;
        _nodeId = nodeId;
        _assembly = assembly;
        NodeTitle = (assembly ? "裝配檢查" : "定位") + " — 訓練／測試／評估";
        ProbeCommand = new RelayCommand(RefreshDevice);
        StartTrainCommand = new RelayCommand(() => _ = TrainAsync(false));
        ResumeTrainCommand = new RelayCommand(() => _ = TrainAsync(true));
        StopTrainCommand = new RelayCommand(() => _stopRequested = true);
        InferCommand = new RelayCommand(() => _ = InferAsync());
        EvaluateCommand = new RelayCommand(Evaluate);
        SelfTestCpuCommand = new RelayCommand(() => SelfTest("cpu"));
        SelfTestCudaCommand = new RelayCommand(() => SelfTest("cuda"));
        CloseCommand = new RelayCommand(() => RequestClose?.Invoke());
        BrowsePretrainedModelCommand = new RelayCommand(BrowsePretrainedModel);
        ClearPretrainedModelCommand = new RelayCommand(() =>
        {
            PretrainedModelPath = "";
            StatusText = "已清空預訓練模型起跑權重設定。";
        });
        RefreshDevice();
    }

    public event Action<string, string>? RequestNotice;
    public event Action? RequestClose;
    public string NodeTitle { get; }
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }
    public string DeviceText { get => _deviceText; set => SetProperty(ref _deviceText, value); }
    public string CurveSummary { get => _curveSummary; set => SetProperty(ref _curveSummary, value); }
    public string EvalSummary { get => _evalSummary; set => SetProperty(ref _evalSummary, value); }
    public string InferModeHint => "推理模式：FastStart。本階段沒有 TensorRT，不會假裝已啟用。";
    public ObservableCollection<TrainingCurvePoint> CurvePoints { get; } = new();
    public ICommand ProbeCommand { get; }
    public ICommand StartTrainCommand { get; }
    public ICommand ResumeTrainCommand { get; }
    public ICommand StopTrainCommand { get; }
    public ICommand InferCommand { get; }
    public ICommand EvaluateCommand { get; }
    public ICommand SelfTestCpuCommand { get; }
    public ICommand SelfTestCudaCommand { get; }
    public ICommand CloseCommand { get; }
    public ICommand BrowsePretrainedModelCommand { get; }
    public ICommand ClearPretrainedModelCommand { get; }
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

    public int Epochs { get => _train.Epochs; set { _train.Epochs = value; OnPropertyChanged(); } }
    public int BatchSize { get => _train.BatchSize; set { _train.BatchSize = value; OnPropertyChanged(); } }
    public int MaxSide { get => _train.MaxSide; set { _train.MaxSide = value; OnPropertyChanged(); } }
    public bool AutoMaxSide { get => _train.AutoMaxSide; set { _train.AutoMaxSide = value; OnPropertyChanged(); } }
    public bool HighPrecision { get => _train.NetworkKind == LocationNetworkKind.HighPrecision; set { _train.NetworkKind = value ? LocationNetworkKind.HighPrecision : LocationNetworkKind.Fast; OnPropertyChanged(); } }
    public bool PredictAngle { get => _train.PredictAngle; set { _train.PredictAngle = value; OnPropertyChanged(); } }
    public bool PredictSize { get => _train.PredictSize; set { _train.PredictSize = value; OnPropertyChanged(); } }
    public int DeviceModeIndex { get => (int)_train.DeviceMode; set { _train.DeviceMode = (ComputeDeviceMode)Math.Clamp(value, 0, 2); OnPropertyChanged(); } }
    public int CpuThreads { get => _train.CpuThreads; set { _train.CpuThreads = value; OnPropertyChanged(); } }
    public double Confidence { get => _infer.ConfidenceThreshold; set { _infer.ConfidenceThreshold = value; OnPropertyChanged(); } }
    public double SearchDensity { get => _infer.SearchDensity; set { _infer.SearchDensity = value; OnPropertyChanged(); } }
    public bool FlipH { get => _train.Geometry.FlipHorizontal; set { _train.Geometry.FlipHorizontal = value; OnPropertyChanged(); } }
    public bool FlipV { get => _train.Geometry.FlipVertical; set { _train.Geometry.FlipVertical = value; OnPropertyChanged(); } }
    public bool Rot90 { get => _train.Geometry.Rotate90; set { _train.Geometry.Rotate90 = value; OnPropertyChanged(); } }
    public double Lighting { get => _train.Preprocess.Lighting; set { _train.Preprocess.Lighting = value; OnPropertyChanged(); } }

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

    private void RefreshDevice()
    {
        var probe = _session.LocationTraining.Native.Probe();
        DeviceText = $"API={_session.LocationTraining.Native.GetApiVersion()}  LibTorch={(probe.HasLibTorch ? "是" : "否")}  CUDA={(probe.CudaAvailable ? "可用" : "不可用")}  {probe.Message}";
    }

    private async Task TrainAsync(bool resume)
    {
        _session.Logs.Info("開始訓練：定位／裝配節點 " + _nodeId);
        var project = _session.ActiveProject;
        if (project is null) return;
        _train.TrainMode = resume ? TrainMode.Resume : TrainMode.Regular;
        if (resume) _train.ExtraEpochs = Math.Max(1, _train.ExtraEpochs == 0 ? 5 : _train.ExtraEpochs);
        var samples = CollectSamples();
        _stopRequested = false;
        StatusText = resume ? "續訓中…" : "訓練中…";
        var result = await Task.Run(() => _session.LocationTraining.Train(project, _nodeId, _train, samples, () => _stopRequested,
            (epoch, total, loss, rec, prec) =>
            {
                CurvePoints.Add(new TrainingCurvePoint { Epoch = epoch, Loss = loss, PixelRecall = rec, PixelPrecision = prec });
                CurveSummary = $"第 {epoch}/{total} 輪  Loss={loss:0.000}";
            }));
        StatusText = result.Success ? "訓練完成。" : result.Message;
        if (!result.Success)
            RequestNotice?.Invoke("定位訓練", result.Message);
        _session.Logs.Info("結束訓練：定位／裝配節點 " + _nodeId + "，狀態：" + StatusText);
    }

    private async Task InferAsync()
    {
        _session.Logs.Info("開始推論：定位／裝配節點 " + _nodeId);
        var project = _session.ActiveProject;
        if (project is null || project.Catalog.Images.Count == 0) return;
        StatusText = "推理中…";
        // 逐張推理並把每張影像的真實推理點存成推理快取，
        // 讓標注視窗的「保存測試結果為標注」能依目前影像讀回結果。
        int ok = 0, fail = 0, points = 0;
        string lastJson = "";
        string lastError = "";
        foreach (var image in project.Catalog.Images)
        {
            var path = ProjectService.ResolveImagePath(project.RootPath, image);
            if (!File.Exists(path)) { fail++; continue; }
            try
            {
                var bmp = _loader.LoadFullImage(path);
                var rgb = RgbImageBufferConverter.FromBitmap(bmp);
                var targets = UpstreamViewResolver.ResolveExecutionTargets(
                    project.Flow, _nodeId, image.Id, vcId => _session.ViewConverters.PeekOrDefault(project.RootPath, vcId));
                foreach (var target in targets)
                {
                    var cropped = ViewImageCropper.Crop(rgb, target.View);
                    var cacheId = targets.Count == 1 ? image.Id : UpstreamViewResolver.MakeSampleId(image.Id, target.ViewId);
                    var result = await Task.Run(() => _session.LocationTraining.InferImage(project.RootPath, _nodeId, cacheId, _train, _infer, cropped.Rgb, cropped.Width, cropped.Height, 3));
                    if (result.Success)
                    {
                        ok++;
                        lastJson = result.Json;
                        points += _session.LocationTraining.TryLoadPrediction(project.RootPath, _nodeId, cacheId)?.RawPoints.Count ?? 0;
                    }
                    else
                    {
                        fail++;
                        lastError = result.Message;
                    }
                }
            }
            catch (Exception ex)
            {
                fail++;
                lastError = ex.Message;
            }
        }

        if (ok == 0)
        {
            StatusText = string.IsNullOrWhiteSpace(lastError) ? "推理失敗。" : lastError;
            RequestNotice?.Invoke("定位推理", StatusText);
            return;
        }

        StatusText = $"推理完成：成功 {ok} 張、失敗 {fail} 張，共 {points} 個推理點，已保存推理快取。";
        EvalSummary = lastJson;
        if (fail > 0)
            RequestNotice?.Invoke("定位推理", StatusText + "\n" + lastError);
        _session.Logs.Info("結束推論：定位／裝配節點 " + _nodeId + "，狀態：" + StatusText);
    }

    private void Evaluate()
    {
        EvalSummary = "評估會使用真實標注與推理點計算 P/R、漏檢／過檢、角度誤差與定位誤差。尚無推理快取時不會產生假曲線。";
    }

    private void SelfTest(string device)
    {
        var dir = Path.Combine(Path.GetTempPath(), "vz-loc-self");
        var result = _session.LocationTraining.Native.RunLocationSelfTest(dir, device);
        RequestNotice?.Invoke("定位自我測試", result.Success ? result.Json : result.Message);
    }

    private List<LocationTrainSample> CollectSamples()
    {
        var project = _session.ActiveProject!;
        return ModuleViewSampleBuilder.BuildLocationSamples(
            project,
            _nodeId,
            _assembly,
            project.Catalog.Images.Select(i => i.Id),
            id =>
            {
                var img = project.Catalog.Images.FirstOrDefault(x => x.Id == id);
                if (img is null) return null;
                var path = ProjectService.ResolveImagePath(project.RootPath, img);
                if (!File.Exists(path)) return null;
                try { return RgbImageBufferConverter.FromBitmap(_loader.LoadFullImage(path)); }
                catch { return null; }
            },
            _session.Locations,
            _session.Assemblies,
            _session.ViewConverters);
    }
}
