namespace VzAiStudio.Core.ExternalData;

/// <summary>
/// 正式匯出時對「沒有授權紀錄的外部權重」的行程內政策。
/// 預設不允許；使用者必須在偏好設定裡明確開啟，並留下開啟時間。
/// </summary>
public static class LicenseExportPolicy
{
    private static readonly object Gate = new();
    private static bool _allowUnrecorded;
    private static DateTimeOffset? _enabledUtc;
    private static string _enabledNote = "";

    /// <summary>是否允許把未記錄授權的外部權重用於正式匯出。預設 false。</summary>
    public static bool AllowUnrecordedWeightsForRelease
    {
        get { lock (Gate) return _allowUnrecorded; }
    }

    /// <summary>使用者開啟此選項的時間；未開啟時為 null。</summary>
    public static DateTimeOffset? EnabledUtc
    {
        get { lock (Gate) return _enabledUtc; }
    }

    /// <summary>開啟時寫入的說明，供日誌與 manifest 記錄。</summary>
    public static string EnabledNote
    {
        get { lock (Gate) return _enabledNote; }
    }

    /// <summary>由偏好設定載入或儲存時套用。關閉時清掉開啟紀錄。</summary>
    public static void Apply(bool allow, DateTimeOffset? enabledUtc, string? note)
    {
        lock (Gate)
        {
            _allowUnrecorded = allow;
            if (allow)
            {
                _enabledUtc = enabledUtc ?? DateTimeOffset.UtcNow;
                _enabledNote = string.IsNullOrWhiteSpace(note)
                    ? "使用者在偏好設定明確允許未記錄授權的外部權重用於正式匯出。"
                    : note.Trim();
            }
            else
            {
                _enabledUtc = null;
                _enabledNote = "";
            }
        }
    }

    /// <summary>測試結束後還原預設，避免污染其他案例。</summary>
    public static void ResetForTests() => Apply(false, null, null);
}
