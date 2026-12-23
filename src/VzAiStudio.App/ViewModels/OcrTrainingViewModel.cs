using System.IO;
using System.Windows.Input;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.App.ViewModels;

/// <summary>OCR 訓練、推理、通用模型誠實說明。</summary>
public sealed class OcrTrainingViewModel : ViewModelBase
{
    private readonly StudioSession _session;
    private readonly string _nodeId;
    private readonly ImageLoaderService _loader = new();
    private readonly OcrTrainConfig _train = new();
    private readonly OcrInferConfig _infer = new();
    private string _statusText = "就緒";
    private string _deviceText = "尚未探測";
    private volatile bool _stopRequested;

    public OcrTrainingViewModel(StudioSession session, string nodeId)
    {
        _session = session;
        _nodeId = nodeId;
        NodeTitle = "字元識別 — 訓練／測試／評估";
        ProbeCommand = new RelayCommand(RefreshDevice);
        StartTrainCommand = new RelayCommand(() => _ = TrainAsync(false));
        ResumeTrainCommand = new RelayCommand(() => _ = TrainAsync(true));
        StopTrainCommand = new RelayCommand(() => _stopRequested = true);
        InferCommand = new RelayCommand(() => _ = InferAsync());
        ResetModelCommand = new RelayCommand(() => RequestNotice?.Invoke("重置為預設字元模型", _session.OcrTraining.ResetDefaultModelMessage()));
        MountWeightsCommand = new RelayCommand(Mount);
        SelfTestCpuCommand = new RelayCommand(() => SelfTest("cpu"));
        CloseCommand = new RelayCommand(() => RequestClose?.Invoke());
        RefreshDevice();
    }

    public event Action<string, string>? RequestNotice;
    public event Action? RequestClose;
    public event Func<string?>? RequestWeightPath;
    public string NodeTitle { get; }
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }
    public string DeviceText { get => _deviceText; set => SetProperty(ref _deviceText, value); }
    public int Epochs { get => _train.Epochs; set { _train.Epochs = value; OnPropertyChanged(); } }
    public int BatchSize { get => _train.BatchSize; set { _train.BatchSize = value; OnPropertyChanged(); } }
    public int MaxSide { get => _train.MaxSide; set { _train.MaxSide = value; OnPropertyChanged(); } }
    public int DeviceModeIndex { get => (int)_train.DeviceMode; set { _train.DeviceMode = (ComputeDeviceMode)Math.Clamp(value, 0, 2); OnPropertyChanged(); } }
    public int PolarityIndex { get => (int)_train.Polarity; set { _train.Polarity = (OcrPolarity)Math.Clamp(value, 0, 2); _infer.Polarity = _train.Polarity; OnPropertyChanged(); } }
    public ICommand ProbeCommand { get; }
    public ICommand StartTrainCommand { get; }
    public ICommand ResumeTrainCommand { get; }
    public ICommand StopTrainCommand { get; }
    public ICommand InferCommand { get; }
    public ICommand ResetModelCommand { get; }
    public ICommand MountWeightsCommand { get; }
    public ICommand SelfTestCpuCommand { get; }
    public ICommand CloseCommand { get; }

    private void RefreshDevice()
    {
        var probe = _session.OcrTraining.Native.Probe();
        DeviceText = $"API={_session.OcrTraining.Native.GetApiVersion()}  LibTorch={(probe.HasLibTorch ? "是" : "否")}  CUDA={(probe.CudaAvailable ? "可用" : "不可用")}  {probe.Message}";
    }

    private async Task TrainAsync(bool resume)
    {
        var project = _session.ActiveProject;
        if (project is null) return;
        _train.TrainMode = resume ? TrainMode.Resume : TrainMode.Regular;
        var samples = new List<OcrTrainSample>();
        foreach (var img in project.Catalog.Images)
        {
            var boxes = _session.Ocrs.LoadBoxes(project.RootPath, _nodeId, img.Id, ViewClipBuilder.FullViewId);
            if (boxes.Count == 0) continue;
            try
            {
                var bmp = _loader.LoadFullImage(ProjectService.ResolveImagePath(project.RootPath, img));
                var rgb = RgbImageBufferConverter.FromBitmap(bmp);
                samples.Add(new OcrTrainSample { ImageId = img.Id, Width = rgb.Width, Height = rgb.Height, Channels = 3, Image = rgb.Rgb, Boxes = boxes });
            }
            catch { }
        }

        _stopRequested = false;
        var result = await Task.Run(() => _session.OcrTraining.Train(project, _nodeId, _train, samples, () => _stopRequested));
        StatusText = result.Success ? "訓練完成。" : result.Message;
        if (!result.Success) RequestNotice?.Invoke("OCR 訓練", result.Message);
    }

    private async Task InferAsync()
    {
        var project = _session.ActiveProject;
        if (project is null || project.Catalog.Images.Count == 0) return;
        var img = project.Catalog.Images[0];
        var bmp = _loader.LoadFullImage(ProjectService.ResolveImagePath(project.RootPath, img));
        var rgb = RgbImageBufferConverter.FromBitmap(bmp);
        var result = await Task.Run(() => _session.OcrTraining.Infer(project.RootPath, _nodeId, _train, _infer, rgb.Rgb, rgb.Width, rgb.Height, 3));
        StatusText = result.Success ? "推理完成。" : result.Message;
        if (!result.Success) RequestNotice?.Invoke("OCR 推理", result.Message);
    }

    private void Mount()
    {
        var path = RequestWeightPath?.Invoke();
        if (string.IsNullOrWhiteSpace(path) || _session.ActiveProject is null) return;
        var result = _session.OcrTraining.MountExternalWeights(_session.ActiveProject.RootPath, _nodeId, path);
        RequestNotice?.Invoke("掛載外部權重", result.Message);
    }

    private void SelfTest(string device)
    {
        var result = _session.OcrTraining.Native.RunOcrSelfTest(Path.Combine(Path.GetTempPath(), "vz-ocr-self"), device);
        RequestNotice?.Invoke("OCR 自我測試", result.Success ? result.Json : result.Message);
    }
}
