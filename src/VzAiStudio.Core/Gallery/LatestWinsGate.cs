namespace VzAiStudio.Core.Gallery;

/// <summary>
/// 連續切換時只保留最後一次載入。舊工作即使做完也不可覆寫畫面。
/// </summary>
public sealed class LatestWinsGate
{
    private readonly object _gate = new();
    private int _generation;
    private CancellationTokenSource? _cts;

    public int CurrentGeneration
    {
        get { lock (_gate) return _generation; }
    }

    /// <summary>取消上一次工作並發出新的世代編號與權杖。</summary>
    public (int Generation, CancellationToken Token) Begin()
    {
        lock (_gate)
        {
            try { _cts?.Cancel(); } catch { /* 舊工作取消失敗不影響新工作 */ }
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            _generation++;
            return (_generation, _cts.Token);
        }
    }

    public bool IsCurrent(int generation)
    {
        lock (_gate)
            return generation == _generation;
    }

    public void Cancel()
    {
        lock (_gate)
        {
            try { _cts?.Cancel(); } catch { }
        }
    }
}
