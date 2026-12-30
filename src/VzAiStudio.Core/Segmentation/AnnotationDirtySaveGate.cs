namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 分割標注換圖存檔閘門：只有標註真的改過（dirty）才允許寫檔。
/// 換圖前若仍 dirty，呼叫端必須先把快照存到「畫布當初載入的影像與視圖」。
/// </summary>
public sealed class AnnotationDirtySaveGate
{
    private readonly object _gate = new();
    private bool _dirty;
    private int _writeCount;
    private int _skippedCleanCount;

    /// <summary>目前畫布是否有尚未寫入的標註變更。</summary>
    public bool IsDirty
    {
        get { lock (_gate) return _dirty; }
    }

    /// <summary>實際寫入磁碟的次數。測試用來確認未修改影像換圖時為 0。</summary>
    public int WriteCount
    {
        get { lock (_gate) return _writeCount; }
    }

    /// <summary>因為乾淨而略過存檔的次數。</summary>
    public int SkippedCleanCount
    {
        get { lock (_gate) return _skippedCleanCount; }
    }

    /// <summary>畫布被編輯後標成 dirty。</summary>
    public void MarkDirty()
    {
        lock (_gate)
            _dirty = true;
    }

    /// <summary>載入完成或成功存檔後標成乾淨。</summary>
    public void MarkClean()
    {
        lock (_gate)
            _dirty = false;
    }

    /// <summary>
    /// 換圖或離開前詢問是否需要存檔。
    /// 乾淨時回傳 false 並累計略過次數；dirty 時回傳 true，呼叫端必須立刻快照並排入存檔。
    /// </summary>
    public bool ShouldSave()
    {
        lock (_gate)
        {
            if (!_dirty)
            {
                _skippedCleanCount++;
                return false;
            }

            return true;
        }
    }

    /// <summary>背景或同步存檔成功後呼叫。寫入次數加一，並清掉 dirty。</summary>
    public void RecordSuccessfulWrite()
    {
        lock (_gate)
        {
            _writeCount++;
            _dirty = false;
        }
    }

    /// <summary>存檔失敗時維持 dirty，避免變更被當成已保存。</summary>
    public void RecordFailedWrite()
    {
        lock (_gate)
            _dirty = true;
    }
}
