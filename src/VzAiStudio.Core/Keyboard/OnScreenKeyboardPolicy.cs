namespace VzAiStudio.Core.Keyboard;

/// <summary>
/// 螢幕鍵盤彈出／收起與欄位種類判斷。
/// 只針對文字／數字輸入元件；畫布、滑桿、按鈕不會叫出鍵盤。
/// </summary>
public static class OnScreenKeyboardPolicy
{
    private static readonly HashSet<string> NumericClrTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Byte", "SByte", "Int16", "UInt16", "Int32", "UInt32", "Int64", "UInt64",
        "Single", "Double", "Decimal",
        "System.Byte", "System.SByte", "System.Int16", "System.UInt16", "System.Int32",
        "System.UInt32", "System.Int64", "System.UInt64", "System.Single", "System.Double",
        "System.Decimal"
    };

    private static readonly string[] NumericPathHints =
    [
        "Size", "Threshold", "Ratio", "Count", "Width", "Height", "Opacity",
        "Epoch", "Batch", "Seed", "Score", "Area", "Tolerance", "Radius",
        "Thickness", "Limit", "Index", "Level", "Decay", "Alpha", "Beta",
        "Overlap", "Threads", "Seconds", "Trials", "Budget", "Copies",
        "Luma", "Polarity", "Confidence", "Iou", "Nms", "Lr", "Rate"
    ];

    /// <summary>自動彈出開啟，且焦點在可編輯輸入欄時才顯示。</summary>
    public static bool ShouldShow(bool autoShowEnabled, OnScreenKeyboardFocusSnapshot focus)
    {
        ArgumentNullException.ThrowIfNull(focus);
        if (!autoShowEnabled)
            return false;
        if (focus.IsOnScreenKeyboard)
            return false;
        if (!focus.IsTextInput || focus.IsReadOnlyOrDisabled)
            return false;
        return true;
    }

    /// <summary>
    /// 離開輸入焦點時收起：點到非輸入元件、焦點清空。
    /// 焦點仍在輸入欄或鍵盤上時維持顯示。
    /// </summary>
    public static bool ShouldHideAfterFocusChange(OnScreenKeyboardFocusSnapshot? newFocus)
    {
        if (newFocus is null)
            return true;
        if (newFocus.IsOnScreenKeyboard)
            return false;
        if (newFocus.IsTextInput && !newFocus.IsReadOnlyOrDisabled)
            return false;
        return true;
    }

    /// <summary>單行欄位按 Enter 視為完成並收起；允許多行的欄位則保留鍵盤以便換行。</summary>
    public static bool ShouldHideOnEnter(bool acceptsReturn) => !acceptsReturn;

    /// <summary>Esc 一律收起鍵盤。</summary>
    public static bool ShouldHideOnEscape() => true;

    /// <summary>完成鍵收起鍵盤。</summary>
    public static bool ShouldHideOnDone() => true;

    /// <summary>判斷欄位要跳出數字鍵盤或全鍵盤。</summary>
    public static OnScreenKeyboardKind ClassifyField(OnScreenKeyboardFieldDescriptor field)
    {
        ArgumentNullException.ThrowIfNull(field);

        if (string.Equals(field.AttachedKind, "Numeric", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(field.AttachedKind, "數字", StringComparison.Ordinal))
        {
            return OnScreenKeyboardKind.Numeric;
        }

        if (string.Equals(field.AttachedKind, "Text", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(field.AttachedKind, "文字", StringComparison.Ordinal) ||
            string.Equals(field.AttachedKind, "Full", StringComparison.OrdinalIgnoreCase))
        {
            return OnScreenKeyboardKind.Full;
        }

        if (field.IsPassword || field.AcceptsReturn || field.IsEditableComboBox)
            return OnScreenKeyboardKind.Full;

        if (!string.IsNullOrWhiteSpace(field.BoundClrTypeName) &&
            NumericClrTypes.Contains(field.BoundClrTypeName.Trim()))
        {
            return OnScreenKeyboardKind.Numeric;
        }

        if (LooksLikeNumericHint(field.BindingPath) ||
            LooksLikeNumericHint(field.ToolTip) ||
            LooksLikeNumericHint(field.Name))
        {
            return OnScreenKeyboardKind.Numeric;
        }

        // 窄欄且內容是數字（例如筆刷大小 44px 輸入框）視為數值欄。
        if (!field.AcceptsReturn &&
            field.Width > 0 &&
            field.Width <= 80 &&
            LooksLikeNumericText(field.Text))
        {
            return OnScreenKeyboardKind.Numeric;
        }

        return OnScreenKeyboardKind.Full;
    }

    /// <summary>
    /// 計算鍵盤左上角，優先放在欄位下方，空間不夠再放上方，並夾在工作區內，避免遮住正在輸入的欄位。
    /// </summary>
    public static (double Left, double Top) PlaceNearField(
        double fieldLeft,
        double fieldTop,
        double fieldWidth,
        double fieldHeight,
        double keyboardWidth,
        double keyboardHeight,
        double workLeft,
        double workTop,
        double workWidth,
        double workHeight,
        double gap = 8)
    {
        var workRight = workLeft + workWidth;
        var workBottom = workTop + workHeight;
        var below = fieldTop + fieldHeight + gap;
        var above = fieldTop - keyboardHeight - gap;

        double top;
        if (below + keyboardHeight <= workBottom)
            top = below;
        else if (above >= workTop)
            top = above;
        else
            top = Math.Max(workTop, workBottom - keyboardHeight);

        var left = fieldLeft;
        if (left + keyboardWidth > workRight)
            left = workRight - keyboardWidth;
        if (left < workLeft)
            left = workLeft;

        // 若仍與欄位重疊，再嘗試推到欄位下方或上方。
        var fieldBottom = fieldTop + fieldHeight;
        var overlaps = top < fieldBottom && top + keyboardHeight > fieldTop;
        if (overlaps)
        {
            if (below + keyboardHeight <= workBottom)
                top = below;
            else if (above >= workTop)
                top = above;
        }

        if (top < workTop)
            top = workTop;
        if (top + keyboardHeight > workBottom)
            top = Math.Max(workTop, workBottom - keyboardHeight);

        _ = fieldWidth;
        return (left, top);
    }

    private static bool LooksLikeNumericHint(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        foreach (var hint in NumericPathHints)
        {
            if (text.Contains(hint, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return text.Contains("大小", StringComparison.Ordinal) ||
               text.Contains("門檻", StringComparison.Ordinal) ||
               text.Contains("閾值", StringComparison.Ordinal) ||
               text.Contains("筆刷", StringComparison.Ordinal) ||
               text.Contains("像素", StringComparison.Ordinal);
    }

    private static bool LooksLikeNumericText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return true;
        return double.TryParse(text.Trim(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out _) ||
               double.TryParse(text.Trim(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.CurrentCulture, out _);
    }
}
