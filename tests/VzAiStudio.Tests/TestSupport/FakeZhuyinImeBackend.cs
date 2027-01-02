using VzAiStudio.App.ScreenKeyboard;

namespace VzAiStudio.Tests.TestSupport;

/// <summary>
/// 測試用的假輸入法：只記錄呼叫，不切換系統鍵盤配置、不呼叫 IMM／TSF、不送出真實按鍵。
/// 讓螢幕鍵盤 WPF 測試不受其他程式或同時執行的測試影響，也不會改到使用者電腦的輸入法。
/// </summary>
internal sealed class FakeZhuyinImeBackend : IZhuyinImeBackend
{
    public bool Available { get; init; } = true;
    public int ActivateChineseCalls { get; private set; }
    public int ActivateEnglishCalls { get; private set; }
    public List<ushort> SentKeys { get; } = new();

    public bool IsAvailable() => Available;

    public bool TryActivate(IntPtr hwnd, out string error)
    {
        ActivateChineseCalls++;
        error = Available ? "" : WindowsBopomofoIme.MissingImeMessage;
        return Available;
    }

    public void ActivateEnglish(IntPtr hwnd) => ActivateEnglishCalls++;

    public void SendVirtualKey(ushort virtualKey) => SentKeys.Add(virtualKey);
}