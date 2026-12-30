using VzAiStudio.Core.Keyboard;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

/// <summary>螢幕鍵盤彈出／收起、欄位分類與數字鍵輸入。</summary>
public sealed class OnScreenKeyboardTests
{
    [Fact]
    public void AutoShow_WhenEnabledAndTextInputFocused_Shows()
    {
        var focus = new OnScreenKeyboardFocusSnapshot { IsTextInput = true };
        Assert.True(OnScreenKeyboardPolicy.ShouldShow(true, focus));
    }

    [Fact]
    public void AutoShow_WhenDisabled_DoesNotShow()
    {
        var focus = new OnScreenKeyboardFocusSnapshot { IsTextInput = true };
        Assert.False(OnScreenKeyboardPolicy.ShouldShow(false, focus));
    }

    [Fact]
    public void CanvasOrOtherSurface_DoesNotShow()
    {
        var canvas = new OnScreenKeyboardFocusSnapshot
        {
            IsTextInput = false,
            IsNonInputSurface = true
        };
        Assert.False(OnScreenKeyboardPolicy.ShouldShow(true, canvas));
    }

    [Fact]
    public void ReadOnlyField_DoesNotShow()
    {
        var focus = new OnScreenKeyboardFocusSnapshot
        {
            IsTextInput = true,
            IsReadOnlyOrDisabled = true
        };
        Assert.False(OnScreenKeyboardPolicy.ShouldShow(true, focus));
    }

    [Fact]
    public void LeaveInputFocus_HidesKeyboard()
    {
        Assert.True(OnScreenKeyboardPolicy.ShouldHideAfterFocusChange(null));
        Assert.True(OnScreenKeyboardPolicy.ShouldHideAfterFocusChange(new OnScreenKeyboardFocusSnapshot
        {
            IsTextInput = false,
            IsNonInputSurface = true
        }));
    }

    [Fact]
    public void MoveToAnotherInput_KeepsKeyboard()
    {
        Assert.False(OnScreenKeyboardPolicy.ShouldHideAfterFocusChange(new OnScreenKeyboardFocusSnapshot
        {
            IsTextInput = true
        }));
    }

    [Fact]
    public void EnterEscapeAndDone_HideRules()
    {
        Assert.True(OnScreenKeyboardPolicy.ShouldHideOnEnter(acceptsReturn: false));
        Assert.False(OnScreenKeyboardPolicy.ShouldHideOnEnter(acceptsReturn: true));
        Assert.True(OnScreenKeyboardPolicy.ShouldHideOnEscape());
        Assert.True(OnScreenKeyboardPolicy.ShouldHideOnDone());
    }

    [Fact]
    public void BrushSizeAndThreshold_UseNumericKeyboard()
    {
        Assert.Equal(OnScreenKeyboardKind.Numeric, OnScreenKeyboardPolicy.ClassifyField(new OnScreenKeyboardFieldDescriptor
        {
            BindingPath = "BrushSize",
            BoundClrTypeName = "Int32",
            ToolTip = "畫筆大小（像素）",
            Text = "8",
            Width = 44
        }));
        Assert.Equal(OnScreenKeyboardKind.Numeric, OnScreenKeyboardPolicy.ClassifyField(new OnScreenKeyboardFieldDescriptor
        {
            BindingPath = "ScoreThreshold",
            Text = "0.3",
            Width = 60
        }));
    }

    [Fact]
    public void RenameField_UsesFullKeyboard()
    {
        Assert.Equal(OnScreenKeyboardKind.Full, OnScreenKeyboardPolicy.ClassifyField(new OnScreenKeyboardFieldDescriptor
        {
            Text = "分割節點",
            Width = 400
        }));
    }

