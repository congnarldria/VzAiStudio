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
    private bool _busy;

    public LocationTrainingViewModel(StudioSession session, string nodeId, bool assembly)
    {
        _session = session;
        _nodeId = nodeId;
        _assembly = assembly;
        NodeTitle = (assembly ? "裝配檢查" : "定位") + " — 訓練／測試／評估";
        ProbeCommand = new RelayCommand(RefreshDevice);
        StartTrainCommand = new RelayCommand(() => _ = TrainAsync(false), () => !_busy);
        ResumeTrainCommand = new RelayCommand(() => _ = TrainAsync(true), () => !_busy);
        StopTrainCommand = new RelayCommand(() => { _stopRequested = true; VzAiStudio.App.Services.LongOperationHub.Shared.RequestStop(); });
        InferCommand = new RelayCommand(() => _ = InferAsync(), () => !_busy);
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

    private const string BusyMessage = "已有長時間作業執行中，請等待完成或先按底部進度區塊旁的「停止」。";

    private static void OnUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            action();
        else
            dispatcher.BeginInvoke(action);
    }

    private string ModuleName => _assembly ? "裝配檢查" : "定位";

    private async Task TrainAsync(bool resume)
    {
        var project = _session.ActiveProject;
        if (project is null) return;
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        if (_busy || !hub.TryBegin(ModuleName + "訓練", "正在準備訓練樣本…", out var token))
        {
            StatusText = BusyMessage;
            return;
        }

        _session.Logs.Info("開始訓練：定位／裝配節點 " + _nodeId);
        _busy = true;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        string outcome = "完成";
        string finalStatus = "訓練完成。";
        try
        {
            _train.TrainMode = resume ? TrainMode.Resume : TrainMode.Regular;
            if (resume) _train.ExtraEpochs = Math.Max(1, _train.ExtraEpochs == 0 ? 5 : _train.ExtraEpochs);
            StatusText = "正在準備訓練樣本…";
            var samples = await Task.Run(() => CollectSamples(), token);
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
            StatusText = resume ? "續訓中…" : "訓練中…";
            hub.Report($"正在訓練 準備中（訓練樣本 {samples.Count} 個）…", 0, 0, "", force: true);
            var result = await Task.Run(() => _session.LocationTraining.Train(project, _nodeId, _train, samples,
                () => _stopRequested || token.IsCancellationRequested,
                (epoch, total, loss, rec, prec) =>
                {
                    hub.Report($"正在訓練 第 {epoch}/{total} 輪  Loss={loss:0.000}", epoch, Math.Max(1, total), $"第 {epoch}/{total} 輪");
                    // 曲線集合屬於 UI，必須回到 UI 執行緒更新。
                    OnUi(() =>
                    {
                        CurvePoints.Add(new TrainingCurvePoint { Epoch = epoch, Loss = loss, PixelRecall = rec, PixelPrecision = prec });
                        CurveSummary = $"第 {epoch}/{total} 輪  Loss={loss:0.000}";
                    });
                }), token);
            if (!result.Success)
            {
                StatusText = result.Message;
                outcome = "失敗";
                finalStatus = result.Message;
                _session.Logs.Error(ModuleName + "訓練", "訓練失敗：" + result.Message);
                RequestNotice?.Invoke("定位訓練", result.Message);
                return;
            }

            bool stopped = token.IsCancellationRequested || _stopRequested ||
                           (result.Json?.Contains("\"stopped\":true", StringComparison.Ordinal) ?? false);
            if (stopped)
            {
                bool saved = NativeSegmentationBridge.DidSaveCheckpoint(result.Json);
                StatusText = saved
                    ? ModuleName + "訓練已停止。已保留最後一個完整輪次的檢查點，可稍後用「繼續訓練」接續。"
                    : ModuleName + "訓練已停止。尚未完成任何新的完整輪次，既有模型與檢查點未被覆寫。";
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
            StatusText = ModuleName + "訓練已停止。尚未進入原生訓練，既有模型未被修改。";
            outcome = "已停止";
            finalStatus = StatusText;
        }
        catch (Exception ex)
        {
            _session.Logs.Error(ModuleName + "訓練", "訓練發生例外：" + ex.Message, ex);
            StatusText = "訓練失敗：" + ex.Message;
            outcome = "失敗";
            finalStatus = StatusText;
            RequestNotice?.Invoke("定位訓練", ex.Message);
        }
        finally
        {
            _busy = false;
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
            hub.Finish(outcome, finalStatus);
        }
        _session.Logs.Info("結束訓練：定位／裝配節點 " + _nodeId + "，狀態：" + StatusText);
    }

    private async Task InferAsync()
    {
        var project = _session.ActiveProject;
        if (project is null || VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId).Count == 0) return;
        var hub = VzAiStudio.App.Services.LongOperationHub.Shared;
        if (_busy || !hub.TryBegin(ModuleName + "全資料夾推論", "正在準備推理…", out var token))
        {
            StatusText = BusyMessage;
            return;
        }

        _session.Logs.Info("開始推論：定位／裝配節點 " + _nodeId);
        _busy = true;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        string outcome = "完成";
        string finalStatus = "推理完成。";
        try
        {
            StatusText = "推理中…";
            int ok = 0, fail = 0, points = 0;
            string lastJson = "";
            string lastError = "";
            var images = VzAiStudio.Core.Flow.FlowNodeImageScopes.ImagesFor(project, _nodeId).ToList();
            int total = images.Count;
            int done = 0;
            foreach (var image in images)
            {
                if (token.IsCancellationRequested)
                {
                    outcome = "已停止";
                    StatusText = $"{ModuleName}推理已停止：已處理 {done}/{total} 張。已完成的推理結果都已保存。";
                    finalStatus = StatusText;
                    return;
                }

                done++;
                hub.Report($"正在推理 影像 {done}/{total}：{image.FileName}", done - 1, total, $"影像 {done}/{total}");
                var path = ProjectService.ResolveImagePath(project.RootPath, image);
                if (!File.Exists(path)) { fail++; continue; }
                var one = await Task.Run(() =>
                {
                    int localOk = 0, localFail = 0, localPoints = 0;
                    string json = "";
                    string err = "";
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
                            var result = _session.LocationTraining.InferImage(project.RootPath, _nodeId, cacheId, _train, _infer, cropped.Rgb, cropped.Width, cropped.Height, 3);
                            if (result.Success)
                            {
                                localOk++;
                                json = result.Json;
                                localPoints += _session.LocationTraining.TryLoadPrediction(project.RootPath, _nodeId, cacheId)?.RawPoints.Count ?? 0;
                            }
                            else
                            {
                                localFail++;
                                err = result.Message;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        localFail++;
                        err = ex.Message;
                    }
                    return (localOk, localFail, localPoints, json, err);
                }, token);
                ok += one.localOk;
                fail += one.localFail;
                points += one.localPoints;
                if (!string.IsNullOrEmpty(one.json)) lastJson = one.json;
                if (!string.IsNullOrEmpty(one.err)) lastError = one.err;
                hub.Report($"正在推理 影像 {done}/{total}：{image.FileName}", done, total, $"影像 {done}/{total}");
            }

            hub.Report("正在整理推理結果…", total, Math.Max(1, total), $"影像 {total}/{total}", force: true);
            if (ok == 0)
            {
                StatusText = string.IsNullOrWhiteSpace(lastError) ? "推理失敗。" : lastError;
                outcome = "失敗";
                finalStatus = StatusText;
                RequestNotice?.Invoke("定位推理", StatusText);
                return;
            }

            StatusText = $"推理完成：成功 {ok} 張、失敗 {fail} 張，共 {points} 個推理點，已保存推理快取。";
            EvalSummary = lastJson;
            finalStatus = StatusText;
            if (fail > 0)
                RequestNotice?.Invoke("定位推理", StatusText + "\n" + lastError);
        }
        catch (OperationCanceledException)
        {
            StatusText = ModuleName + "推理已停止。已完成的推理結果都已保存，可再次啟動。";
            outcome = "已停止";
            finalStatus = StatusText;
        }
        catch (Exception ex)
        {
            _session.Logs.Error(ModuleName + "推論", "推理發生例外：" + ex.Message, ex);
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
            _session.Locations,
            _session.Assemblies,
            _session.ViewConverters);
    }
}
