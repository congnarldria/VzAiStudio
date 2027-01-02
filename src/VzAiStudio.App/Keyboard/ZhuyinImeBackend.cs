namespace VzAiStudio.App.ScreenKeyboard;

/// <summary>
/// 螢幕鍵盤會用到的系統輸入法操作。正式程式使用 Windows 內建微軟注音（<see cref="WindowsZhuyinImeBackend"/>）；
/// 自動測試改用不碰系統的假實作。原因：真的切換輸入法會改到整台電腦目前的鍵盤配置，
/// 並呼叫 IMM／TSF（可能需要跨行程等待輸入法服務），與其他同時執行的程式或測試互相干擾。
/// </summary>
internal interface IZhuyinImeBackend
{
    /// <summary>這台電腦是否可使用微軟注音。</summary>
    bool IsAvailable();

    /// <summary>把指定視窗切換到微軟注音並開啟中文輸入；失敗時回傳繁體中文原因。</summary>
    bool TryActivate(IntPtr hwnd, out string error);

    /// <summary>把指定視窗切回英文鍵盤配置。</summary>
    void ActivateEnglish(IntPtr hwnd);

    /// <summary>送出一個虛擬按鍵給目前焦點欄位（交由系統輸入法處理注音）。</summary>
    void SendVirtualKey(ushort virtualKey);
}

/// <summary>正式程式使用的 Windows 微軟注音實作。</summary>
internal sealed class WindowsZhuyinImeBackend : IZhuyinImeBackend
{
    public static readonly WindowsZhuyinImeBackend Instance = new();

    private WindowsZhuyinImeBackend()
    {
    }

    public bool IsAvailable() => WindowsBopomofoIme.IsAvailable();

    public bool TryActivate(IntPtr hwnd, out string error) => WindowsBopomofoIme.TryActivate(hwnd, out error);

    public void ActivateEnglish(IntPtr hwnd) => WindowsBopomofoIme.ActivateEnglish(hwnd);

    public void SendVirtualKey(ushort virtualKey) => WindowsBopomofoIme.SendVirtualKey(virtualKey);
}