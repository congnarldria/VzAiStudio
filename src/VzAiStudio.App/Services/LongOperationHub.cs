using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.App.Services;

/// <summary>
/// 長時間作業（訓練、推理、評估、匯出、自動標註、綜合判定批次）的共用進度中樞。
/// 全程式同一時間只允許一個長時間作業執行；負責 CancellationToken、真實進度、已用／預估剩餘時間與 studio.log 紀錄。
/// 進度只依實際完成量計算，不用計時器假裝前進；計時器只用來更新「已用時間」文字。
/// </summary>
public sealed class LongOperationHub : INotifyPropertyChanged
{
    /// <summary>全程式共用的進度中樞。</summary>
    public static LongOperationHub Shared { get; } = new();

    private readonly object _gate = new();
    private readonly Stopwatch _clock = new();
    private CancellationTokenSource? _cts;
    private TaskCompletionSource? _done;
    private SynchronizationContext? _ui;
    private System.Threading.Timer? _elapsedTimer;
    private long _lastPostTicks;
    private int _lastMilestone = -1;
    private string _operationName = "";
    private string _statusText = "目前沒有執行中的長時間作業。";
    private string _percentText = "";
    private string _countText = "";
    private string _elapsedText = "";
    private string _remainingText = "";
    private double _percent;
    private double _completed;
    private double _total;
    private bool _indeterminate;
    private bool _isRunning;
    private bool _isVisible;
    private bool _stopRequested;
    private bool _canStop;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>作業結束（完成、停止或失敗）後觸發，供延後的切換工程／關閉視窗接續。</summary>
    public event Action? OperationFinished;

    public LongOperationHub()
    {
        StopCommand = new HubCommand(RequestStop, () => CanStop);
    }

    public ICommand StopCommand { get; }

    public bool IsRunning { get => _isRunning; private set => Set(ref _isRunning, value); }
    public bool IsVisible { get => _isVisible; private set => Set(ref _isVisible, value); }
    public bool StopRequested { get => _stopRequested; private set => Set(ref _stopRequested, value); }
    public bool CanStop { get => _canStop; private set { if (Set(ref _canStop, value)) CommandManager.InvalidateRequerySuggested(); } }
    public bool IsIndeterminate { get => _indeterminate; private set => Set(ref _indeterminate, value); }
    public double Percent { get => _percent; private set => Set(ref _percent, value); }
    public string OperationName { get => _operationName; private set => Set(ref _operationName, value); }
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public string PercentText { get => _percentText; private set => Set(ref _percentText, value); }
    public string CountText { get => _countText; private set => Set(ref _countText, value); }
    public string ElapsedText { get => _elapsedText; private set => Set(ref _elapsedText, value); }
    public string RemainingText { get => _remainingText; private set => Set(ref _remainingText, value); }

    /// <summary>嘗試開始一個長時間作業。已有作業執行中時回傳 false（重複啟動防護），並寫入日誌。</summary>
    public bool TryBegin(string operationName, string initialStatus, out CancellationToken token)
    {
        lock (_gate)
        {
            if (_cts is not null)
            {
                token = CancellationToken.None;
                StudioLogService.Default.Write("警告", $"拒絕重複啟動「{operationName}」：目前「{_operationName}」仍在執行中。");
                return false;
            }

            _cts = new CancellationTokenSource();
            _done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            token = _cts.Token;
            _ui = SynchronizationContext.Current;
            _operationName = operationName;
            _completed = 0;
            _total = 0;
            _lastPostTicks = 0;
            _lastMilestone = -1;
            _clock.Restart();
        }

        StudioLogService.Default.Info($"長時間作業開始：{operationName}。{initialStatus}");
        if (IsInferenceOperation(operationName))
        {
            string deviceText = "CPU";
            try
            {
                var probe = new NativeSegmentationBridge().Probe();
                var device = HardwareRuntime.ResolveInfer(ComputeDeviceMode.Auto, probe.CudaAvailable, requestedFp16: false);
                deviceText = NativeProgressLogFormatter.DeviceText(device);
                NativeProgressLog.BeginInference(operationName, "", operationName, deviceText);
                if (NativeProgressLogFormatter.IsCpuFallback(device) && !string.IsNullOrWhiteSpace(device.Message))
                    NativeProgressLog.Write("警告", operationName + "：回退 CPU：" + device.Message + "。");
            }
            catch
            {
                NativeProgressLog.BeginInference(operationName, "", operationName, deviceText);
            }
        }
        Post(() =>
        {
            OperationName = operationName;
            IsRunning = true;
            IsVisible = true;
            StopRequested = false;
            CanStop = true;
            IsIndeterminate = true;
            Percent = 0;
            PercentText = "—";
            CountText = "";
            StatusText = initialStatus;
            ElapsedText = "已用 " + FormatDuration(TimeSpan.Zero);
            RemainingText = "預估剩餘：估算中…";
            StartElapsedTimer();
        }, force: true);
        return true;
    }

