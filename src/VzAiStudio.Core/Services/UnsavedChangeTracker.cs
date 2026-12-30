namespace VzAiStudio.Core.Services;

/// <summary>
/// 記錄各項內容是否還有尚未寫入磁碟的變更，供關閉視窗、切換工程或回歡迎頁時判斷要不要詢問保存。
/// </summary>
public sealed class UnsavedChangeTracker
{
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _dirty = new(StringComparer.Ordinal);

    /// <summary>標記某項內容已變更但尚未保存。description 為給使用者看的繁中名稱。</summary>
    public void MarkDirty(string key, string description)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        lock (_gate)
            _dirty[key] = string.IsNullOrWhiteSpace(description) ? key : description;
    }

    /// <summary>標記某項內容已成功保存。</summary>
    public void MarkClean(string key)
    {
        lock (_gate)
            _dirty.Remove(key);
    }

    /// <summary>清除全部記錄，例如切換到另一個工程之後。</summary>
    public void Clear()
    {
        lock (_gate)
            _dirty.Clear();
    }

    /// <summary>是否所有內容都已保存。</summary>
    public bool IsClean
    {
        get { lock (_gate) return _dirty.Count == 0; }
    }

    /// <summary>尚未保存的項目名稱。</summary>
    public IReadOnlyList<string> DirtyDescriptions
    {
        get { lock (_gate) return _dirty.Values.ToList(); }
    }

    /// <summary>關閉前確認框的訊息。</summary>
    public string BuildCloseMessage()
    {
        var items = DirtyDescriptions;
        if (items.Count == 0)
            return "所有標註與設定都已自動儲存，確定要離開嗎？";
        return "下列內容尚未儲存：\n" + string.Join("、", items) + "\n\n要儲存後再離開嗎？";
    }
}

/// <summary>關閉確認框的選擇。</summary>
public enum CloseSaveChoice
{
    /// <summary>儲存並離開。</summary>
    SaveAndLeave,
    /// <summary>不儲存離開。</summary>
    LeaveWithoutSaving,
    /// <summary>取消，留在程式。</summary>
    Cancel
}
