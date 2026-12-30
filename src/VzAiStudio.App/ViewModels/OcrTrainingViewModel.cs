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
        StartTrainCommand = new RelayCommand(() => _ = TrainAsync(false), () => !_busy);
        ResumeTrainCommand = new RelayCommand(() => _ = TrainAsync(true), () => !_busy);
        StopTrainCommand = new RelayCommand(() => { _stopRequested = true; VzAiStudio.App.Services.LongOperationHub.Shared.RequestStop(); });
        InferCommand = new RelayCommand(() => _ = InferAsync(), () => !_busy);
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

    private bool _busy;
    private const string BusyMessage = "已有長時間作業執行中，請等待完成或先按底部進度區塊旁的「停止」。";

    private async Task TrainAsync(bool resume)
    {
        var project = _session.ActiveProject;
        if (project is null) return;
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        if (_busy || !hub.TryBegin("OCR 訓練", "正在準備 OCR 訓練樣本…", out var token))
        {
            StatusText = BusyMessage;
            return;
        }

        _session.Logs.Info("開始訓練：OCR 節點 " + _nodeId);
        _busy = true;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        string outcome = "完成";
        string finalStatus = "訓練完成。";
        try
        {
            _train.TrainMode = resume ? TrainMode.Resume : TrainMode.Regular;
            var samples = await Task.Run(() => ModuleViewSampleBuilder.BuildOcrSamples(
                project,
                _nodeId,
                VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId).Select(i => i.Id),
                id =>
                {
                    var img = project.Catalog.Images.FirstOrDefault(x => x.Id == id);
                    if (img is null) return null;
                    var path = ProjectService.ResolveImagePath(project.RootPath, img);
                    if (!File.Exists(path)) return null;
                    try { return VzAiStudio.App.Services.TrainingImageCacheBridge.LoadForTraining(path, _loader); }
                    catch { return null; }
                },
                _session.Ocrs,
                _session.ViewConverters), token);

            if (!VzAiStudio.App.Services.GrayColorTrainUi.ConfirmIfNeeded(
                    System.Windows.Application.Current?.MainWindow,
                    _train.ChannelMode == VzAiStudio.Core.Training.ChannelMode.Grayscale,
                    samples.Select(s => s.Channels),
                    _session.Logs))
            {
                outcome = "已取消";
                finalStatus = "已取消訓練。";
                StatusText = finalStatus;
                return;
            }

            _stopRequested = false;
            hub.Report($"正在訓練 準備中（訓練樣本 {samples.Count} 個）…", 0, 0, "", force: true);
            var result = await Task.Run(() => _session.OcrTraining.Train(project, _nodeId, _train, samples,
                () => _stopRequested || token.IsCancellationRequested,
                (epoch, total, loss, rec, prec) =>
                    hub.Report($"正在訓練 第 {epoch}/{total} 輪  Loss={loss:0.####}", epoch, Math.Max(1, total), $"第 {epoch}/{total} 輪")), token);
            if (!result.Success)
            {
                StatusText = result.Message;
                outcome = "失敗";
                finalStatus = result.Message;
                _session.Logs.Error("OCR 訓練", "訓練失敗：" + result.Message);
                RequestNotice?.Invoke("OCR 訓練", result.Message);
                return;
            }

            bool stopped = token.IsCancellationRequested || _stopRequested ||
                           (result.Json?.Contains("\"stopped\":true", StringComparison.Ordinal) ?? false);
            if (stopped)
            {
                bool saved = NativeSegmentationBridge.DidSaveCheckpoint(result.Json);
                StatusText = saved
                    ? "OCR 訓練已停止。已保留最後一個完整輪次的檢查點，可稍後用「繼續訓練」接續。"
                    : "OCR 訓練已停止。尚未完成任何新的完整輪次，既有模型與檢查點未被覆寫。";
                outcome = "已停止";
            }
            else
            {
                StatusText = "訓練完成。";
            }
            finalStatus = StatusText;
        }
        catch (OperationCanceledException)
        {
            StatusText = "OCR 訓練已停止。尚未進入原生訓練，既有模型未被修改。";
            outcome = "已停止";
            finalStatus = StatusText;
        }
        catch (Exception ex)
        {
            _session.Logs.Error("OCR 訓練", "訓練發生例外：" + ex.Message, ex);
            StatusText = "訓練失敗：" + ex.Message;
            outcome = "失敗";
            finalStatus = StatusText;
            RequestNotice?.Invoke("OCR 訓練", ex.Message);
        }
        finally
        {
            _busy = false;
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
            hub.Finish(outcome, finalStatus);
        }
        _session.Logs.Info("結束訓練：OCR 節點 " + _nodeId + "，狀態：" + StatusText);
    }

    private async Task InferAsync()
    {
        var project = _session.ActiveProject;
        if (project is null || VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId).Count == 0) return;
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        if (_busy || !hub.TryBegin("OCR 推論", "正在準備推理…", out var token))
        {
            StatusText = BusyMessage;
            return;
        }

        _session.Logs.Info("開始推論：OCR 節點 " + _nodeId);
        _busy = true;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        string outcome = "完成";
        string finalStatus = "推理完成。";
        try
        {
            // 原本只推理第一張；維持相同行為，但讀圖與原生推理改在背景執行緒。
            var img = VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId)[0];
            hub.Report($"正在推理：{img.FileName}", 0, 0, "", force: true);
            var (result, viewCount, hasView) = await Task.Run(() =>
            {
                var bmp = _loader.LoadFullImage(ProjectService.ResolveImagePath(project.RootPath, img));
                var rgb = RgbImageBufferConverter.FromBitmap(bmp);
                var targets = UpstreamViewResolver.ResolveExecutionTargets(
                    project.Flow, _nodeId, img.Id, vcId => _session.ViewConverters.PeekOrDefault(project.RootPath, vcId));
                NativeCallResult? lastResult = null;
                int index = 0;
                foreach (var target in targets)
                {
                    token.ThrowIfCancellationRequested();
                    index++;
                    hub.Report($"正在推理 視圖 {index}/{targets.Count}：{img.FileName}", index - 1, targets.Count, $"視圖 {index}/{targets.Count}");
                    var cropped = ViewImageCropper.Crop(rgb, target.View);
                    lastResult = _session.OcrTraining.Infer(project.RootPath, _nodeId, _train, _infer, cropped.Rgb, cropped.Width, cropped.Height, 3);
                    if (!lastResult.Success)
                        break;
                }
                return (lastResult ?? new NativeCallResult { Success = false, Message = "無可用視圖進行推理。" }, targets.Count, targets.Any(t => t.View is not null));
            }, token);
            StatusText = result.Success ? (hasView ? $"推理完成（已套用 {viewCount} 個視圖）。" : "推理完成。") : result.Message;
            finalStatus = StatusText;
            if (!result.Success)
            {
                outcome = "失敗";
                RequestNotice?.Invoke("OCR 推理", result.Message);
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = "OCR 推理已停止。";
            outcome = "已停止";
            finalStatus = StatusText;
        }
        catch (Exception ex)
        {
            _session.Logs.Error("OCR 推論", "推理發生例外：" + ex.Message, ex);
            StatusText = "推理失敗：" + ex.Message;
            outcome = "失敗";
            finalStatus = StatusText;
            RequestNotice?.Invoke("OCR 推理", ex.Message);
        }
        finally
        {
            _busy = false;
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
            hub.Finish(outcome, finalStatus);
        }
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
