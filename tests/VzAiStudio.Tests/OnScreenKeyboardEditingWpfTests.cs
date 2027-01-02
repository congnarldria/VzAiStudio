using VzAiStudio.Tests.TestSupport;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using VzAiStudio.App.ScreenKeyboard;
using VzAiStudio.Core.Keyboard;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Tests;

public sealed class OnScreenKeyboardEditingWpfTests
{
    [Fact]
    public void KeyboardAndExpander_RenderExpectedControls()
    {
        if (!OperatingSystem.IsWindows())
            return;

        Exception? error = null;
        WpfTestHost.Run(() =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "VzKeyboardTest", Guid.NewGuid().ToString("N"));
            OnScreenKeyboardWindow? window = null;
            try
            {
                Directory.CreateDirectory(dir);
                if (Application.Current is null)
                    _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var theme = new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/VzAiStudio.App;component/Themes/DarkTheme.xaml")
                };
                Application.Current!.Resources.MergedDictionaries.Add(theme);

                window = new OnScreenKeyboardWindow(
                    new OnScreenKeyboardService(new StudioPreferencesService(dir), new FakeZhuyinImeBackend()));
                var host = (StackPanel)window.FindName("KeysHost");
                var modeField = typeof(OnScreenKeyboardWindow).GetField("_mode", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var rebuild = typeof(OnScreenKeyboardWindow).GetMethod("RebuildKeys", BindingFlags.Instance | BindingFlags.NonPublic)!;

                foreach (var mode in new[]
                         {
                             OnScreenKeyboardInputMode.ChineseZhuyin,
                             OnScreenKeyboardInputMode.English,
                             OnScreenKeyboardInputMode.Symbols
                         })
                {
                    modeField.SetValue(window, mode);
                    rebuild.Invoke(window, new object[] { true });
                    var rows = host.Children.Cast<StackPanel>().ToList();
                    var zhuyin = mode == OnScreenKeyboardInputMode.ChineseZhuyin;
                    var first = rows[zhuyin ? 1 : 0];
                    var back = Assert.IsType<Button>(first.Children[first.Children.Count - 1]);
                    Assert.Equal("退格", AutomationProperties.GetName(back));
                    Assert.Equal("退格 (Backspace)", back.ToolTip);
                    var icon = Assert.IsType<Canvas>(back.Content);
                    Assert.Equal(2, icon.Children.Count);
                    Assert.All(icon.Children.Cast<UIElement>(), e => Assert.IsType<System.Windows.Shapes.Path>(e));

                    var all = rows.SelectMany(r => r.Children.Cast<Button>()).ToList();
                    Assert.Single(all, b => AutomationProperties.GetName(b) == "退格");
                    Assert.DoesNotContain(all, b => b.Content as string == "退格");
                    Assert.Equal(zhuyin, all.Any(b => AutomationProperties.GetName(b) == "選字"));
                    Assert.All(all, b =>
                    {
                        Assert.False(b.Focusable);
                        Assert.False(b.IsTabStop);
                    });

                    if (zhuyin)
                    {
                        Assert.Equal("ㄦ", ((Button)first.Children[first.Children.Count - 2]).Content);
                        var candidates = rows[0].Children.Cast<Button>().ToList();
                        Assert.Equal(12, candidates.Count);
                        Assert.Equal(Enumerable.Range(1, 9).Select(n => n.ToString()),
                            candidates.Skip(2).Take(9).Select(b => (string)b.Content));
                        Assert.Equal("候選字上一頁", candidates[1].ToolTip);
                        Assert.Equal("候選字下一頁", candidates[^1].ToolTip);
                        Assert.Equal(new[] { "一聲／轉換", "完成", "中／切換", "123／符號", "Esc" },
                            rows[^1].Children.Cast<Button>().Select(b => (string)b.Content));
                    }

                    host.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    Assert.True(host.DesiredSize.Width + 22 <= 1600 / 1.2);
                    Assert.True(host.DesiredSize.Height + 120 <= 900 / 1.2 - 40);
                }

                var find = typeof(OnScreenKeyboardService).GetMethod("FindTextInput", BindingFlags.Static | BindingFlags.NonPublic)!;
                foreach (var (editable, readOnly, suppressed) in new[]
                         {
                             (false, false, false),
                             (false, true, false),
                             (true, true, false),
                             (true, false, true),
                             (true, false, false)
                         })
                {
                    var combo = new ComboBox { IsEditable = editable, IsReadOnly = readOnly, Style = (Style)theme[typeof(ComboBox)] };
                    combo.ApplyTemplate();
                    OnScreenKeyboardAssist.SetSuppressAutoShow(combo, suppressed);
                    var expected = editable && !readOnly && !suppressed;
                    Assert.Equal(expected, ReferenceEquals(combo, find.Invoke(null, new object[] { combo })));
                    var inner = combo.Template.FindName("PART_EditableTextBox", combo) as TextBox;
                    Assert.NotNull(inner);
                    Assert.Equal(expected, ReferenceEquals(combo, find.Invoke(null, new object[] { inner! })));
                }

                var readOnlyText = new TextBox { IsReadOnly = true };
                Assert.Null(find.Invoke(null, new object[] { readOnlyText }));
                var writableText = new TextBox();
                Assert.Same(writableText, find.Invoke(null, new object[] { writableText }));

                var expander = new Expander { Header = "資料增強設定", Content = new TextBlock { Text = "內容" }, Style = (Style)theme[typeof(Expander)] };
                expander.ApplyTemplate();
                expander.Measure(new Size(400, 400));
                expander.Arrange(new Rect(0, 0, 400, 100));
                expander.UpdateLayout();
                Assert.Equal(((SolidColorBrush)theme["TextPrimaryBrush"]).Color,
                    ((SolidColorBrush)expander.Foreground).Color);
                var toggle = Assert.IsType<ToggleButton>(expander.Template.FindName("HeaderSite", expander));
                var content = Assert.IsType<Border>(expander.Template.FindName("ExpandSite", expander));
                Assert.Equal(Visibility.Collapsed, content.Visibility);
                toggle.IsChecked = true;
                Assert.True(expander.IsExpanded);
                Assert.Equal(Visibility.Visible, content.Visibility);
                expander.IsExpanded = false;
                Assert.False(toggle.IsChecked);
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                try { window?.Close(); }
                finally
                {
                    try { Directory.Delete(dir, true); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        });
        if (error is not null)
            throw new InvalidOperationException("螢幕鍵盤或折疊區的 WPF 測試失敗。", error);
    }
}
