using System.Windows;

namespace VzAiStudio.App.ScreenKeyboard;

/// <summary>
/// 選擇性附加屬性：強制某個欄位使用數字或全鍵盤。
/// 未設定時由全域焦點監聽依繫結型別與欄位外觀自動判斷。
/// </summary>
public static class OnScreenKeyboardAssist
{
    /// <summary>此欄位不自動彈出螢幕鍵盤，仍保留原本的實體鍵盤輸入。</summary>
    public static readonly DependencyProperty SuppressAutoShowProperty = DependencyProperty.RegisterAttached(
        "SuppressAutoShow",
        typeof(bool),
        typeof(OnScreenKeyboardAssist),
        new PropertyMetadata(false));

    public static void SetSuppressAutoShow(DependencyObject element, bool value) =>
        element.SetValue(SuppressAutoShowProperty, value);

    public static bool GetSuppressAutoShow(DependencyObject element) =>
        (bool)element.GetValue(SuppressAutoShowProperty);

    public static readonly DependencyProperty KindProperty = DependencyProperty.RegisterAttached(
        "Kind",
        typeof(string),
        typeof(OnScreenKeyboardAssist),
        new PropertyMetadata(null));

    public static void SetKind(DependencyObject element, string? value) =>
        element.SetValue(KindProperty, value);

    public static string? GetKind(DependencyObject element) =>
        element.GetValue(KindProperty) as string;
}
