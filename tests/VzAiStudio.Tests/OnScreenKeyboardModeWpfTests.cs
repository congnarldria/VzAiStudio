using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using VzAiStudio.App.ScreenKeyboard;
using VzAiStudio.Core.Keyboard;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Tests;

public sealed class OnScreenKeyboardModeWpfTests
{
    [Theory]
    [InlineData(OnScreenKeyboardInputMode.English, false)]
    [InlineData(OnScreenKeyboardInputMode.English, true)]
    [InlineData(OnScreenKeyboardInputMode.Symbols, false)]
    [InlineData(OnScreenKeyboardInputMode.Symbols, true)]
    [InlineData(OnScreenKeyboardInputMode.ChineseZhuyin, false)]
    [InlineData(OnScreenKeyboardInputMode.ChineseZhuyin, true)]
    public void DraggingAndRefocusingSameInput_PreservesModeAndShift(
        OnScreenKeyboardInputMode mode, bool detached)
    {
        Run((f) =>
        {
            f.Show(f.Text);
            f.SelectMode(mode);
            if (mode == OnScreenKeyboardInputMode.English)
                f.Click("Shift");

            var keyboard = f.Keyboard;
            Assert.Equal(mode, keyboard.Mode);
            Pump();
            var keys = ((StackPanel)keyboard.FindName("KeysHost")).Children.Cast<UIElement>().ToArray();
            var hint = (TextBlock)keyboard.FindName("HintText");
            var hintText = hint.Text;
            var hintVisibility = hint.Visibility;
            var auto = (Point)Get(f.Service, "_lastAutoPosition")!;

            if (detached)
            {
                var work = SystemParameters.WorkArea;
                var corners = new[]
                {
                    new Point(work.Left, work.Top),
                    new Point(Math.Max(work.Left, work.Right - keyboard.ActualWidth), work.Top),
                    new Point(work.Left, Math.Max(work.Top, work.Bottom - keyboard.ActualHeight)),
                    new Point(Math.Max(work.Left, work.Right - keyboard.ActualWidth),
                        Math.Max(work.Top, work.Bottom - keyboard.ActualHeight))
                };
                var far = corners.OrderByDescending(p => (p - auto).Length).First();
                keyboard.Left = far.X;
                keyboard.Top = far.Y;
            }
            else
            {
                keyboard.Left = auto.X + 20;
                keyboard.Top = auto.Y + 20;
            }

            f.Service.OnWindowDragged();
            Assert.Equal(detached, Get(f.Service, "_detachedPosition") is Point);
            var released = new Point(keyboard.Left, keyboard.Top);
            if (!detached)
                Assert.Equal(auto, released);

            // 模擬拖曳或點擊鍵盤空白處後，焦點返回原本的輸入欄。
            Keyboard.ClearFocus();
            Keyboard.Focus(f.Text);

            var focus = new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, Environment.TickCount, null, f.Text)
            {
                RoutedEvent = Keyboard.GotKeyboardFocusEvent
            };
            Call(f.Service, "OnGotKeyboardFocus", f.Text, focus);
            var lost = new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, Environment.TickCount, f.Text, null)
            {
                RoutedEvent = Keyboard.LostKeyboardFocusEvent
            };
            // 延後處理的失去焦點事件只會依當時的實際焦點決定是否重新顯示。
            if (ReferenceEquals(f.Text, System.Windows.Input.Keyboard.FocusedElement))
                Call(f.Service, "OnLostKeyboardFocus", f.Text, lost);
            Pump();
            f.Show(f.Text);

            Assert.True(keyboard.IsVisible);
            Assert.Equal(OnScreenKeyboardKind.Full, keyboard.Kind);
            Assert.Equal(mode, keyboard.Mode);
            Assert.Equal(mode == OnScreenKeyboardInputMode.English, (bool)Get(keyboard, "_shift")!);
            Assert.Equal(keys, ((StackPanel)keyboard.FindName("KeysHost")).Children.Cast<UIElement>().ToArray());
            Assert.Equal(hintText, hint.Text);
            Assert.Equal(hintVisibility, hint.Visibility);
            Assert.Equal(released, new Point(keyboard.Left, keyboard.Top));
            if (mode != OnScreenKeyboardInputMode.ChineseZhuyin)
            {
                Assert.Equal(Visibility.Collapsed, hint.Visibility);
                Assert.DoesNotContain(WindowsBopomofoIme.MissingImeMessage, hint.Text);
            }
        });
    }

    [Fact]
    public void SwitchingInputsAndReopening_UsesAppropriateKeyboardAndDefaultMode()
    {
        Run(f =>
        {
            f.Show(f.Text);
            Assert.Equal(OnScreenKeyboardInputMode.ChineseZhuyin, f.Keyboard.Mode);
            f.SelectMode(OnScreenKeyboardInputMode.English);
            f.Click("Shift");

            f.Show(f.Numeric);
            Assert.Equal(OnScreenKeyboardKind.Numeric, f.Keyboard.Kind);
            Assert.False((bool)Get(f.Keyboard, "_shift")!);
            f.Show(f.Numeric);
            Assert.Equal(OnScreenKeyboardKind.Numeric, f.Keyboard.Kind);

            f.Show(f.Text);
            Assert.Equal(OnScreenKeyboardKind.Full, f.Keyboard.Kind);
            Assert.Equal(OnScreenKeyboardInputMode.ChineseZhuyin, f.Keyboard.Mode);

            f.SelectMode(OnScreenKeyboardInputMode.Symbols);
            f.Show(f.OtherText);
            Assert.Equal(OnScreenKeyboardKind.Full, f.Keyboard.Kind);
            Assert.Equal(OnScreenKeyboardInputMode.ChineseZhuyin, f.Keyboard.Mode);

            f.SelectMode(OnScreenKeyboardInputMode.Symbols);
            Call(f.Service, "HideKeyboard");
            Assert.False(f.Keyboard.IsVisible);
            f.Show(f.OtherText);
            Assert.Equal(OnScreenKeyboardInputMode.ChineseZhuyin, f.Keyboard.Mode);

            OnScreenKeyboardAssist.SetKind(f.Text, "Numeric");
            f.Show(f.Text);
            Assert.Equal(OnScreenKeyboardKind.Numeric, f.Keyboard.Kind);
            OnScreenKeyboardAssist.SetKind(f.Text, "Text");
            f.Show(f.Text);
            Assert.Equal(OnScreenKeyboardKind.Full, f.Keyboard.Kind);
        });
    }

    [Fact]
    public void EditableComboBox_InnerAndOuterInputPreserveSelectedMode()
    {
        Run(f =>
        {
            f.Combo.ApplyTemplate();
            var inner = Assert.IsType<TextBox>(f.Combo.Template.FindName("PART_EditableTextBox", f.Combo));
            f.Show(f.Combo);
            f.SelectMode(OnScreenKeyboardInputMode.English);
            f.Service.InsertText("A");
            Assert.Same(inner, Get(f.Service, "_target"));

            f.Show(f.Combo);
            Assert.Equal(OnScreenKeyboardInputMode.English, f.Keyboard.Mode);
            f.SelectMode(OnScreenKeyboardInputMode.Symbols);
            f.Show(f.Combo);
            Assert.Equal(OnScreenKeyboardInputMode.Symbols, f.Keyboard.Mode);
        });
    }

    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;

    private static object? Get(object target, string name) =>
        target.GetType().GetField(name, Flags)!.GetValue(target);

    private static object? Call(object target, string name, params object[] args) =>
        target.GetType().GetMethod(name, Flags)!.Invoke(target, args);

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private sealed class Fixture
    {
        public required OnScreenKeyboardService Service { get; init; }
        public required TextBox Text { get; init; }
        public required TextBox OtherText { get; init; }
        public required TextBox Numeric { get; init; }
        public required ComboBox Combo { get; init; }
        public OnScreenKeyboardWindow Keyboard => (OnScreenKeyboardWindow)Get(Service, "_window")!;

        public void Show(FrameworkElement input) => Call(Service, "ShowFor", input);

        public void Click(string content)
        {
            var host = (StackPanel)Keyboard.FindName("KeysHost");
            var button = host.Children.Cast<StackPanel>()
                .SelectMany(row => row.Children.Cast<Button>())
                .Single(b => b.Content as string == content);
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        }

        public void SelectMode(OnScreenKeyboardInputMode mode)
        {
            if (Keyboard.Mode == mode)
                return;
            if (mode == OnScreenKeyboardInputMode.Symbols)
            {
                Click("123／符號");
                return;
            }
            if (Keyboard.Mode == OnScreenKeyboardInputMode.Symbols)
                Click("ABC");
            if (Keyboard.Mode != mode)
                Click(Keyboard.Mode == OnScreenKeyboardInputMode.ChineseZhuyin ? "中／切換" : "英／切換");
        }
    }

    private static void Run(Action<Fixture> action)
    {
        if (!OperatingSystem.IsWindows())
            return;

        void Execute()
        {
            var dir = Path.Combine(Path.GetTempPath(), "VzKeyboardModeTest", Guid.NewGuid().ToString("N"));
            OnScreenKeyboardService? service = null;
            Window? host = null;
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

                var text = new TextBox { Width = 300 };
                var other = new TextBox { Width = 300 };
                var numeric = new TextBox { Width = 100 };
                var combo = new ComboBox
                {
                    IsEditable = true,
                    Width = 300,
                    Style = (Style)theme[typeof(ComboBox)]
                };
                OnScreenKeyboardAssist.SetKind(text, "Text");
                OnScreenKeyboardAssist.SetKind(other, "Text");
                OnScreenKeyboardAssist.SetKind(numeric, "Numeric");
                OnScreenKeyboardAssist.SetKind(combo, "Text");

                var panel = new StackPanel();
                panel.Children.Add(text);
                panel.Children.Add(other);
                panel.Children.Add(numeric);
                panel.Children.Add(combo);
                host = new Window
                {
                    Content = panel,
                    Width = 400,
                    Height = 250,
                    Left = 20,
                    Top = 20,
                    ShowInTaskbar = false
                };
                host.Show();
                host.Activate();
                Keyboard.Focus(text);
                Pump();

                service = new OnScreenKeyboardService(new StudioPreferencesService(dir));
                action(new Fixture
                {
                    Service = service,
                    Text = text,
                    OtherText = other,
                    Numeric = numeric,
                    Combo = combo
                });
            }
            finally
            {
                service?.Stop();
                host?.Close();
                try { Directory.Delete(dir, true); } catch (IOException) { }
            }
        }

        // WPF Application 只能屬於建立它的執行緒，沿用同一個 Dispatcher 避免跨執行緒存取。
        var existing = Application.Current?.Dispatcher;
        if (existing is not null && !existing.HasShutdownStarted && !existing.HasShutdownFinished)
        {
            existing.Invoke(Execute);
            return;
        }

        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { Execute(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(60)))
            throw new TimeoutException("螢幕鍵盤模式 WPF 測試逾時。");
        if (error is not null)
            throw new InvalidOperationException("螢幕鍵盤模式 WPF 測試失敗。", error);
    }
}
