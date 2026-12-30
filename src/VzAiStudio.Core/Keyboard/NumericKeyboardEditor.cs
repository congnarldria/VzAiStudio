namespace VzAiStudio.Core.Keyboard;

/// <summary>數字鍵盤可送出的按鍵。</summary>
public enum NumericKeyboardKey
{
    Digit0, Digit1, Digit2, Digit3, Digit4,
    Digit5, Digit6, Digit7, Digit8, Digit9,
    Decimal,
    Minus,
    Backspace,
    Clear,
    Done
}

/// <summary>數字欄的文字、插入點與選取範圍。</summary>
public sealed class NumericEditState
{
    public string Text { get; set; } = "";
    public int CaretIndex { get; set; }
    public int SelectionStart { get; set; }
    public int SelectionLength { get; set; }

    public NumericEditState Clone() => new()
    {
        Text = Text ?? "",
        CaretIndex = CaretIndex,
        SelectionStart = SelectionStart,
        SelectionLength = SelectionLength
    };
}

/// <summary>
/// 數字鍵盤輸入：在目前選取／插入點寫入 0–9、小數點、負號，並支援退格與清除。
/// 不依賴 WPF，方便單元測試。
/// </summary>
public static class NumericKeyboardEditor
{
    public static NumericEditState Apply(NumericEditState state, NumericKeyboardKey key)
    {
        ArgumentNullException.ThrowIfNull(state);
        var next = state.Clone();
        next.Text ??= "";
        Normalize(next);

        switch (key)
        {
            case NumericKeyboardKey.Done:
                return next;
            case NumericKeyboardKey.Clear:
                next.Text = "";
                next.CaretIndex = 0;
                next.SelectionStart = 0;
                next.SelectionLength = 0;
                return next;
            case NumericKeyboardKey.Backspace:
                return Backspace(next);
            case NumericKeyboardKey.Decimal:
                return Insert(next, ".", allowDuplicateDecimal: false);
            case NumericKeyboardKey.Minus:
                return ToggleMinus(next);
            default:
                var digit = DigitChar(key);
                return digit is null ? next : Insert(next, digit.Value.ToString(), allowDuplicateDecimal: true);
        }
    }

    private static NumericEditState Insert(NumericEditState state, string chunk, bool allowDuplicateDecimal)
    {
        ReplaceSelection(state);
        if (!allowDuplicateDecimal && chunk == "." && state.Text.Contains('.'))
            return state;

        state.Text = state.Text.Insert(state.CaretIndex, chunk);
        state.CaretIndex += chunk.Length;
        state.SelectionStart = state.CaretIndex;
        state.SelectionLength = 0;
        return state;
    }

    private static NumericEditState ToggleMinus(NumericEditState state)
    {
        ReplaceSelection(state);
        if (state.Text.StartsWith('-'))
        {
            state.Text = state.Text[1..];
            state.CaretIndex = Math.Max(0, state.CaretIndex - 1);
        }
        else
        {
            state.Text = "-" + state.Text;
            state.CaretIndex += 1;
        }

        state.SelectionStart = state.CaretIndex;
        state.SelectionLength = 0;
        return state;
    }

    private static NumericEditState Backspace(NumericEditState state)
    {
        if (state.SelectionLength > 0)
        {
            ReplaceSelection(state);
            return state;
        }

        if (state.CaretIndex <= 0 || state.Text.Length == 0)
            return state;

        state.Text = state.Text.Remove(state.CaretIndex - 1, 1);
        state.CaretIndex -= 1;
        state.SelectionStart = state.CaretIndex;
        state.SelectionLength = 0;
        return state;
    }

    private static void ReplaceSelection(NumericEditState state)
    {
        if (state.SelectionLength <= 0)
            return;

        var start = Math.Clamp(state.SelectionStart, 0, state.Text.Length);
        var length = Math.Clamp(state.SelectionLength, 0, state.Text.Length - start);
        state.Text = state.Text.Remove(start, length);
        state.CaretIndex = start;
        state.SelectionStart = start;
        state.SelectionLength = 0;
    }

    private static void Normalize(NumericEditState state)
    {
        state.Text ??= "";
        state.CaretIndex = Math.Clamp(state.CaretIndex, 0, state.Text.Length);
        state.SelectionStart = Math.Clamp(state.SelectionStart, 0, state.Text.Length);
        state.SelectionLength = Math.Clamp(state.SelectionLength, 0, state.Text.Length - state.SelectionStart);
        if (state.SelectionLength == 0)
            state.SelectionStart = state.CaretIndex;
    }

    private static char? DigitChar(NumericKeyboardKey key) => key switch
    {
        NumericKeyboardKey.Digit0 => '0',
        NumericKeyboardKey.Digit1 => '1',
        NumericKeyboardKey.Digit2 => '2',
        NumericKeyboardKey.Digit3 => '3',
        NumericKeyboardKey.Digit4 => '4',
        NumericKeyboardKey.Digit5 => '5',
        NumericKeyboardKey.Digit6 => '6',
        NumericKeyboardKey.Digit7 => '7',
        NumericKeyboardKey.Digit8 => '8',
        NumericKeyboardKey.Digit9 => '9',
        _ => null
    };
}