    /// <summary>
    /// 回報真實進度。completed／total 為實際完成量與總量；total ≤ 0 表示無法得知總量，改用不定進度並如實標示。
    /// 背景執行緒呼叫時會節流（約每 100 ms 一次），里程碑變化或完成時仍會更新。
    /// </summary>
    public void Report(string statusText, double completed, double total, string countText = "", bool force = false)
    {
        bool active;
        lock (_gate) active = _cts is not null;
        if (!active)
            return;

        bool milestone;
        lock (_gate)
        {
            _completed = Math.Max(0, completed);
            _total = total;
            int m = total > 0 ? (int)Math.Floor(Math.Clamp(completed / total, 0, 1) * 10) : -1;
            milestone = m != _lastMilestone;
            _lastMilestone = m;
        }

        if (milestone)
            StudioLogService.Default.Info($"長時間作業進度：{_operationName}｜{statusText}｜{countText}");

        if (IsInferenceOperation(_operationName) && total > 0)
            NativeProgressLog.ReportInference((int)Math.Max(0, completed), (int)Math.Max(1, total), statusText);

        bool indeterminate = total <= 0;
        double pct = indeterminate ? 0 : Math.Clamp(completed / total * 100.0, 0, 100);
        var elapsed = _clock.Elapsed;
        string remaining = BuildRemainingText(completed, total, elapsed, indeterminate);
        bool done = total > 0 && completed >= total;
        Post(() =>
        {
            if (!IsRunning)
                return;
            StatusText = StopRequested ? "正在停止…等待目前這一步安全結束。" : statusText;
            IsIndeterminate = indeterminate;
            Percent = pct;
            PercentText = indeterminate ? "總量未知" : $"{pct:0.#}%";
            CountText = countText;
            ElapsedText = "已用 " + FormatDuration(elapsed);
            RemainingText = remaining;
        }, force || milestone || done);
    }

