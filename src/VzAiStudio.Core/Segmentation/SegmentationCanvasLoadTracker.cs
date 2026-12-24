namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 追蹤分割畫布「目前實際載入的是哪一張影像、哪一個視圖」，並決定何時可以把畫布寫回磁碟。
/// 規則：
/// 1. 尚未載入真實畫布前（例如剛建構時的 1×1 佔位畫布）一律禁止寫回。
/// 2. 寫回目標永遠是畫布載入時記錄的影像／視圖，而不是畫面上剛切換過去的新影像。
/// 3. 處於保護狀態（尺寸不符或幾何改變且使用者選擇保留／僅檢視）時禁止寫回。
/// </summary>
public sealed class SegmentationCanvasLoadTracker
{
    /// <summary>是否已載入真實畫布。</summary>
    public bool IsLoaded { get; private set; }

    /// <summary>畫布所屬影像。</summary>
    public string? LoadedImageId { get; private set; }

    /// <summary>畫布所屬視圖。</summary>
    public string? LoadedViewId { get; private set; }

    /// <summary>是否禁止寫回（保護舊遮罩）。</summary>
    public bool WriteBlocked { get; private set; }

    /// <summary>開始載入新影像前呼叫：之後到成功載入為止都不允許寫回。</summary>
    public void BeginLoad()
    {
        IsLoaded = false;
        WriteBlocked = false;
    }

    /// <summary>畫布成功載入後呼叫，記錄其所屬影像與視圖。</summary>
    public void MarkLoaded(string imageId, string viewId, bool writeBlocked)
    {
        LoadedImageId = imageId;
        LoadedViewId = viewId;
        WriteBlocked = writeBlocked;
        IsLoaded = true;
    }

    /// <summary>目前是否允許寫回。</summary>
    public bool CanPersist => IsLoaded && !WriteBlocked && LoadedImageId is not null && LoadedViewId is not null;

    /// <summary>取得寫回目標；不允許寫回時回傳 null。</summary>
    public (string ImageId, string ViewId)? PersistTarget =>
        CanPersist ? (LoadedImageId!, LoadedViewId!) : null;
}
