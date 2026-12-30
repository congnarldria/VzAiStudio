using System.Collections.Concurrent;

namespace VzAiStudio.Core.Services;

/// <summary>
/// 進度記錄用的非同步寫檔佇列。回呼執行緒只入列，真正寫 studio.log 在背景執行緒進行。
/// </summary>
public sealed class StudioLogAsyncQueue
{
    public static StudioLogAsyncQueue Shared { get; } = new(() => StudioLogService.Default);

    private readonly ConcurrentQueue<(string Level, string Message)> _queue = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly Func<StudioLogService> _logFactory;
    private readonly object _gate = new();
    private Thread? _worker;
    private int _pending;

    public StudioLogAsyncQueue(Func<StudioLogService> logFactory)
    {
        _logFactory = logFactory ?? throw new ArgumentNullException(nameof(logFactory));
    }

    public int PendingCount => Volatile.Read(ref _pending);

    /// <summary>輕量入列。佇列過長時丟棄最舊的進度列，避免拖慢訓練。</summary>
    public void Enqueue(string level, string message)
    {
        _queue.Enqueue((string.IsNullOrWhiteSpace(level) ? "資訊" : level, message ?? ""));
        Interlocked.Increment(ref _pending);
        EnsureWorker();
        _signal.Set();

        // 極端爆量時丟掉最舊列，訓練回呼不可被記錄拖住。
        while (_queue.Count > 4000 && _queue.TryDequeue(out _))
            Interlocked.Decrement(ref _pending);
    }

    /// <summary>等到佇列清空或逾時。測試與作業結束時使用。</summary>
    public bool Flush(TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (Volatile.Read(ref _pending) > 0 && DateTime.UtcNow < until)
            Thread.Sleep(10);
        return Volatile.Read(ref _pending) <= 0;
    }

    private void EnsureWorker()
    {
        if (_worker is not null)
            return;
        lock (_gate)
        {
            if (_worker is not null)
                return;
            _worker = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = "VzAiStudio.StudioLogAsyncQueue"
            };
            _worker.Start();
        }
    }

    private void WorkerLoop()
    {
        while (true)
        {
            _signal.WaitOne(250);
            while (_queue.TryDequeue(out var item))
            {
                try
                {
                    _logFactory().Write(item.Level, item.Message);
                }
                catch
                {
                    // 寫檔失敗不可影響背景執行緒。
                }
                finally
                {
                    Interlocked.Decrement(ref _pending);
                }
            }
        }
    }
}
