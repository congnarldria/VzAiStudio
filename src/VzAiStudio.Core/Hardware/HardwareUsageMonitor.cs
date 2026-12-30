namespace VzAiStudio.Core.Hardware;

/// <summary>
/// 每 1 秒在背景取樣 RAM／VRAM，並在訓練或推論結束時把峰值寫入日誌。
/// 取樣在執行緒集區進行，不佔用 UI。
/// </summary>
public sealed class HardwareUsageMonitor : IDisposable
{
    public static HardwareUsageMonitor Shared { get; } = new();

    private readonly ProcessHardwareSampler _sampler = new();
    private readonly object _gate = new();
    private readonly TimeSpan _interval = TimeSpan.FromSeconds(1);
    private readonly TimeSpan _inferIdle = TimeSpan.FromMilliseconds(1500);

    private Timer? _timer;
    private Timer? _inferIdleTimer;
    private bool _started;
    private bool _disposed;
    private HardwareUsageSnapshot _latest = new();
    private long? _peakRamPrivateBytes;
    private long? _peakRamWorkingSetBytes;
    private long? _peakVramProcessBytes;
    private VramReadState _lastVramState = VramReadState.CpuMode;
    private string? _lastVramError;

    private int _trainDepth;
    private string _trainJobName = "訓練";
    private long? _jobPeakRamPrivateBytes;
    private long? _jobPeakRamWorkingSetBytes;
    private long? _jobPeakVramProcessBytes;
    private VramReadState _jobVramState = VramReadState.CpuMode;
    private string? _jobVramError;

    private bool _inferActive;
    private int _inferInFlight;
    private long? _inferPeakRamPrivateBytes;
    private long? _inferPeakRamWorkingSetBytes;
    private long? _inferPeakVramProcessBytes;
    private VramReadState _inferVramState = VramReadState.CpuMode;
    private string? _inferVramError;

    public event Action<HardwareUsageSnapshot>? Sampled;

    /// <summary>寫入 studio.log 的回呼。未設定時只保留峰值，不寫檔。</summary>
    public Action<string>? LogSink { get; set; }

    public HardwareUsageSnapshot Latest
    {
        get { lock (_gate) return _latest; }
    }

    public long? PeakRamPrivateBytes
    {
        get { lock (_gate) return _peakRamPrivateBytes; }
    }

    public long? PeakRamWorkingSetBytes
    {
        get { lock (_gate) return _peakRamWorkingSetBytes; }
    }

