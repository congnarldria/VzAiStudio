namespace VzAiStudio.Core.Keyboard;

/// <summary>全鍵盤在英文／符號模式對文字欄做的插入與刪除，不依賴 WPF。</summary>
public static class TextKeyboardEditor
{
    public static NumericEditState Insert(NumericEditState state, string chunk)
    {
        ArgumentNullException.ThrowIfNull(state);
        var next = state.Clone();
        next.Text ??= "";
        Normalize(next);
        ReplaceSelection(next);
        if (string.IsNullOrEmpty(chunk))
            return next;

        next.Text = next.Text.Insert(next.CaretIndex, chunk);
        next.CaretIndex += chunk.Length;
        next.SelectionStart = next.CaretIndex;
        next.SelectionLength = 0;
        return next;
    }

    public static NumericEditState Backspace(NumericEditState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var next = state.Clone();
        next.Text ??= "";
        Normalize(next);
        if (next.SelectionLength > 0)
        {
            ReplaceSelection(next);
            return next;
        }

        if (next.CaretIndex <= 0 || next.Text.Length == 0)
            return next;

        next.Text = next.Text.Remove(next.CaretIndex - 1, 1);
        next.CaretIndex -= 1;
        next.SelectionStart = next.CaretIndex;
        next.SelectionLength = 0;
        return next;
    }

    public static NumericEditState Clear(NumericEditState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return new NumericEditState();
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
        state.CaretIndex = Math.Clamp(state.CaretIndex, 0, state.Text.Length);
        state.SelectionStart = Math.Clamp(state.SelectionStart, 0, state.Text.Length);
        state.SelectionLength = Math.Clamp(state.SelectionLength, 0, state.Text.Length - state.SelectionStart);
        if (state.SelectionLength == 0)
            state.SelectionStart = state.CaretIndex;
    }
}
