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
        return IsWritableInput(focus);
    }

    private static bool IsWritableInput(OnScreenKeyboardFocusSnapshot focus)
    {
        if (focus.SuppressAutoShow || !focus.IsTextInput || focus.IsReadOnlyOrDisabled)
            return false;
        if (focus.IsComboBox && (!focus.ComboBoxIsEditable || focus.ComboBoxIsReadOnly))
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
        return !IsWritableInput(newFocus);
    }

    /// <summary>
    /// 鍵盤已開啟，且焦點回到同一欄位、鍵盤種類也相同時，保留使用者目前選擇的輸入模式與 Shift。
    /// 切換欄位、切換數字／全鍵盤，或關閉後重新開啟，則使用預設模式。
    /// </summary>
    public static bool ShouldPreserveInputMode(
        bool keyboardVisible,
        bool sameTarget,
        OnScreenKeyboardKind currentKind,
        OnScreenKeyboardKind requestedKind)
    {
        return keyboardVisible && sameTarget && currentKind == requestedKind;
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

        if (field.IsPassword || field.AcceptsReturn)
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
        // 可編輯 ComboBox 若顯示「自訂 25 px」這類文字，仍可靠名稱／提示判斷。
        if (!field.AcceptsReturn &&
            field.Width > 0 &&
            field.Width <= 120 &&
            LooksLikeNumericText(ExtractLeadingNumber(field.Text)))
        {
            return OnScreenKeyboardKind.Numeric;
        }

        return OnScreenKeyboardKind.Full;
    }

    /// <summary>
    /// 全鍵盤在指定工作區內的建議尺寸。寬度以大千第一列 11 鍵加退格估算，高度含標題、提示、選字列、四列按鍵與底部操作列。
    /// 呼叫端應先把鍵盤縮到這個範圍，再計算位置，避免 1600×900、120% 縮放時裁切。
    /// </summary>
    public static (double Width, double Height) EstimateKeyboardSize(
        OnScreenKeyboardKind kind,
        double workWidth,
        double workHeight,
        bool withHint)
    {
        var margin = 16;
        var maxW = Math.Max(280, workWidth - margin);
        var maxH = Math.Max(240, workHeight - margin);
        if (kind == OnScreenKeyboardKind.Numeric)
            return (Math.Min(340, maxW), Math.Min(withHint ? 420 : 380, maxH));

        // 大千第一列 11 鍵加退格約 730 DIP；含提示與選字列時高度約 480 DIP。
        var width = Math.Min(760, maxW);
        var height = Math.Min(withHint ? 480 : 400, maxH);
        // 1600×900、120% 時工作區寬度放不下「置中欄位 + 全鍵盤」左右並排，
        // 高度必須縮到能放在欄位上方或下方，否則會覆蓋輸入欄。
        if (!CanPlaceBesideCenteredField(width, workWidth))
            height = Math.Min(height, MaxHeightWithoutCoveringCenteredField(workHeight));
        return (width, Math.Max(1, height));
    }

    /// <summary>置中的典型輸入欄左右是否還放得下指定寬度的鍵盤。</summary>
    public static bool CanPlaceBesideCenteredField(double keyboardWidth, double workWidth, double fieldWidth = 44, double gap = 8)
    {
        var fieldLeft = workWidth / 2.0;
        var leftSpace = fieldLeft - gap;
        var rightSpace = workWidth - (fieldLeft + fieldWidth) - gap;
        return leftSpace >= keyboardWidth || rightSpace >= keyboardWidth;
    }

    /// <summary>置中欄位上方或下方可用的最大鍵盤高度，保留欄位本身與間距。</summary>
    public static double MaxHeightWithoutCoveringCenteredField(double workHeight, double fieldHeight = 24, double gap = 8)
    {
        var fieldTop = workHeight / 2.0;
        var above = Math.Max(0, fieldTop - gap);
        var below = Math.Max(0, workHeight - fieldTop - fieldHeight - gap);
        return Math.Max(1, Math.Max(above, below));
    }

    /// <summary>把鍵盤尺寸夾進工作區，保留邊距，避免超出螢幕。</summary>
    public static (double Width, double Height) FitKeyboardToWorkArea(
        double keyboardWidth,
        double keyboardHeight,
        double workWidth,
        double workHeight,
        double margin = 8)
    {
        var width = Math.Min(Math.Max(1, keyboardWidth), Math.Max(1, workWidth - margin * 2));
        var height = Math.Min(Math.Max(1, keyboardHeight), Math.Max(1, workHeight - margin * 2));
        return (width, height);
    }

    /// <summary>
    /// 計算鍵盤左上角：優先下方，其次上方，再其次右側／左側。
    /// 最後才夾進工作區；只要還有空間，就不覆蓋輸入欄、也不超出螢幕。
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
        var fieldRight = fieldLeft + fieldWidth;
        var fieldBottom = fieldTop + fieldHeight;

        bool Fits(double left, double top) =>
            left >= workLeft &&
            top >= workTop &&
            left + keyboardWidth <= workRight &&
            top + keyboardHeight <= workBottom &&
            !Overlaps(left, top, keyboardWidth, keyboardHeight, fieldLeft, fieldTop, fieldWidth, fieldHeight);

        double ClampLeft(double left)
        {
            if (left + keyboardWidth > workRight)
                left = workRight - keyboardWidth;
            if (left < workLeft)
                left = workLeft;
            return left;
        }

        double ClampTop(double top)
        {
            if (top + keyboardHeight > workBottom)
                top = workBottom - keyboardHeight;
            if (top < workTop)
                top = workTop;
            return top;
        }

        var candidates = new (double Left, double Top)[]
        {
            (ClampLeft(fieldLeft), fieldBottom + gap),
            (ClampLeft(fieldLeft), fieldTop - keyboardHeight - gap),
            (ClampLeft(fieldRight + gap), ClampTop(fieldTop)),
            (ClampLeft(fieldLeft - keyboardWidth - gap), ClampTop(fieldTop)),
            (ClampLeft(fieldLeft), ClampTop(fieldBottom + gap)),
            (ClampLeft(workRight - keyboardWidth), ClampTop(workBottom - keyboardHeight))
        };

        foreach (var candidate in candidates)
        {
            if (Fits(candidate.Left, candidate.Top))
                return candidate;
        }

        // 靠近欄位的位置都放不下時，改試工作區角落與上下緣，優先不覆蓋輸入欄。
        var fallbacks = new (double Left, double Top)[]
        {
            (workLeft, workTop),
            (ClampLeft(workRight - keyboardWidth), workTop),
            (workLeft, ClampTop(workBottom - keyboardHeight)),
            (ClampLeft(workRight - keyboardWidth), ClampTop(workBottom - keyboardHeight)),
            (ClampLeft(fieldLeft), workTop),
            (ClampLeft(fieldLeft), ClampTop(workBottom - keyboardHeight)),
            (workLeft, ClampTop(fieldTop)),
            (ClampLeft(workRight - keyboardWidth), ClampTop(fieldTop))
        };
        foreach (var candidate in fallbacks)
        {
            if (Fits(candidate.Left, candidate.Top))
                return candidate;
        }

        // 工作區太小時仍保證不超出螢幕；此時可能接近欄位，但不會被裁掉。
        return (ClampLeft(fieldLeft), ClampTop(fieldBottom + gap));
    }

    /// <summary>兩個矩形是否重疊，供擺放測試使用。</summary>
    public static bool Overlaps(
        double left,
        double top,
        double width,
        double height,
        double otherLeft,
        double otherTop,
        double otherWidth,
        double otherHeight)
    {
        return left < otherLeft + otherWidth &&
               left + width > otherLeft &&
               top < otherTop + otherHeight &&
               top + height > otherTop;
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

    /// <summary>從「自訂 25 px」、「中 25 px」這類顯示文字取出可解析的數字。</summary>
    private static string? ExtractLeadingNumber(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return text;
        var trimmed = text.Trim();
        if (LooksLikeNumericText(trimmed))
            return trimmed;

        var chars = trimmed.Where(ch => char.IsDigit(ch) || ch is '.' or '-' or '+').ToArray();
        return chars.Length == 0 ? trimmed : new string(chars);
    }

    /// <summary>拖曳後距離自動定位點超過此值（DIP）即脫離自動吸附，停在使用者放置的位置。</summary>
    public const double DefaultSnapBackThresholdDip = 120.0;

    /// <summary>
    /// 拖曳結束後決定是否吸附回自動定位：距離小於等於門檻就黏回，超過門檻就停在使用者拖曳的位置（夾在工作區內）。
    /// </summary>
    public static (double Left, double Top, bool Detached) ResolveDraggedPosition(
        double draggedLeft,
        double draggedTop,
        double autoLeft,
        double autoTop,
        double keyboardWidth,
        double keyboardHeight,
        double workLeft,
        double workTop,
        double workWidth,
        double workHeight,
        double snapThresholdDip = DefaultSnapBackThresholdDip)
    {
        var dx = draggedLeft - autoLeft;
        var dy = draggedTop - autoTop;
        var dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist <= snapThresholdDip)
            return (autoLeft, autoTop, false);

        var maxLeft = Math.Max(workLeft, workLeft + workWidth - keyboardWidth);
        var maxTop = Math.Max(workTop, workTop + workHeight - keyboardHeight);
        var clampedLeft = Math.Clamp(draggedLeft, workLeft, maxLeft);
        var clampedTop = Math.Clamp(draggedTop, workTop, maxTop);
        return (clampedLeft, clampedTop, true);
    }
}
