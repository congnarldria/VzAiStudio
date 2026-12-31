using VzAiStudio.App.Services;
using Xunit;

namespace VzAiStudio.Tests;

/// <summary>左側圖像清單 Ctrl／Shift 多選與右鍵選取規則。</summary>
public sealed class ImageListSelectionLogicTests
{
    [Fact]
    public void PlainClick_SelectsOnlyClickedImage()
    {
        var start = ImageListSelectionLogic.SelectAlone(6, 1);
        var next = ImageListSelectionLogic.ApplyClick(6, start, 4, ctrl: false, shift: false);

        Assert.Equal(new[] { 4 }, next.SelectedIndices);
        Assert.Equal(4, next.AnchorIndex);
        Assert.Equal(4, next.FocusedIndex);
    }

    [Fact]
    public void CtrlClick_TogglesSingleImageInAndOut()
    {
        var state = ImageListSelectionLogic.SelectAlone(6, 1);
        state = ImageListSelectionLogic.ApplyClick(6, state, 3, ctrl: true, shift: false);
        Assert.Equal(new[] { 1, 3 }, state.SelectedIndices);

        state = ImageListSelectionLogic.ApplyClick(6, state, 1, ctrl: true, shift: false);
        Assert.Equal(new[] { 3 }, state.SelectedIndices);
        Assert.Equal(1, state.FocusedIndex);
    }

    [Fact]
    public void ShiftClick_SelectsContiguousRangeFromAnchor()
    {
        var state = ImageListSelectionLogic.SelectAlone(8, 2);
        state = ImageListSelectionLogic.ApplyClick(8, state, 5, ctrl: false, shift: true);

        Assert.Equal(new[] { 2, 3, 4, 5 }, state.SelectedIndices);
        Assert.Equal(2, state.AnchorIndex);
        Assert.Equal(5, state.FocusedIndex);
    }

    [Fact]
    public void ShiftClick_AfterCtrl_KeepsAnchorAndReplacesRange()
    {
        var state = ImageListSelectionLogic.SelectAlone(8, 1);
        state = ImageListSelectionLogic.ApplyClick(8, state, 4, ctrl: true, shift: false);
        state = ImageListSelectionLogic.ApplyClick(8, state, 6, ctrl: false, shift: true);

        Assert.Equal(new[] { 4, 5, 6 }, state.SelectedIndices);
        Assert.Equal(4, state.AnchorIndex);
        Assert.Equal(6, state.FocusedIndex);
    }

    [Fact]
    public void RightClick_OnUnselectedItem_SelectsItAlone()
    {
        var state = ImageListSelectionLogic.SelectAlone(6, 0);
        state = ImageListSelectionLogic.ApplyClick(6, state, 2, ctrl: true, shift: false);
        state = ImageListSelectionLogic.ApplyRightClick(6, state, 5);

        Assert.Equal(new[] { 5 }, state.SelectedIndices);
        Assert.Equal(5, state.FocusedIndex);
    }

    [Fact]
    public void RightClick_OnSelectedItem_KeepsMultiSelection()
    {
        var state = ImageListSelectionLogic.SelectAlone(6, 1);
        state = ImageListSelectionLogic.ApplyClick(6, state, 3, ctrl: true, shift: false);
        state = ImageListSelectionLogic.ApplyRightClick(6, state, 1);

        Assert.Equal(new[] { 1, 3 }, state.SelectedIndices);
        Assert.Equal(1, state.FocusedIndex);
    }

    [Fact]
    public void ArrowWithoutShift_MovesFocusAndSelectsAlone()
    {
        var state = ImageListSelectionLogic.SelectAlone(5, 1);
        state = ImageListSelectionLogic.ApplyClick(5, state, 3, ctrl: true, shift: false);
        state = ImageListSelectionLogic.ApplyArrow(5, state, 1, shift: false);

        Assert.Equal(new[] { 4 }, state.SelectedIndices);
        Assert.Equal(4, state.FocusedIndex);
    }
}
