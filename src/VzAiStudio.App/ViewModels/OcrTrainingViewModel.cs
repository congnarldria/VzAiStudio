using System.IO;
using System.Windows.Input;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Ocr;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;
using VzAiStudio.Core.Viewing;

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
        var probe = _session.OcrTraining.Native.Probe();
        DeviceText = $"API={_session.OcrTraining.Native.GetApiVersion()}  LibTorch={(probe.HasLibTorch ? "是" : "否")}  CUDA={(probe.CudaAvailable ? "可用" : "不可用")}  {probe.Message}";
    }

    private async Task TrainAsync(bool resume)
    {
        _session.Logs.Info("開始訓練：OCR 節點 " + _nodeId);
        var project = _session.ActiveProject;
        if (project is null) return;
        _train.TrainMode = resume ? TrainMode.Resume : TrainMode.Regular;
        var samples = ModuleViewSampleBuilder.BuildOcrSamples(
            project,
            _nodeId,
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
            _session.Ocrs,
            _session.ViewConverters);

        _stopRequested = false;
        var result = await Task.Run(() => _session.OcrTraining.Train(project, _nodeId, _train, samples, () => _stopRequested));
        StatusText = result.Success ? "訓練完成。" : result.Message;
        if (!result.Success) RequestNotice?.Invoke("OCR 訓練", result.Message);
        _session.Logs.Info("結束訓練：OCR 節點 " + _nodeId + "，狀態：" + StatusText);
    }

    private async Task InferAsync()
    {
        _session.Logs.Info("開始推論：OCR 節點 " + _nodeId);
        var project = _session.ActiveProject;
        if (project is null || project.Catalog.Images.Count == 0) return;
        var img = project.Catalog.Images[0];
        var bmp = _loader.LoadFullImage(ProjectService.ResolveImagePath(project.RootPath, img));
        var rgb = RgbImageBufferConverter.FromBitmap(bmp);
        var targets = UpstreamViewResolver.ResolveExecutionTargets(
            project.Flow, _nodeId, img.Id, vcId => _session.ViewConverters.PeekOrDefault(project.RootPath, vcId));
        NativeCallResult? lastResult = null;
        foreach (var target in targets)
        {
            var cropped = ViewImageCropper.Crop(rgb, target.View);
            lastResult = await Task.Run(() => _session.OcrTraining.Infer(project.RootPath, _nodeId, _train, _infer, cropped.Rgb, cropped.Width, cropped.Height, 3));
            if (!lastResult.Success)
                break;
        }
        var result = lastResult ?? new NativeCallResult { Success = false, Message = "無可用視圖進行推理。" };
        StatusText = result.Success ? (targets.Any(t => t.View is not null) ? $"推理完成（已套用 {targets.Count} 個視圖）。" : "推理完成。") : result.Message;
        if (!result.Success) RequestNotice?.Invoke("OCR 推理", result.Message);
        _session.Logs.Info("結束推論：OCR 節點 " + _nodeId + "，狀態：" + StatusText);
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
