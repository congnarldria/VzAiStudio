using Xunit;
using System.Xml.Linq;
using VzAiStudio.Core.Keyboard;

namespace VzAiStudio.SharedKeyboardTests;

/// <summary>注音選字鍵碼、退格位置與深色折疊區的回歸測試。</summary>
public sealed class OnScreenKeyboardEditingTests
{
    [Fact]
    public void CandidateNavigation_MapsToWindowsVirtualKeys()
    {
        Assert.Equal(0x28, OnScreenKeyboardEditingKeys.OpenCandidates.VirtualKey);
        Assert.Equal(0x21, OnScreenKeyboardEditingKeys.CandidatesPreviousPage.VirtualKey);
        Assert.Equal(0x22, OnScreenKeyboardEditingKeys.CandidatesNextPage.VirtualKey);
        Assert.Equal("候選字上一頁", OnScreenKeyboardEditingKeys.CandidatesPreviousPage.ToolTip);
        Assert.Equal("候選字下一頁", OnScreenKeyboardEditingKeys.CandidatesNextPage.ToolTip);
        Assert.True(OnScreenKeyboardEditingKeys.IsExtendedKey(OnScreenKeyboardEditingKeys.Down));
        Assert.True(OnScreenKeyboardEditingKeys.IsExtendedKey(OnScreenKeyboardEditingKeys.PreviousPage));
        Assert.True(OnScreenKeyboardEditingKeys.IsExtendedKey(OnScreenKeyboardEditingKeys.NextPage));
    }

    [Theory]
    [InlineData(1, 0x31)]
    [InlineData(2, 0x32)]
    [InlineData(3, 0x33)]
    [InlineData(4, 0x34)]
    [InlineData(5, 0x35)]
    [InlineData(6, 0x36)]
    [InlineData(7, 0x37)]
    [InlineData(8, 0x38)]
    [InlineData(9, 0x39)]
    public void CandidateNumbers_MapToTopRowDigits(int number, int expected)
    {
        Assert.Equal(9, OnScreenKeyboardEditingKeys.CandidateNumbers.Count);
        var key = OnScreenKeyboardEditingKeys.CandidateNumbers[number - 1];
        Assert.Equal(number.ToString(), key.Label);
        Assert.Equal(expected, key.VirtualKey);
        Assert.False(OnScreenKeyboardEditingKeys.IsExtendedKey(key.VirtualKey));
    }

    [Theory]
    [InlineData("BuildZhuyin", "BuildSymbols")]
    [InlineData("BuildEnglish", "BuildZhuyin")]
    [InlineData("BuildSymbols", "BuildFullFooter")]
    public void FullKeyboard_EachLayoutAddsBackspaceOnlyToFirstRow(string method, string nextMethod)
    {
        var source = Read("src/VzAiStudio.App/Keyboard/OnScreenKeyboardWindow.xaml.cs");
        var body = Between(source, "private void " + method + "(", "private void " + nextMethod + "(");
        Assert.Equal(1, Count(body, "AddFullBackspace("));
        if (method == "BuildZhuyin")
        {
            Assert.Equal("ㄦ", ZhuyinDaqianLayout.Rows[0][^1].Zhuyin);
            Assert.True(body.IndexOf("AddCandidateBar(", StringComparison.Ordinal) <
                        body.IndexOf("foreach", StringComparison.Ordinal));
            Assert.Contains("if (first)", body);
            Assert.Contains("first = false;", body);
        }
        else
        {
            var first = body.IndexOf("AddCharRow(\"1234567890\");", StringComparison.Ordinal);
            var back = body.IndexOf("AddFullBackspace(", StringComparison.Ordinal);
            Assert.True(first >= 0 && back > first);
            var between = body[(first + "AddCharRow(\"1234567890\");".Length)..back];
            Assert.True(string.IsNullOrWhiteSpace(between));
        }
    }

