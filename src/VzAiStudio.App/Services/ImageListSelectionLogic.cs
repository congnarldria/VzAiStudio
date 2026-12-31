namespace VzAiStudio.App.Services;

/// <summary>
/// 圖像清單多選狀態。索引為 0-based，對應目前可見清單順序。
/// </summary>
public sealed class ImageListSelectionState
{
    public IReadOnlyList<int> SelectedIndices { get; init; } = Array.Empty<int>();
    public int AnchorIndex { get; init; } = -1;
    public int FocusedIndex { get; init; } = -1;
}

/// <summary>
/// 左側圖像清單的 Windows 標準多選規則：單擊只選一張、Ctrl 切換、Shift 從錨點選連續範圍。
/// </summary>
public static class ImageListSelectionLogic
{
    public static ImageListSelectionState Empty { get; } = new();

    public static ImageListSelectionState SelectAlone(int count, int index)
    {
        if (count <= 0 || index < 0 || index >= count)
            return Empty;
        return new ImageListSelectionState
        {
            SelectedIndices = [index],
            AnchorIndex = index,
            FocusedIndex = index
        };
    }

    /// <summary>
    /// 套用一次滑鼠點選。<paramref name="ctrl"/> 切換單張；<paramref name="shift"/> 從錨點選連續範圍；
    /// 兩者同時按下時，把錨點到點選項的範圍加入既有選取。
    /// </summary>
    public static ImageListSelectionState ApplyClick(
        int count,
        ImageListSelectionState current,
        int clickedIndex,
        bool ctrl,
        bool shift)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (count <= 0 || clickedIndex < 0 || clickedIndex >= count)
            return current;

        if (shift)
        {
            int anchor = current.AnchorIndex;
            if (anchor < 0 || anchor >= count)
                anchor = current.FocusedIndex >= 0 && current.FocusedIndex < count ? current.FocusedIndex : clickedIndex;

            int start = Math.Min(anchor, clickedIndex);
            int end = Math.Max(anchor, clickedIndex);
            var range = Enumerable.Range(start, end - start + 1).ToList();
            IReadOnlyList<int> selected = ctrl
                ? current.SelectedIndices.Concat(range).Distinct().OrderBy(i => i).ToList()
                : range;
            return new ImageListSelectionState
            {
                SelectedIndices = selected,
                AnchorIndex = anchor,
                FocusedIndex = clickedIndex
            };
        }

        if (ctrl)
        {
            var set = new SortedSet<int>(current.SelectedIndices.Where(i => i >= 0 && i < count));
            if (!set.Add(clickedIndex))
                set.Remove(clickedIndex);
            return new ImageListSelectionState
            {
                SelectedIndices = set.ToList(),
                AnchorIndex = clickedIndex,
                FocusedIndex = clickedIndex
            };
        }

        return SelectAlone(count, clickedIndex);
    }

    /// <summary>右鍵點在未選取項目上時，改為只選該張（Windows 標準行為）。已在選取中則維持原選取。</summary>
    public static ImageListSelectionState ApplyRightClick(
        int count,
        ImageListSelectionState current,
        int clickedIndex)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (count <= 0 || clickedIndex < 0 || clickedIndex >= count)
            return current;
        if (current.SelectedIndices.Contains(clickedIndex))
        {
            return new ImageListSelectionState
            {
                SelectedIndices = current.SelectedIndices.Where(i => i >= 0 && i < count).Distinct().OrderBy(i => i).ToList(),
                AnchorIndex = current.AnchorIndex,
                FocusedIndex = clickedIndex
            };
        }

        return SelectAlone(count, clickedIndex);
    }

    /// <summary>方向鍵移動焦點。無修飾鍵時改為只選新焦點；Shift 則從錨點延伸範圍。</summary>
    public static ImageListSelectionState ApplyArrow(
        int count,
        ImageListSelectionState current,
        int delta,
        bool shift)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (count <= 0)
            return Empty;

        int focused = current.FocusedIndex;
        if (focused < 0 || focused >= count)
            focused = current.SelectedIndices.Count > 0 ? current.SelectedIndices[^1] : 0;
        int next = Math.Clamp(focused + delta, 0, count - 1);
        return ApplyClick(count, current, next, ctrl: false, shift: shift);
    }
}
