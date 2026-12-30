using System.Windows;
using System.Windows.Input;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Anomaly;
using VzAiStudio.Core.Format;
using VzAiStudio.Core.Training;

namespace VzAiStudio.App.ViewModels;

/// <summary>非監督工作台的 EfficientAD 參數與訓練流程。</summary>
public sealed partial class AnomalyWorkbenchViewModel
{
    private EfficientAdConfig _ead = new();
    private bool _trainedWithEfficientAd;

    public string[] EfficientAdSizeNames { get; } = ["EfficientAD-S（預設，較快）", "EfficientAD-M（較重，建議用 GPU）"];
    public int EfficientAdSizeIndex
    {
        get => _ead.ModelSize == EfficientAdConfig.Medium ? 1 : 0;
        set
        {
            _ead.ModelSize = value == 1 ? EfficientAdConfig.Medium : EfficientAdConfig.Small;
            _ead.TeacherWeightsPath = null;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EfficientAdWeightsStatus));
            OnPropertyChanged(nameof(EfficientAdTrainButtonHintVisibility));
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }
    public int EfficientAdInputWidth { get => _ead.InputWidth; set { _ead.InputWidth = value; OnPropertyChanged(); } }
    public int EfficientAdInputHeight { get => _ead.InputHeight; set { _ead.InputHeight = value; OnPropertyChanged(); } }
    public int EfficientAdTrainSteps { get => _ead.TrainSteps; set { _ead.TrainSteps = value; OnPropertyChanged(); } }

    public string EfficientAdWeightsStatus
    {
        get
        {
            var found = EfficientAdSupport.FindTeacher(_ead);
            return found is null ? EfficientAdSupport.MissingTeacherMessage(_ead) : "teacher 權重：" + found;
        }
    }

    public ICommand BrowseEfficientAdWeightsCommand => _browseEad ??= new RelayCommand(BrowseEfficientAdWeights);
    public ICommand ClearEfficientAdWeightsCommand => _clearEad ??= new RelayCommand(() => SetEfficientAdWeights(null));
    private ICommand? _browseEad, _clearEad;

    private void LoadEfficientAdState(EfficientAdConfig? saved)
    {
        var info = ReadEfficientAdInfo();
        if (saved is not null) _ead = saved;
        else if (info is not null)
            _ead = new EfficientAdConfig { ModelSize = info.ModelSize == EfficientAdConfig.Medium ? info.ModelSize : EfficientAdConfig.Small };
        if (info is not null)
        {
            ModelModeIndex = EfficientAdIndex;
            ResultText = "目前模型：EfficientAD。" + info.Describe();
        }
        _trainedWithEfficientAd = info is not null;
        if (_trainedWithEfficientAd) _trainedWithPatchCore = false;
        OnPropertyChanged(nameof(EfficientAdWeightsStatus));
        OnPropertyChanged(nameof(EfficientAdPanelVisibility));
    }

    private EfficientAdModelInfo? ReadEfficientAdInfo()
    {
        var root = _session.ActiveProject!.RootPath;
        return _typeId == "unsuper-segment"
            ? EfficientAdSupport.ReadModelInfo(UnsupervisedSegTrainingService.NodeDir(root, _nodeId), StudioFormat.UnsuperSegWeightsFileName)
            : EfficientAdSupport.ReadModelInfo(UnsupervisedClsTrainingService.NodeDir(root, _nodeId), StudioFormat.UnsuperClsWeightsFileName);
    }

    private void SetEfficientAdWeights(string? path)
    {
        _ead.TeacherWeightsPath = path;
        OnPropertyChanged(nameof(EfficientAdWeightsStatus));
        OnPropertyChanged(nameof(EfficientAdTrainButtonHintVisibility));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    private void BrowseEfficientAdWeights()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "選擇 EfficientAD teacher 權重", Filter = "EfficientAD teacher 權重 (*.vzead)|*.vzead", CheckFileExists = true };
        if (dlg.ShowDialog() == true) SetEfficientAdWeights(dlg.FileName);
    }

    private bool CanStartTrain()
    {
        if (_busy) return false;
        if (IsEfficientAdSelected && _ead.ModelSize != EfficientAdConfig.TestSize && EfficientAdSupport.FindTeacher(_ead) is null)
            return false;
        return true;
    }

    private void TrainEfficientAd(CancellationToken token, LongOperationHub hub)
    {
        var project = _session.ActiveProject!;
        var ead = new EfficientAdConfig
        {
            ModelSize = _ead.ModelSize, TeacherWeightsPath = _ead.TeacherWeightsPath,
            InputWidth = _ead.InputWidth, InputHeight = _ead.InputHeight, TrainSteps = _ead.TrainSteps
        };
        ead.Clamp();
        void Fail(string message) { _session.Logs.Info("EfficientAD：" + message); StatusText = message; RequestNotice?.Invoke("EfficientAD", message); }
        if (ead.ModelSize != EfficientAdConfig.TestSize && EfficientAdSupport.FindTeacher(ead) is null) { Fail(EfficientAdSupport.MissingTeacherMessage(ead)); return; }

        var labels = PatchLabels(out _);
        var okImages = project.Catalog.Images.Where(i => labels.TryGetValue(i.Id, out var r) && r.Status == UnsupervisedImageStatus.Ok && !r.HasDefectMask).ToList();
        if (okImages.Count == 0) { Fail("EfficientAD 只使用已標為 OK 的影像。請先把良品影像標為 OK。"); return; }

        var samples = new List<UnsupervisedTrainSample>();
        foreach (var img in okImages)
        {
            token.ThrowIfCancellationRequested();
            hub.Report($"正在載入 OK 圖 {samples.Count + 1}/{okImages.Count}", samples.Count, okImages.Count, $"{samples.Count + 1}/{okImages.Count}");
            var rgb = LoadRgb(img.Id);
            samples.Add(new UnsupervisedTrainSample { ImageId = img.Id, Width = rgb.Width, Height = rgb.Height, Channels = rgb.ModelChannels, Image = rgb.ModelBytes, Status = UnsupervisedImageStatus.Ok });
        }
        hub.Report("正在載入 EfficientAD teacher 權重…", 0, 0, "", force: true);
        var device = (ComputeDeviceMode)Math.Clamp(DeviceModeIndex, 0, 2);
        Func<bool> stop = () => token.IsCancellationRequested;
        Action<int, int, double, double, double> progress = (step, total, loss, _, _) => hub.Report(EfficientAdSupport.DescribeProgress(step, total) + (loss > 0 ? $"  Loss={loss:0.####}" : ""), step, Math.Max(1, total), $"{step}%");
        var channel = samples.All(s => s.Channels == 1) ? ChannelMode.Grayscale : ChannelMode.Color;
        if (!ConfirmMixedFormatOnUi(samples.Select(s => s.Channels), channel == ChannelMode.Grayscale))
            return;
        var result = _typeId == "unsuper-segment"
            ? _session.UnsuperSegTraining.Train(project, _nodeId, new UnsupervisedSegTrainConfig
            { ModelMode = UnsupervisedSegModelMode.EfficientAd, EfficientAd = ead, Epochs = Epochs, BatchSize = 1, DeviceMode = device, ChannelMode = channel, Geometry = BuildGeometry() }, samples, null, stop, progress)
            : _session.UnsuperClsTraining.Train(project, _nodeId, new UnsupervisedClsTrainConfig
            { EfficientAd = ead, Epochs = Epochs, BatchSize = 1, DeviceMode = device, ChannelMode = channel, Geometry = BuildGeometry() }, samples, null, stop, progress);
        if (!result.Success) { Fail(result.Message); return; }
        if (!NativeSegmentationBridge.DidSaveCheckpoint(result.Json)) { StatusText = "EfficientAD 訓練已停止，既有模型未被覆寫。"; return; }

        _trainedWithEfficientAd = true;
        _trainedWithPatchCore = false;
        var text = EfficientAdSupport.DescribeTrainResult(result.Json);
        var dispatcher = Application.Current?.Dispatcher;
        void ResetScale()
        {
            _samples.Clear();
            Chart = null;
            MetricsText = "";
            LogicDefect = false;
            PixelThreshold = 0.5;
            RegionThreshold = 0.5;
            Threshold = 0.5;
            if (_typeId == "unsuper-segment")
                _session.UnsuperSegTraining.SaveInfer(project.RootPath, _nodeId, new UnsupervisedSegInferConfig { MinDefectDiameter = MinDefectDiameter, DeviceMode = device });
            else
                _session.UnsuperClsTraining.SaveInfer(project.RootPath, _nodeId, new UnsupervisedClsInferConfig { AutoDefectRadius = AutoDefectRadius, DefectRadius = DefectRadius, DeviceMode = device });
        }
        if (dispatcher is null || dispatcher.CheckAccess()) ResetScale(); else dispatcher.Invoke(ResetScale);
        _session.Logs.Info(text);
        StatusText = text + " 預設門檻已設為 0.5。";
        ResultText = text;
    }
}