    [Fact]
    public void Backspace_IsSingleVectorButtonWithTooltipAndAccessibilityName()
    {
        var main = Read("src/VzAiStudio.App/Keyboard/OnScreenKeyboardWindow.xaml.cs");
        var editing = Read("src/VzAiStudio.App/Keyboard/OnScreenKeyboardWindow.EditingKeys.cs");
        Assert.DoesNotContain("(\"退格\"", main);
        Assert.Contains("row.Children.Add(MakeBackspaceKey(", editing);
        Assert.Contains("new ShapesPath", editing);
        Assert.Contains("button.ToolTip = \"退格 (Backspace)\";", editing);
        Assert.Contains("AutomationProperties.SetName(button, \"退格\");", editing);
        Assert.Equal(0x08, OnScreenKeyboardEditingKeys.Backspace);
        Assert.False(OnScreenKeyboardEditingKeys.IsExtendedKey(OnScreenKeyboardEditingKeys.Backspace));
    }

    [Fact]
    public void CandidateBar_OnlyAppearsInZhuyinAndSendsVirtualKeys()
    {
        var main = Read("src/VzAiStudio.App/Keyboard/OnScreenKeyboardWindow.xaml.cs");
        var editing = Read("src/VzAiStudio.App/Keyboard/OnScreenKeyboardWindow.EditingKeys.cs");
        Assert.Equal(1, Count(main, "AddCandidateBar("));
        var zhuyin = Between(main, "private void BuildZhuyin(", "private void BuildSymbols(");
        Assert.Contains("AddCandidateBar(available);", zhuyin);
        Assert.Contains("_service.SendZhuyinKey(virtualKey)", editing);
        Assert.Contains("OnScreenKeyboardEditingKeys.CandidateNumbers", editing);
        Assert.Contains("OnScreenKeyboardEditingKeys.OpenCandidates", editing);
        Assert.Contains("OnScreenKeyboardEditingKeys.CandidatesPreviousPage", editing);
        Assert.Contains("OnScreenKeyboardEditingKeys.CandidatesNextPage", editing);
        Assert.Equal("組字後按「選字 ↓」開候選窗，再點 1–9 選字（◀／▶ 翻頁），完成按「完成」。",
            OnScreenKeyboardEditingKeys.ZhuyinHint);
    }

    [Theory]
    [InlineData(1920, 1080, 1.0)]
    [InlineData(1920, 1080, 1.2)]
    [InlineData(1600, 900, 1.0)]
    [InlineData(1600, 900, 1.2)]
    public void ExpandedKeyboard_FitsTargetDisplays(int pixelWidth, int pixelHeight, double scale)
    {
        var width = pixelWidth / scale;
        var height = pixelHeight / scale - 40;
        var size = OnScreenKeyboardPolicy.EstimateKeyboardSize(OnScreenKeyboardKind.Full, width, height, true);
        // 11 個注音鍵加一個較寬的退格鍵，含邊框與留白。
        Assert.True(size.Width >= 11 * 58 + 70 + 22);
        Assert.True(size.Width < width && size.Height < height);
    }

    [Fact]
    public void DarkTheme_DefinesReadableGlobalExpander()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var doc = XDocument.Parse(Read("src/VzAiStudio.App/Themes/DarkTheme.xaml"));
        var style = Assert.Single(doc.Root!.Elements(), e =>
            e.Name.LocalName == "Style" && (string?)e.Attribute("TargetType") == "Expander");
        Assert.Null(style.Attribute(x + "Key"));
        Assert.Contains(style.Elements(), e =>
            e.Name.LocalName == "Setter" &&
            (string?)e.Attribute("Property") == "Foreground" &&
            (string?)e.Attribute("Value") == "{StaticResource TextPrimaryBrush}");

