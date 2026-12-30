using System.Windows.Input;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Segmentation.Sam;
using VzAiStudio.Core.Services;
using VzAiStudio.Sam;

namespace VzAiStudio.App.ViewModels;

/// <summary>分割標注工作區：SAM 智能標注（點／框提示、草稿、接受／修正／捨棄）。</summary>
public sealed partial class SegmentationViewModel
{
    private ISamSession? _samSession;
    private readonly object _samGate = new();
    private bool _samReady;
    private string _samUnavailableReason = "";
    private string _samDeviceStatus = "尚未載入 SAM。";
    private bool _samBusy;
    private int _samGeneration;

    public ICommand AcceptSamCommand { get; private set; } = null!;
    public ICommand SubtractSamCommand { get; private set; } = null!;
    public ICommand DiscardSamCommand { get; private set; } = null!;
    public ICommand RefreshSamStatusCommand { get; private set; } = null!;

    public bool SamReady
    {
        get => _samReady;
        private set => SetProperty(ref _samReady, value);
    }

    public string SamUnavailableReason
    {
        get => _samUnavailableReason;
        private set => SetProperty(ref _samUnavailableReason, value);
    }

    public string SamDeviceStatus
    {
        get => _samDeviceStatus;
        private set => SetProperty(ref _samDeviceStatus, value);
    }

    public bool SamBusy
    {
        get => _samBusy;
        private set => SetProperty(ref _samBusy, value);
    }

    public bool HasSamPreview => _editor.HasSamPreview;
    public bool HasSamPrompt => !_editor.SamPrompts.IsEmpty;
    public bool CanUseSam => SamReady && !SamBusy;
    public bool HasSamUnavailableReason => !SamReady;
    public string SamHint => SegmentationEditorState.SamUsageHint;
    public string SamButtonToolTip => SamReady
        ? "SAM 智能標注 — 左鍵正點、右鍵或 Shift＋左鍵負點、拖曳拉框。產生草稿後可修正再接受。"
        : "SAM 智能標注無法使用：" + SamUnavailableReason;

    private void BindSamCommands()
    {
        RefreshSamAvailability();
        AcceptSamCommand = new RelayCommand(() => ApplySam(subtract: false), () => HasSamPreview);
        SubtractSamCommand = new RelayCommand(() => ApplySam(subtract: true), () => HasSamPreview);
        DiscardSamCommand = new RelayCommand(DiscardSam, () => HasSamPreview || !_editor.SamPrompts.IsEmpty);
        RefreshSamStatusCommand = new RelayCommand(RefreshSamAvailability);
    }

    public void RefreshSamAvailability()
    {
        var status = SamRuntime.ProbeWeights();
        SamReady = status.Ready;
        SamUnavailableReason = status.Ready ? "" : status.Reason;
        if (!status.Ready)
        {
            SamDeviceStatus = status.Reason;
            StudioLogService.Default.Warn("SAM 權重探測失敗：" + status.Reason);
        }
        else
        {
            SamDeviceStatus = "權重已就緒。首次點選時才載入模型。" + (string.IsNullOrWhiteSpace(_samSession?.DeviceStatus) ? "" : " " + _samSession.DeviceStatus);
            StudioLogService.Default.Info($"SAM 權重就緒：{status.Directory}｜{status.Manifest?.Name}｜{status.Manifest?.License}");
        }

        OnPropertyChanged(nameof(CanUseSam));
        OnPropertyChanged(nameof(HasSamUnavailableReason));
        OnPropertyChanged(nameof(SamButtonToolTip));
        OnPropertyChanged(nameof(HasSamPreview));
    }

    public async Task HandleSamPointAsync(int x, int y, bool positive)
    {
        if (!EnsureSamUsable())
            return;
        _editor.SamPrompts.AddPoint(x, y, positive);
        StudioLogService.Default.Info($"SAM 加入{(positive ? "正" : "負")}點 ({x},{y})，影像 {_editor.CurrentImageId}／視圖 {_editor.CurrentViewId}");
        await RunSamPredictAsync();
    }

    public async Task HandleSamBoxAsync(MaskRect box)
    {
        if (!EnsureSamUsable())
            return;
        if (box.Width < 2 || box.Height < 2)
        {
            StatusText = "SAM 框太小，請重新拖曳。";
            return;
        }

        _editor.SamPrompts.SetBox(box);
        StudioLogService.Default.Info($"SAM 設定提示框 ({box.X},{box.Y},{box.Width}×{box.Height})，影像 {_editor.CurrentImageId}");
        await RunSamPredictAsync();
    }

    public async Task UndoSamPromptAsync()
    {
        if (!_editor.SamPrompts.RemoveLast())
        {
            StatusText = "沒有可撤回的 SAM 提示。";
            return;
        }

        if (_editor.SamPrompts.IsEmpty || !_editor.SamPrompts.HasForeground)
        {
            _editor.SetSamPreview(null);
            StatusText = "已撤回上一個 SAM 提示。";
            NotifySamUi();
            return;
        }

        await RunSamPredictAsync();
    }

    public void NotifySamDraftEdited()
    {
        StatusText = "已修正 SAM 草稿，接受後才會寫入標注。";
        NotifySamUi();
    }