    public long? PeakVramProcessBytes
    {
        get { lock (_gate) return _peakVramProcessBytes; }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _started)
                return;
            _started = true;
            _timer = new Timer(_ => SafeSampleAndNotify(), null, TimeSpan.Zero, _interval);
        }
    }

    public void Stop()
    {
        Timer? timer;
        Timer? inferTimer;
        lock (_gate)
        {
            _started = false;
            timer = _timer;
            inferTimer = _inferIdleTimer;
            _timer = null;
            _inferIdleTimer = null;
        }

        timer?.Dispose();
        inferTimer?.Dispose();
    }

    public HardwareUsageSnapshot SampleNow()
    {
        var sample = _sampler.Sample();
        ApplySample(sample);
        return sample;
    }

    public IDisposable BeginTrainJob(string jobName)
    {
        SampleNow();
        lock (_gate)
        {
            if (_trainDepth == 0)
            {
                _trainJobName = string.IsNullOrWhiteSpace(jobName) ? "訓練" : jobName;
                _jobPeakRamPrivateBytes = _latest.RamPrivateBytes;
                _jobPeakRamWorkingSetBytes = _latest.RamWorkingSetBytes;
                _jobPeakVramProcessBytes = _latest.VramState == VramReadState.Available ? _latest.VramProcessBytes : null;
                _jobVramState = _latest.VramState;
                _jobVramError = _latest.VramError;
            }

            _trainDepth++;
        }

        return new TrainJobScope(this);
    }

    public void NoteInferenceStarting()
    {
        SampleNow();
        lock (_gate)
        {
            if (!_inferActive)
            {
                _inferActive = true;
                _inferPeakRamPrivateBytes = _latest.RamPrivateBytes;
                _inferPeakRamWorkingSetBytes = _latest.RamWorkingSetBytes;
                _inferPeakVramProcessBytes = _latest.VramState == VramReadState.Available ? _latest.VramProcessBytes : null;
                _inferVramState = _latest.VramState;
                _inferVramError = _latest.VramError;
            }

            _inferInFlight++;
            _inferIdleTimer?.Dispose();
            _inferIdleTimer = null;
        }
    }

    public void NoteInferenceFinished()
    {
        SampleNow();
        lock (_gate)
        {
            if (_inferInFlight > 0)
                _inferInFlight--;
            if (_inferInFlight == 0 && _inferActive)
            {
                _inferIdleTimer?.Dispose();
                _inferIdleTimer = new Timer(_ => FinishInferenceJobIfIdle(), null, _inferIdle, Timeout.InfiniteTimeSpan);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        Stop();
    }

    private void EndTrainJob()
    {
        SampleNow();
        string? line = null;
        lock (_gate)
        {
            if (_trainDepth > 0)
                _trainDepth--;
            if (_trainDepth == 0)
            {
                line = HardwareUsageFormatter.FormatJobLog(
                    _trainJobName,
                    _jobPeakRamPrivateBytes,
                    _jobPeakVramProcessBytes,
                    _jobVramState,
                    _jobVramError);
            }
        }

        WriteLog(line);
    }

    private void FinishInferenceJobIfIdle()
    {
        SampleNow();
        string? line = null;
        lock (_gate)
        {
            if (_inferInFlight > 0 || !_inferActive)
                return;
            _inferActive = false;
            line = HardwareUsageFormatter.FormatJobLog(
                "推論",
                _inferPeakRamPrivateBytes,
                _inferPeakVramProcessBytes,
                _inferVramState,
                _inferVramError);
            _inferIdleTimer?.Dispose();
            _inferIdleTimer = null;
        }

        WriteLog(line);
    }

    private void SafeSampleAndNotify()
    {
        try
        {
            var sample = SampleNow();
            Sampled?.Invoke(sample);
        }
        catch
        {
            // 取樣失敗不可讓背景計時器中斷。
        }
    }

    private void ApplySample(HardwareUsageSnapshot sample)
    {
        lock (_gate)
        {
            _latest = sample;
            _lastVramState = sample.VramState;
            _lastVramError = sample.VramError;
            if (sample.RamPrivateBytes is long ram)
                _peakRamPrivateBytes = _peakRamPrivateBytes is long p ? Math.Max(p, ram) : ram;
            if (sample.RamWorkingSetBytes is long ws)
                _peakRamWorkingSetBytes = _peakRamWorkingSetBytes is long p ? Math.Max(p, ws) : ws;
            if (sample.VramState == VramReadState.Available && sample.VramProcessBytes is long vram)
                _peakVramProcessBytes = _peakVramProcessBytes is long p ? Math.Max(p, vram) : vram;

            if (_trainDepth > 0)
            {
                if (sample.RamPrivateBytes is long jobRam)
                    _jobPeakRamPrivateBytes = _jobPeakRamPrivateBytes is long p ? Math.Max(p, jobRam) : jobRam;
                if (sample.RamWorkingSetBytes is long jobWs)
                    _jobPeakRamWorkingSetBytes = _jobPeakRamWorkingSetBytes is long p ? Math.Max(p, jobWs) : jobWs;
                if (sample.VramState == VramReadState.Available && sample.VramProcessBytes is long jobVram)
                    _jobPeakVramProcessBytes = _jobPeakVramProcessBytes is long p ? Math.Max(p, jobVram) : jobVram;
                _jobVramState = sample.VramState;
                _jobVramError = sample.VramError;
            }

            if (_inferActive)
            {
                if (sample.RamPrivateBytes is long infRam)
                    _inferPeakRamPrivateBytes = _inferPeakRamPrivateBytes is long p ? Math.Max(p, infRam) : infRam;
                if (sample.RamWorkingSetBytes is long infWs)
                    _inferPeakRamWorkingSetBytes = _inferPeakRamWorkingSetBytes is long p ? Math.Max(p, infWs) : infWs;
                if (sample.VramState == VramReadState.Available && sample.VramProcessBytes is long infVram)
                    _inferPeakVramProcessBytes = _inferPeakVramProcessBytes is long p ? Math.Max(p, infVram) : infVram;
                _inferVramState = sample.VramState;
                _inferVramError = sample.VramError;
            }
        }
    }

    private void WriteLog(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        try { LogSink?.Invoke(line); }
        catch { /* 日誌失敗不影響訓練或推論 */ }
    }

    private sealed class TrainJobScope : IDisposable
    {
        private HardwareUsageMonitor? _owner;

        public TrainJobScope(HardwareUsageMonitor owner) => _owner = owner;

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.EndTrainJob();
        }
    }
}