    [Fact]
    public void NumericEditor_TypesDigitsDecimalMinusBackspaceAndClear()
    {
        var state = new NumericEditState { Text = "8", CaretIndex = 1, SelectionStart = 0, SelectionLength = 1 };
        state = NumericKeyboardEditor.Apply(state, NumericKeyboardKey.Digit2);
        state = NumericKeyboardEditor.Apply(state, NumericKeyboardKey.Digit5);
        Assert.Equal("25", state.Text);

        state = NumericKeyboardEditor.Apply(state, NumericKeyboardKey.Decimal);
        state = NumericKeyboardEditor.Apply(state, NumericKeyboardKey.Digit5);
        Assert.Equal("25.5", state.Text);

        state = NumericKeyboardEditor.Apply(state, NumericKeyboardKey.Decimal);
        Assert.Equal("25.5", state.Text);

        state = NumericKeyboardEditor.Apply(state, NumericKeyboardKey.Minus);
        Assert.Equal("-25.5", state.Text);
        state = NumericKeyboardEditor.Apply(state, NumericKeyboardKey.Minus);
        Assert.Equal("25.5", state.Text);

        state = NumericKeyboardEditor.Apply(state, NumericKeyboardKey.Backspace);
        Assert.Equal("25.", state.Text);

        state = NumericKeyboardEditor.Apply(state, NumericKeyboardKey.Clear);
        Assert.Equal("", state.Text);
        Assert.Equal(0, state.CaretIndex);
    }

    [Fact]
    public void PlaceNearField_PrefersBelowAndAvoidsCoveringField()
    {
        var (left, top) = OnScreenKeyboardPolicy.PlaceNearField(
            fieldLeft: 100, fieldTop: 80, fieldWidth: 44, fieldHeight: 24,
            keyboardWidth: 320, keyboardHeight: 360,
            workLeft: 0, workTop: 0, workWidth: 1280, workHeight: 800);
        Assert.Equal(100, left);
        Assert.True(top >= 80 + 24);
    }

    [Fact]
    public void ZhuyinDaqian_MapsLuoSiAndYaShangKeys()
    {
        Assert.True(ZhuyinDaqianLayout.TryGetVirtualKey("ㄌ", out var xu));
        Assert.Equal(0x58, xu);
        Assert.True(ZhuyinDaqianLayout.TryGetVirtualKey("ㄨ", out var u));
        Assert.Equal(0x4A, u);
        Assert.True(ZhuyinDaqianLayout.TryGetVirtualKey("ㄛ", out var o));
        Assert.Equal(0x49, o);
        Assert.True(ZhuyinDaqianLayout.TryGetVirtualKey("ˊ", out var yang));
        Assert.Equal(0x36, yang);
        Assert.True(ZhuyinDaqianLayout.TryGetVirtualKey("ㄙ", out var si));
        Assert.Equal(0x4E, si);
        Assert.Contains("ㄧ", ZhuyinDaqianLayout.YaShangSequence);
        Assert.Contains("ㄕ", ZhuyinDaqianLayout.YaShangSequence);
        Assert.Contains("ㄤ", ZhuyinDaqianLayout.YaShangSequence);
    }

    [Fact]
    public void Preferences_DefaultKeyboardAutoShowOn_AndSavesLanguage()
    {
        using var tmp = new TempWorkspace();
        var pref = tmp.Session.Preferences.LoadPreferences();
        Assert.True(pref.OnScreenKeyboardAutoShow);
        Assert.Equal("中文", pref.OnScreenKeyboardDefaultLanguage);

        pref.OnScreenKeyboardAutoShow = false;
        pref.OnScreenKeyboardDefaultLanguage = "英文";
        tmp.Session.Preferences.SavePreferences(pref);

        var loaded = new StudioPreferencesService(tmp.SettingsDir).LoadPreferences();
        Assert.False(loaded.OnScreenKeyboardAutoShow);
        Assert.Equal("英文", loaded.OnScreenKeyboardDefaultLanguage);

        var recent = Path.Combine(tmp.SettingsDir, "recent-projects.json");
        Assert.False(File.Exists(recent) && File.ReadAllText(recent).Contains("OnScreenKeyboard", StringComparison.Ordinal));
    }

    [Fact]
    public void Preferences_OldFileWithoutKeyboardFields_UsesDefaults()
    {
        using var tmp = new TempWorkspace();
        var path = Path.Combine(tmp.SettingsDir, StudioPreferencesService.PreferencesFileName);
        File.WriteAllText(path, """
            {
              "format": "vzpref",
              "formatVersion": 1,
              "themeName": "深色工業",
              "logLevel": "資訊"
            }
            """);
        var pref = tmp.Session.Preferences.LoadPreferences();
        Assert.True(pref.OnScreenKeyboardAutoShow);
        Assert.Equal("中文", pref.OnScreenKeyboardDefaultLanguage);
    }
}