    private bool EnsureSamUsable()
    {
        RefreshSamAvailability();
        if (!SamReady)
        {
            StatusText = SamUnavailableReason;
            RequestNotice?.Invoke("SAM 智能標注", SamUnavailableReason);
            return false;
        }

        if (_editor.CurrentImage is null)
        {
            StatusText = "尚未載入影像像素，無法執行 SAM。";
            return false;
        }

        return true;
    }

    private async Task RunSamPredictAsync()
    {
        var image = _editor.CurrentImage;
        if (image is null)
            return;

        var hub = LongOperationHub.Shared;
        if (!hub.TryBegin("SAM 智能標注", "正在準備 SAM…", out var ct))
        {
            StatusText = "已有長時間作業執行中，請等待完成或先按「停止」。";
            RequestNotice?.Invoke("SAM 智能標注", StatusText);
            return;
        }

        int generation = Interlocked.Increment(ref _samGeneration);
        SamBusy = true;
        OnPropertyChanged(nameof(CanUseSam));
        string outcome = "完成";
        string finalStatus = "";
        try
        {
            hub.Report("正在載入 SAM 模型…", 0, 3, "步驟 1／3", force: true);
            var session = await Task.Run(() => EnsureSamSession(), ct);
            SamDeviceStatus = session.DeviceStatus;
            ct.ThrowIfCancellationRequested();

            var prompts = _editor.SamPrompts.Snapshot();
            hub.Report("正在計算影像特徵（encoder）…", 1, 3, "步驟 2／3", force: true);
            StudioLogService.Default.Info($"SAM 預測開始：{image.Width}×{image.Height}｜{session.DeviceStatus}");
            var prediction = await Task.Run(() => session.Predict(image, prompts, ct), ct);
            StudioLogService.Default.Info($"SAM encoder 完成：{prediction.EncodeMilliseconds:0} ms｜{session.DeviceStatus}");
            ct.ThrowIfCancellationRequested();

            hub.Report("正在依提示產生遮罩（decoder）…", 2, 3, "步驟 3／3", force: true);
            var mask = prediction.Mask;
            if (generation != _samGeneration)
                return;

            _editor.SetSamPreview(mask);
            int pixels = mask.Count(v => v != 0);
            finalStatus = $"SAM 草稿已產生：{pixels} 像素，預估分數 {prediction.Score:0.000}，解碼 {prediction.DecodeMilliseconds:0} ms。可用筆刷／橡皮擦修正，Enter 接受，Esc 捨棄。";
            StatusText = finalStatus;
            StudioLogService.Default.Info($"SAM decoder 完成：{pixels} 像素｜分數 {prediction.Score:0.000}｜{prediction.DecodeMilliseconds:0} ms｜合計 {prediction.TotalMilliseconds:0} ms｜{session.DeviceStatus}");
            hub.Report(finalStatus, 3, 3, "步驟 3／3", force: true);
        }
        catch (OperationCanceledException)
        {
            outcome = "已停止";
            finalStatus = "已停止 SAM 運算，草稿未更新。";
            StatusText = finalStatus;
            StudioLogService.Default.Info("SAM 運算已由使用者停止。");
        }
        catch (Exception ex)
        {
            outcome = "失敗";
            finalStatus = ex is SamException ? ex.Message : "SAM 運算失敗：" + ex.Message;
            StatusText = finalStatus;
            StudioLogService.Default.Error("SAM", finalStatus, ex);
            RequestNotice?.Invoke("SAM 智能標注", finalStatus);
        }
        finally
        {
            SamBusy = false;
            hub.Finish(outcome, string.IsNullOrWhiteSpace(finalStatus) ? StatusText : finalStatus);
            NotifySamUi();
        }
    }

    private ISamSession EnsureSamSession()
    {
        lock (_samGate)
        {
            if (_samSession is not null)
                return _samSession;
            _samSession = SamRuntime.CreateAnnotationSession();
            return _samSession;
        }
    }

    /// <summary>釋放 SAM 工作階段並結束 worker。切換專案或關閉主程式時呼叫，避免留下孤兒行程。</summary>
    public void ReleaseSam()
    {
        lock (_samGate)
        {
            if (_samSession is null)
                return;
            try { _samSession.Dispose(); }
            catch (Exception ex)
            {
                StudioLogService.Default.Warn("釋放 SAM 工作階段失敗：" + ex.Message);
            }

            _samSession = null;
        }

        SamRuntime.ShutdownWorkers();
    }

    private void ApplySam(bool subtract)
    {
        var result = _editor.ApplySamPreview(subtract);
        StatusText = result.Message;
        if (!result.Success)
            RequestNotice?.Invoke("SAM 智能標注", result.Message);
        else
            StudioLogService.Default.Info("SAM 草稿已寫入標注：" + result.Message);
        NotifySamUi();
        RequestRefresh?.Invoke();
    }

    private void DiscardSam()
    {
        _editor.DiscardSam();
        StatusText = "已捨棄 SAM 草稿，正式標注未變更。";
        StudioLogService.Default.Info("使用者捨棄 SAM 草稿。");
        NotifySamUi();
        RequestRefresh?.Invoke();
    }

    private void NotifySamUi()
    {
        OnPropertyChanged(nameof(HasSamPreview));
        OnPropertyChanged(nameof(CanUseSam));
        RequestRefresh?.Invoke();
    }
}
