namespace VzAiStudio.Core.Services;

/// <summary>
/// 標注自動儲存協調器。
/// 每次編輯呼叫 <see cref="NotifyChanged"/> 後，等待一段去抖動時間；期間若又有編輯，就重新計時，
/// 因此連續筆劃只會合併成一次寫入。寫入在背景執行，同一個鍵（同一張影像／視圖）的寫入會排隊，不會並發。
/// 呼叫端在 UI 執行緒先準備好要寫的快照，再交給這裡排程。
/// </summary>
public sealed class DebouncedSaveCoordinator : IDisposable
{
    private readonly TimeSpan _delay;
    private readonly object _gate = new();
    private readonly Dictionary<string, PendingSave> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SemaphoreSlim> _keyLocks = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _running = new();
    private bool _disposed;

    public DebouncedSaveCoordinator(TimeSpan delay)
    {
        if (delay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(delay));
        _delay = delay;
    }

    /// <summary>實際執行過的寫入次數（測試與狀態顯示用）。</summary>
    public int CompletedWrites { get; private set; }

    /// <summary>寫入成功時觸發（背景執行緒）。參數為鍵。</summary>
    public event Action<string>? Saved;

    /// <summary>寫入失敗時觸發（背景執行緒）。參數為鍵與完整例外。</summary>
    public event Action<string, Exception>? Failed;

    /// <summary>是否還有尚未寫入或正在寫入的內容。</summary>
    public bool HasPending
    {
        get
        {
            lock (_gate)
                return _pending.Count > 0 || _running.Count > 0;
        }
    }

    /// <summary>指定鍵是否還有尚未寫入或正在寫入的內容。</summary>
    public bool IsPending(string key)
    {
        lock (_gate)
        {
            if (_pending.ContainsKey(key))
                return true;
            return _runningKeys.Contains(key);
        }
    }

    private readonly List<string> _runningKeys = new();

    /// <summary>
    /// 記錄一次編輯。<paramref name="write"/> 會在背景執行，應只寫入呼叫時已準備好的快照。
    /// 同一個鍵在去抖動期間再次編輯時，以最新的 write 取代舊的。
    /// </summary>
    public void NotifyChanged(string key, Func<Task> write)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(write);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_pending.TryGetValue(key, out var existing))
            {
                existing.Write = write;
                existing.Version++;
                existing.TimerCts.Cancel();
                existing.TimerCts.Dispose();
                existing.TimerCts = new CancellationTokenSource();
            }
            else
            {
                existing = new PendingSave { Write = write, Version = 1 };
                _pending[key] = existing;
            }

            var cts = existing.TimerCts;
            var version = existing.Version;
            _ = RunAfterDelayAsync(key, version, cts.Token);
        }
    }

    private async Task RunAfterDelayAsync(string key, int version, CancellationToken token)
    {
        try
        {
            await Task.Delay(_delay, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        Func<Task>? write = null;
        lock (_gate)
        {
            if (_pending.TryGetValue(key, out var pending) && pending.Version == version)
            {
                write = pending.Write;
                _pending.Remove(key);
            }
        }

        if (write is not null)
            await ExecuteQueuedAsync(key, write).ConfigureAwait(false);
    }

    /// <summary>
    /// 立刻寫出所有等待中的內容，並等待進行中的寫入結束。切換影像、離開或關閉前作為最後保險。
    /// 回傳是否全部成功。
    /// </summary>
    public async Task<bool> FlushAsync()
    {
        List<(string Key, Func<Task> Write)> due = new();
        lock (_gate)
        {
            foreach (var pair in _pending)
            {
                pair.Value.TimerCts.Cancel();
                due.Add((pair.Key, pair.Value.Write));
            }
            _pending.Clear();
        }

        foreach (var item in due)
            await ExecuteQueuedAsync(item.Key, item.Write).ConfigureAwait(false);

        Task[] running;
        lock (_gate)
            running = _running.ToArray();
        await Task.WhenAll(running).ConfigureAwait(false);
        return !_lastFlushFailed;
    }

    private bool _lastFlushFailed;

    private async Task ExecuteQueuedAsync(string key, Func<Task> write)
    {
        SemaphoreSlim keyLock;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (!_keyLocks.TryGetValue(key, out keyLock!))
            {
                keyLock = new SemaphoreSlim(1, 1);
                _keyLocks[key] = keyLock;
            }
            _running.Add(done.Task);
            _runningKeys.Add(key);
        }

        try
        {
            await keyLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await Task.Run(write).ConfigureAwait(false);
                lock (_gate)
                {
                    CompletedWrites++;
                    _lastFlushFailed = false;
                }
                Saved?.Invoke(key);
            }
            finally
            {
                keyLock.Release();
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
                _lastFlushFailed = true;
            Failed?.Invoke(key, ex);
        }
        finally
        {
            lock (_gate)
            {
                _running.Remove(done.Task);
                _runningKeys.Remove(key);
            }
            done.TrySetResult();
        }
    }

    /// <summary>
    /// 丟棄尚未開始寫入的去抖動內容（使用者選擇「不儲存離開」時）。
    /// 已經開始的寫入不會中斷，避免留下寫到一半的檔案。
    /// </summary>
    public void DiscardPending()
    {
        lock (_gate)
        {
            foreach (var pending in _pending.Values)
            {
                pending.TimerCts.Cancel();
                pending.TimerCts.Dispose();
            }
            _pending.Clear();
        }
    }

    /// <summary>取消尚未開始的去抖動計時。已排入的寫入不會被取消。</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var pending in _pending.Values)
                pending.TimerCts.Cancel();
            _pending.Clear();
        }
    }

    private sealed class PendingSave
    {
        public Func<Task> Write { get; set; } = () => Task.CompletedTask;
        public int Version { get; set; }
        public CancellationTokenSource TimerCts { get; set; } = new();
    }
}