    /// <summary>使用者按下「停止」。只設定取消旗標，實際停止由作業在安全邊界自行結束。</summary>
    public void RequestStop()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _cts;
            if (cts is null || cts.IsCancellationRequested)
                return;
        }

        try { cts.Cancel(); } catch (ObjectDisposedException) { return; }
        StudioLogService.Default.Info($"長時間作業收到停止要求：{_operationName}（已用 {FormatDuration(_clock.Elapsed)}）。");
        NativeProgressLog.Write("警告", _operationName + "：收到停止要求。");
        Post(() =>
        {
            StopRequested = true;
            CanStop = false;
            StatusText = "正在停止「" + _operationName + "」…等待目前這一步安全結束。";
        }, force: true);
    }

    /// <summary>作業結束。outcome 例如「完成」「已停止」「失敗」；finalStatus 為繁中結果說明。</summary>
    public void Finish(string outcome, string finalStatus)
    {
        TaskCompletionSource? done;
        CancellationTokenSource? cts;
        TimeSpan elapsed;
        string name;
        lock (_gate)
        {
            if (_cts is null)
                return;
            cts = _cts;
            done = _done;
            name = _operationName;
            _cts = null;
            _done = null;
            _clock.Stop();
            elapsed = _clock.Elapsed;
        }

        StudioLogService.Default.Info($"長時間作業結束：{name}｜{outcome}｜耗時 {FormatDuration(elapsed)}｜{finalStatus}");
        if (IsInferenceOperation(name))
            NativeProgressLog.EndInference(outcome, string.IsNullOrWhiteSpace(finalStatus) ? outcome : finalStatus);
        Post(() =>
        {
            StopElapsedTimer();
            IsRunning = false;
            CanStop = false;
            StopRequested = false;
            IsIndeterminate = false;
            if (outcome == "完成")
            {
                Percent = 100;
                PercentText = "100%";
            }
            StatusText = finalStatus;
            ElapsedText = "已用 " + FormatDuration(elapsed);
            RemainingText = outcome == "完成" ? "預估剩餘 0 秒" : "";
            // 作業結束（完成、停止或失敗）後回到就緒：隱藏共用進度區塊，結果文字留在各工作區的狀態列。
            IsVisible = false;
        }, force: true);

        cts.Dispose();
        done?.TrySetResult();
        try { OperationFinished?.Invoke(); } catch { /* 接續動作失敗不影響作業結束 */ }
    }

    /// <summary>是否有作業尚未結束（同步判斷，不受 UI 投遞延遲影響）。</summary>
    public bool HasActiveOperation { get { lock (_gate) return _cts is not null; } }

    /// <summary>等待目前作業結束（用於切換工程或關閉視窗前的安全等待）。</summary>
    public Task WaitForIdleAsync()
    {
        lock (_gate)
            return _done?.Task ?? Task.CompletedTask;
    }

    /// <summary>依實際完成量估算剩餘時間；資料不足時如實顯示「估算中…」。</summary>
    public static string BuildRemainingText(double completed, double total, TimeSpan elapsed, bool indeterminate)
    {
        if (indeterminate || total <= 0)
            return "預估剩餘：無法估算（總量未知）";
        if (completed <= 0 || elapsed.TotalSeconds < 0.5)
            return "預估剩餘：估算中…";
        if (completed >= total)
            return "預估剩餘 0 秒";
        double seconds = elapsed.TotalSeconds / completed * (total - completed);
        if (double.IsNaN(seconds) || double.IsInfinity(seconds))
            return "預估剩餘：估算中…";
        return "預估剩餘約 " + FormatDuration(TimeSpan.FromSeconds(seconds));
    }

    /// <summary>把時間長度轉成繁中文字，例如「45 秒」「2 分 30 秒」「1 小時 3 分」。</summary>
    public static string FormatDuration(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (t.TotalSeconds < 60)
            return $"{Math.Round(t.TotalSeconds):0} 秒";
        if (t.TotalMinutes < 60)
            return $"{(int)t.TotalMinutes} 分 {t.Seconds} 秒";
        return $"{(int)t.TotalHours} 小時 {t.Minutes} 分";
    }

    private void StartElapsedTimer()
    {
        _elapsedTimer?.Dispose();
        // 只更新「已用時間」文字，不會推進進度條。
        _elapsedTimer = new System.Threading.Timer(_ =>
        {
            if (!IsRunning) return;
            var e = _clock.Elapsed;
            Post(() => { if (IsRunning) ElapsedText = "已用 " + FormatDuration(e); }, force: true);
        }, null, 1000, 1000);
    }

    private void StopElapsedTimer()
    {
        _elapsedTimer?.Dispose();
        _elapsedTimer = null;
    }

    private void Post(Action action, bool force)
    {
        var ctx = _ui;
        if (ctx is null || ReferenceEquals(SynchronizationContext.Current, ctx))
        {
            action();
            return;
        }

        long now = Environment.TickCount64;
        if (!force)
        {
            long last = Interlocked.Read(ref _lastPostTicks);
            if (now - last < 100)
                return;
        }
        Interlocked.Exchange(ref _lastPostTicks, now);
        // 非同步投遞，背景執行緒不會被 UI 阻塞。
        ctx.Post(_ => action(), null);
    }

    private static bool IsInferenceOperation(string operationName) =>
        !string.IsNullOrWhiteSpace(operationName) &&
        (operationName.Contains("推論", StringComparison.Ordinal) ||
         operationName.Contains("推理", StringComparison.Ordinal));

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    private sealed class HubCommand : ICommand
    {
        private readonly Action _execute;
        private readonly Func<bool> _can;
        public HubCommand(Action execute, Func<bool> can) { _execute = execute; _can = can; }
        public event EventHandler? CanExecuteChanged
        {
            add => CommandManager.RequerySuggested += value;
            remove => CommandManager.RequerySuggested -= value;
        }
        public bool CanExecute(object? parameter) => _can();
        public void Execute(object? parameter) => _execute();
    }
}