        var toggle = Assert.Single(doc.Root.Elements(), e =>
            (string?)e.Attribute(x + "Key") == "DarkExpanderHeaderToggleStyle");
        Assert.Contains(toggle.Descendants(), e =>
            e.Name.LocalName == "Setter" &&
            (string?)e.Attribute("Value") == "{StaticResource BgHoverBrush}");
        Assert.DoesNotContain(toggle.Descendants(), e => e.Name.LocalName == "Ellipse");
    }

    [Fact]
    public void MainWindow_ClosesOnScreenKeyboardOnlyAfterClosed()
    {
        var main = Read("src/VzAiStudio.App/Views/MainWindow.xaml.cs");
        var service = Read("src/VzAiStudio.App/Keyboard/OnScreenKeyboardService.cs");
        Assert.Contains("Closed += (_, _) => VzAiStudio.App.ScreenKeyboard.OnScreenKeyboardService.Current?.Stop();", main);
        var stop = Between(service, "public void Stop()", "public void ReloadSettings()");
        Assert.Contains("window?.Close();", stop);
        Assert.Contains("_stopped = true;", stop);
    }


    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void ComboBox_ShowsKeyboardOnlyWhenEditableAndWritable(bool editable, bool readOnly, bool expected)
    {
        var focus = new OnScreenKeyboardFocusSnapshot
        {
            IsTextInput = true,
            IsComboBox = true,
            ComboBoxIsEditable = editable,
            ComboBoxIsReadOnly = readOnly
        };
        Assert.Equal(expected, OnScreenKeyboardPolicy.ShouldShow(true, focus));
        Assert.Equal(!expected, OnScreenKeyboardPolicy.ShouldHideAfterFocusChange(focus));
    }

    [Fact]
    public void BrushSizeComboBox_SuppressesAutomaticKeyboard()
    {
        var focus = new OnScreenKeyboardFocusSnapshot
        {
            IsTextInput = true,
            IsComboBox = true,
            ComboBoxIsEditable = true,
            SuppressAutoShow = true
        };
        Assert.False(OnScreenKeyboardPolicy.ShouldShow(true, focus));
        Assert.True(OnScreenKeyboardPolicy.ShouldHideAfterFocusChange(focus));

        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var doc = XDocument.Parse(Read("src/VzAiStudio.App/Views/SegmentationWorkspaceView.xaml"));
        var combo = Assert.Single(doc.Descendants(), e => (string?)e.Attribute(x + "Name") == "BrushSizePresetCombo");
        XNamespace keyboard = "clr-namespace:VzAiStudio.App.ScreenKeyboard";
        Assert.Equal("True", (string?)combo.Attribute(keyboard + "OnScreenKeyboardAssist.SuppressAutoShow"));
    }

    [Fact]
    public void ReadOnlyTextInput_HidesKeyboard()
    {
        var focus = new OnScreenKeyboardFocusSnapshot { IsTextInput = true, IsReadOnlyOrDisabled = true };
        Assert.False(OnScreenKeyboardPolicy.ShouldShow(true, focus));
        Assert.True(OnScreenKeyboardPolicy.ShouldHideAfterFocusChange(focus));
    }

    [Theory]
    [InlineData(OnScreenKeyboardInputMode.English, 40, false)]
    [InlineData(OnScreenKeyboardInputMode.English, 120, false)]
    [InlineData(OnScreenKeyboardInputMode.English, 240, true)]
    [InlineData(OnScreenKeyboardInputMode.Symbols, 40, false)]
    [InlineData(OnScreenKeyboardInputMode.Symbols, 120, false)]
    [InlineData(OnScreenKeyboardInputMode.Symbols, 240, true)]
    [InlineData(OnScreenKeyboardInputMode.ChineseZhuyin, 40, false)]
    [InlineData(OnScreenKeyboardInputMode.ChineseZhuyin, 240, true)]
    public void Dragging_PreservesModeWhenSameTextInputRegainsFocus(
        OnScreenKeyboardInputMode selectedMode, double distance, bool expectedDetached)
    {
        var mode = selectedMode;
        var position = OnScreenKeyboardPolicy.ResolveDraggedPosition(
            100 + distance, 500, 100, 500, 760, 400, 0, 0, 1920, 1080);
        Assert.Equal(expectedDetached, position.Detached);
        Assert.Equal(expectedDetached ? 100 + distance : 100, position.Left);

        // 拖曳後即使重複收到焦點事件，仍保留選定的模式。
        for (var i = 0; i < 2; i++)
        {
            if (!OnScreenKeyboardPolicy.ShouldPreserveInputMode(
                    true, true, OnScreenKeyboardKind.Full, OnScreenKeyboardKind.Full))
                mode = OnScreenKeyboardLanguages.ToInputMode(OnScreenKeyboardLanguages.Chinese);
        }
        Assert.Equal(selectedMode, mode);
    }

    [Theory]
    [InlineData(true, true, OnScreenKeyboardKind.Full, OnScreenKeyboardKind.Full, true)]
    [InlineData(true, true, OnScreenKeyboardKind.Numeric, OnScreenKeyboardKind.Numeric, true)]
    [InlineData(true, false, OnScreenKeyboardKind.Full, OnScreenKeyboardKind.Full, false)]
    [InlineData(false, true, OnScreenKeyboardKind.Full, OnScreenKeyboardKind.Full, false)]
    [InlineData(false, false, OnScreenKeyboardKind.Full, OnScreenKeyboardKind.Full, false)]
    [InlineData(true, true, OnScreenKeyboardKind.Full, OnScreenKeyboardKind.Numeric, false)]
    [InlineData(true, true, OnScreenKeyboardKind.Numeric, OnScreenKeyboardKind.Full, false)]
    [InlineData(true, false, OnScreenKeyboardKind.Full, OnScreenKeyboardKind.Numeric, false)]
    [InlineData(true, false, OnScreenKeyboardKind.Numeric, OnScreenKeyboardKind.Full, false)]
    public void Refocus_PreservesModeOnlyForSameOpenKeyboard(
        bool visible, bool sameTarget, OnScreenKeyboardKind current,
        OnScreenKeyboardKind requested, bool expected)
    {
        Assert.Equal(expected,
            OnScreenKeyboardPolicy.ShouldPreserveInputMode(visible, sameTarget, current, requested));
    }

    [Fact]
    public void SameTargetRefocus_ReturnsBeforeResettingModeOrCheckingIme()
    {
        var service = Read("src/VzAiStudio.App/Keyboard/OnScreenKeyboardService.cs");
        var show = Between(service, "private void ShowFor(FrameworkElement input)", "private void HideKeyboard()");
        var preserve = show.IndexOf("OnScreenKeyboardPolicy.ShouldPreserveInputMode(", StringComparison.Ordinal);
        Assert.True(preserve >= 0);
        var assign = show.IndexOf("_target = input;", StringComparison.Ordinal);
        Assert.True(preserve < assign);
        var preserved = show[preserve..assign];
        Assert.Contains("IsSameTarget(_target, input)", preserved);
        Assert.Contains("_window.IsVisible", preserved);
        Assert.Contains("return;", preserved);
        Assert.DoesNotContain("WindowsBopomofoIme", preserved);
        Assert.DoesNotContain("_ime.", preserved);
        Assert.DoesNotContain("_window.ShowFor", preserved);
        Assert.DoesNotContain("SwitchToChinese", preserved);
        Assert.DoesNotContain("SwitchToEnglish", preserved);
        Assert.True(assign < show.IndexOf("_ime.IsAvailable()", StringComparison.Ordinal));

        var drag = Between(service, "public void OnWindowDragged()", "/// <summary>取得輸入欄所在螢幕");
        Assert.DoesNotContain("ShowFor", drag);
        Assert.DoesNotContain("SwitchToChinese", drag);
    }

    private static string Read(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VzAiStudio.sln")))
                return File.ReadAllText(Path.Combine(dir.FullName, relative));
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("找不到 VzAiStudio.sln");
    }

    private static string Between(string source, string start, string end)
    {
        var a = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(a >= 0, start);
        var b = source.IndexOf(end, a + start.Length, StringComparison.Ordinal);
        Assert.True(b > a, end);
        return source[a..b];
    }

    private static int Count(string source, string value)
    {
        var count = 0;
        for (var i = source.IndexOf(value, StringComparison.Ordinal); i >= 0;
             i = source.IndexOf(value, i + value.Length, StringComparison.Ordinal))
            count++;
        return count;
    }
}
