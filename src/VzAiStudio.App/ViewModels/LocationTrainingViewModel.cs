using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Location;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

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

    private void RefreshDevice()
    {
        var probe = _session.LocationTraining.Native.Probe();
        DeviceText = $"API={_session.LocationTraining.Native.GetApiVersion()}  LibTorch={(probe.HasLibTorch ? "是" : "否")}  CUDA={(probe.CudaAvailable ? "可用" : "不可用")}  {probe.Message}";
    }

    private async Task TrainAsync(bool resume)
    {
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
    }

    private async Task InferAsync()
    {
        var project = _session.ActiveProject;
        if (project is null || project.Catalog.Images.Count == 0) return;
        var image = project.Catalog.Images[0];
        var bmp = _loader.LoadFullImage(ProjectService.ResolveImagePath(project.RootPath, image));
        var rgb = RgbImageBufferConverter.FromBitmap(bmp);
        StatusText = "推理中…";
        var result = await Task.Run(() => _session.LocationTraining.Infer(project.RootPath, _nodeId, _train, _infer, rgb.Rgb, rgb.Width, rgb.Height, 3));
        StatusText = result.Success ? "推理完成。" : result.Message;
        if (!result.Success)
            RequestNotice?.Invoke("定位推理", result.Message);
        else
            EvalSummary = result.Json;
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
        var samples = new List<LocationTrainSample>();
        foreach (var img in project.Catalog.Images)
        {
            var path = ProjectService.ResolveImagePath(project.RootPath, img);
            if (!File.Exists(path)) continue;
            try
            {
                var bmp = _loader.LoadFullImage(path);
                var rgb = RgbImageBufferConverter.FromBitmap(bmp);
                List<LocationPoint> points;
                if (_assembly)
                {
                    var doc = _session.Assemblies.LoadOrCreate(project, _nodeId);
                    points = doc.Images.TryGetValue(img.Id, out var rec) && rec.Views.TryGetValue(ViewClipBuilder.FullViewId, out var view) ? view.Points : [];
                }
                else
                {
                    points = _session.Locations.LoadPoints(project.RootPath, _nodeId, img.Id, ViewClipBuilder.FullViewId);
                }

                if (points.Count == 0) continue;
                samples.Add(new LocationTrainSample
                {
                    ImageId = img.Id, Width = rgb.Width, Height = rgb.Height, Channels = 3, Image = rgb.Rgb,
                    Ignore = _assembly ? new byte[rgb.Width * rgb.Height] : _session.Locations.LoadIgnore(project.RootPath, _nodeId, img.Id, ViewClipBuilder.FullViewId, rgb.Width, rgb.Height),
                    Points = points
                });
            }
            catch
            {
                // 無法解碼的測試影像略過，不產生假樣本。
            }
        }

        return samples;
    }
}
