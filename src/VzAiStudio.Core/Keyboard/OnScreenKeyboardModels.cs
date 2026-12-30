namespace VzAiStudio.Core.Keyboard;

/// <summary>螢幕鍵盤種類：數字欄用數字鍵盤，其餘文字欄用全鍵盤。</summary>
public enum OnScreenKeyboardKind
{
    Numeric,
    Full
}

/// <summary>全鍵盤目前的輸入模式。</summary>
public enum OnScreenKeyboardInputMode
{
    English,
    ChineseZhuyin,
    Symbols
}

/// <summary>偏好設定裡的預設中／英模式。</summary>
public static class OnScreenKeyboardLanguages
{
    public const string Chinese = "中文";
    public const string English = "英文";

    public static string Normalize(string? value)
    {
        if (string.Equals(value, English, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "en", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "english", StringComparison.OrdinalIgnoreCase))
        {
            return English;
        }

        return Chinese;
    }

    public static OnScreenKeyboardInputMode ToInputMode(string? language) =>
        Normalize(language) == English
            ? OnScreenKeyboardInputMode.English
            : OnScreenKeyboardInputMode.ChineseZhuyin;
}

/// <summary>描述目前焦點元件，供彈出／收起邏輯判斷，不依賴 WPF。</summary>
public sealed class OnScreenKeyboardFocusSnapshot
{
    /// <summary>是否為可輸入的文字／數字欄（TextBox、可編輯 ComboBox、PasswordBox）。</summary>
    public bool IsTextInput { get; init; }

    /// <summary>欄位是否唯讀或停用。</summary>
    public bool IsReadOnlyOrDisabled { get; init; }

    /// <summary>焦點是否仍在螢幕鍵盤本身（拖曳或按鍵）。鍵盤不搶焦點時通常為 false。</summary>
    public bool IsOnScreenKeyboard { get; init; }

    /// <summary>是否為標註畫布或其他非輸入元件。</summary>
    public bool IsNonInputSurface { get; init; }

    public bool IsComboBox { get; init; }
    public bool ComboBoxIsEditable { get; init; }
    public bool ComboBoxIsReadOnly { get; init; }
    public bool SuppressAutoShow { get; init; }
}

/// <summary>欄位分類用的中繼資料，讓單元測試不必啟動 WPF。</summary>
public sealed class OnScreenKeyboardFieldDescriptor
{
    public string? AttachedKind { get; init; }
    public string? BindingPath { get; init; }
    public string? BoundClrTypeName { get; init; }
    public string? ToolTip { get; init; }
    public string? Name { get; init; }
    public string? Text { get; init; }
    public double Width { get; init; }
    public bool AcceptsReturn { get; init; }
    public bool IsPassword { get; init; }
    public bool IsEditableComboBox { get; init; }
}
