using System.Windows;

namespace VzAiStudio.App.ScreenKeyboard;

/// <summary>
/// 選擇性附加屬性：強制某個欄位使用數字或全鍵盤。
/// 未設定時由全域焦點監聽依繫結型別與欄位外觀自動判斷。
/// </summary>
public static class OnScreenKeyboardAssist
{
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
