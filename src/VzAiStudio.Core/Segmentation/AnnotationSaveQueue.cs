namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 分割標注背景存檔佇列。換圖時只排入工作、不在 UI 執行緒等硬碟；
/// 離開工作區或關閉程式前必須 Flush，確保未寫完的變更落到正確檔案。
/// </summary>
public sealed class AnnotationSaveQueue
{
    private readonly object _gate = new();
    private Task _tail = Task.CompletedTask;
    private Exception? _lastError;

    /// <summary>最近一次背景存檔失敗的例外；成功後清掉。</summary>
    public Exception? LastError
    {
        get { lock (_gate) return _lastError; }
    }

    /// <summary>是否還有尚未完成的存檔。</summary>
    public bool HasPending
    {
        get
        {
            lock (_gate)
                return !_tail.IsCompleted;
        }
    }

    /// <summary>把一次存檔排到背景。工作依序執行，避免同一份標注檔交錯寫入。</summary>
    public void Enqueue(Action write)
    {
        ArgumentNullException.ThrowIfNull(write);
        lock (_gate)
        {
            _tail = _tail.ContinueWith(
                _ =>
                {
                    try
                    {
                        write();
                        lock (_gate)
                            _lastError = null;
                    }
                    catch (Exception ex)
                    {
                        lock (_gate)
                            _lastError = ex;
                        throw;
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
        }
    }

    /// <summary>等到佇列清空。失敗時把例外往外拋，呼叫端不可假裝已保存。</summary>
    public void Flush()
    {
        Task pending;
        lock (_gate)
            pending = _tail;

        try
        {
            pending.GetAwaiter().GetResult();
        }
        catch (AggregateException ex) when (ex.InnerException is not null)
        {
            throw ex.InnerException;
        }
    }
}
