using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using VzAiStudio.Core.Keyboard;
using VzAiStudio.Core.Models;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.ScreenKeyboard;

/// <summary>
/// 全域螢幕鍵盤：監聽所有視窗（含對話框）的輸入焦點，自動彈出或收起。
/// 不修改各欄位版面，也不在標註畫布繪圖時彈出。
/// </summary>
public sealed class OnScreenKeyboardService
{
    private static OnScreenKeyboardService? _current;
    private readonly StudioPreferencesService _preferences;
    private readonly Dispatcher _dispatcher;
    private OnScreenKeyboardWindow? _window;
    private FrameworkElement? _target;
    private bool _suppressUntilBlur;
    private bool _started;
    private bool _stopped;
    private Point? _lastAutoPosition;
    private Point? _detachedPosition;
    private StudioPreferencesDocument _settings = new();
    private readonly IZhuyinImeBackend _ime;

    public OnScreenKeyboardService(StudioPreferencesService preferences)
        : this(preferences, WindowsZhuyinImeBackend.Instance)
    {
    }

    /// <summary>測試用：注入不碰系統輸入法的實作，避免測試切換整台電腦的鍵盤配置。</summary>
    internal OnScreenKeyboardService(StudioPreferencesService preferences, IZhuyinImeBackend ime)
    {
        _preferences = preferences;
        _ime = ime;
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
    }

    public static OnScreenKeyboardService? Current => _current;

    public static void Start(StudioPreferencesService preferences)
    {
        if (_current is not null)
            return;
        _current = new OnScreenKeyboardService(preferences);
        _current.Attach();
    }

    /// <summary>主視窗真正關閉時，銷毀隱藏或顯示中的螢幕鍵盤，避免程式殘留。</summary>
    public void Stop()
    {
        if (_stopped)
            return;
        _stopped = true;

        // EventManager 類別處理常式無法逐一移除，改由 _stopped 阻止延後事件重開鍵盤。
        var window = _window;
        _window = null;
        _target = null;
        window?.Close();
    }

    public void ReloadSettings()
    {
        if (_stopped)
            return;
        _settings = _preferences.LoadPreferences();
        if (!_settings.OnScreenKeyboardAutoShow)
            HideKeyboard();
    }

    public void ApplyNumeric(NumericKeyboardKey key)
    {
        if (key == NumericKeyboardKey.Done)
        {
            FinishAndHide();
            return;
        }

        if (!TryReadTarget(out var state, out var writer))
            return;
        var next = NumericKeyboardEditor.Apply(state, key);
        writer(next);
    }

    public void InsertText(string text)
    {
        if (!TryReadTarget(out var state, out var writer))
            return;
        writer(TextKeyboardEditor.Insert(state, text));
    }

    public void BackspaceText()
    {
        if (!TryReadTarget(out var state, out var writer))
            return;
        writer(TextKeyboardEditor.Backspace(state));
    }

    public void SendZhuyinKey(ushort virtualKey)
    {
        if (_stopped || _target is null ||
            !OnScreenKeyboardPolicy.ShouldShow(true, CreateFocusSnapshot(_target)))
            return;
        EnsureTargetFocused();
        var hwnd = GetTargetHwnd();
        if (!_ime.TryActivate(hwnd, out var error))
        {
            _window?.SetHint(error);
            return;
        }

        _ime.SendVirtualKey(virtualKey);
    }

    public void SwitchToChinese()
    {
        EnsureTargetFocused();
        if (_target is not null)
        {
            InputMethod.SetIsInputMethodEnabled(_target, true);
            InputMethod.SetPreferredImeState(_target, InputMethodState.On);
            InputMethod.SetPreferredImeConversionMode(_target, ImeConversionModeValues.Native);
        }

        var hwnd = GetTargetHwnd();
        if (!_ime.TryActivate(hwnd, out var error))
            _window?.SetHint(error);
    }

    public void SwitchToEnglish()
    {
        if (_target is not null)
            InputMethod.SetPreferredImeState(_target, InputMethodState.Off);
        // 只通知輸入欄所在的視窗切換語言，不可送到其他程式的前景視窗。
        _ime.ActivateEnglish(GetTargetHwnd());
        EnsureTargetFocused();
    }

    public void FinishAndHide()
    {
        CommitTarget();
        _suppressUntilBlur = true;
        HideKeyboard();
        if (_target is TextBox box)
            Keyboard.ClearFocus();
        else if (_target is not null)
            Keyboard.ClearFocus();
    }

    private void Attach()
    {
        if (_started)
            return;
        _started = true;
        ReloadSettings();

        EventManager.RegisterClassHandler(
            typeof(UIElement),
            Keyboard.GotKeyboardFocusEvent,
            new KeyboardFocusChangedEventHandler(OnGotKeyboardFocus),
            true);
        EventManager.RegisterClassHandler(
            typeof(UIElement),
            Keyboard.LostKeyboardFocusEvent,
            new KeyboardFocusChangedEventHandler(OnLostKeyboardFocus),
            true);
        EventManager.RegisterClassHandler(
            typeof(UIElement),
            Keyboard.PreviewKeyDownEvent,
            new KeyEventHandler(OnPreviewKeyDown),
            true);
        EventManager.RegisterClassHandler(
            typeof(Window),
            UIElement.PreviewMouseDownEvent,
            new MouseButtonEventHandler(OnWindowPreviewMouseDown),
            true);
    }

    private void OnGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_stopped)
            return;
        var focused = e.NewFocus as DependencyObject;
        if (IsKeyboardElement(focused))
            return;

        var input = FindTextInput(focused);
        if (input is null)
            return;

        _suppressUntilBlur = false;
        ShowFor(input);
    }

    private void OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_stopped)
            return;
        _dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (_stopped)
                return;
            var focused = Keyboard.FocusedElement as DependencyObject;
            if (IsKeyboardElement(focused))
                return;

            var input = FindTextInput(focused);
            var snapshot = input is not null
                ? CreateFocusSnapshot(input)
                : new OnScreenKeyboardFocusSnapshot { IsNonInputSurface = true };

            if (OnScreenKeyboardPolicy.ShouldHideAfterFocusChange(snapshot))
            {
                _suppressUntilBlur = false;
                HideKeyboard();
            }
            else if (input is not null)
            {
                ShowFor(input);
            }
        });
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_window is not { IsVisible: true })
            return;
        if (FindTextInput(e.OriginalSource as DependencyObject) is null &&
            FindTextInput(Keyboard.FocusedElement as DependencyObject) is null)
        {
            return;
        }

        if (e.Key == Key.Escape && OnScreenKeyboardPolicy.ShouldHideOnEscape())
        {
            FinishAndHide();
            return;
        }

        if (e.Key == Key.Enter)
        {
            var input = FindTextInput(Keyboard.FocusedElement as DependencyObject);
            var acceptsReturn = input is TextBox tb && tb.AcceptsReturn;
            if (OnScreenKeyboardPolicy.ShouldHideOnEnter(acceptsReturn))
                FinishAndHide();
        }
    }

    private void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_window is not { IsVisible: true })
            return;
        if (sender is OnScreenKeyboardWindow)
            return;

        var source = e.OriginalSource as DependencyObject;
        if (IsKeyboardElement(source))
            return;
        if (FindTextInput(source) is not null)
            return;

        _suppressUntilBlur = false;
        HideKeyboard();
    }

    private void ShowFor(FrameworkElement input)
    {
        if (_stopped)
            return;
        ReloadSettings();
        var snapshot = CreateFocusSnapshot(input);
        if (_suppressUntilBlur)
            return;
        if (!OnScreenKeyboardPolicy.ShouldShow(_settings.OnScreenKeyboardAutoShow, snapshot))
        {
            HideKeyboard();
            return;
        }

        _window ??= new OnScreenKeyboardWindow(this);
        var kind = OnScreenKeyboardPolicy.ClassifyField(Describe(input));

        // 拖曳或點擊鍵盤後，焦點會回到原本的輸入欄。這不是新的輸入工作階段，
        // 不可重設模式、Shift，也不需重新檢查或切換輸入法。
        if (OnScreenKeyboardPolicy.ShouldPreserveInputMode(
                _window.IsVisible,
                IsSameTarget(_target, input),
                _window.Kind,
                kind))
        {
            PlaceNearTarget();
            EnsureTargetFocused();
            return;
        }

        _target = input;
        var zhuyinOk = _ime.IsAvailable();
        var mode = OnScreenKeyboardLanguages.ToInputMode(_settings.OnScreenKeyboardDefaultLanguage);
        _window.ShowFor(kind, mode, zhuyinOk, zhuyinOk ? null : WindowsBopomofoIme.MissingImeMessage);
        if (kind == OnScreenKeyboardKind.Full && mode == OnScreenKeyboardInputMode.ChineseZhuyin && zhuyinOk)
            SwitchToChinese();
        else if (kind == OnScreenKeyboardKind.Full)
            SwitchToEnglish();

        PlaceNearTarget();
        _dispatcher.BeginInvoke(DispatcherPriority.Loaded, PlaceNearTarget);
        EnsureTargetFocused();
    }

    private void HideKeyboard()
    {
        if (_window is { IsVisible: true })
            _window.Hide();
        _target = null;
    }

    private static bool IsSameTarget(FrameworkElement? previous, FrameworkElement next)
    {
        if (previous is null)
            return false;
        if (ReferenceEquals(previous, next))
            return true;
        // 可編輯 ComboBox 輸入後，_target 會改成內部 TextBox，但焦點事件仍以外部 ComboBox 表示。
        static FrameworkElement Normalize(FrameworkElement element) =>
            element is TextBox && FindParentComboBox(element) is ComboBox owner ? owner : element;
        return ReferenceEquals(Normalize(previous), Normalize(next));
    }

    private void PlaceNearTarget()
    {
        if (_window is null || _target is null)
            return;
        if (!_target.IsVisible)
            return;

        _window.UpdateLayout();
        var topLeft = _target.PointToScreen(new Point(0, 0));
        var bottomRight = _target.PointToScreen(new Point(_target.ActualWidth, _target.ActualHeight));
        var source = PresentationSource.FromVisual(_target);
        var transform = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var fieldLt = transform.Transform(topLeft);
        var fieldRb = transform.Transform(bottomRight);

        var work = GetTargetWorkAreaDip(transform);
        _window.ConstrainToWorkArea(work.Width, work.Height);
        _window.UpdateLayout();

        var keyboardWidth = Math.Max(_window.ActualWidth, _window.DesiredSize.Width);
        var keyboardHeight = Math.Max(_window.ActualHeight, _window.DesiredSize.Height);
        var fitted = OnScreenKeyboardPolicy.FitKeyboardToWorkArea(
            keyboardWidth, keyboardHeight, work.Width, work.Height);
        var placed = OnScreenKeyboardPolicy.PlaceNearField(
            fieldLt.X,
            fieldLt.Y,
            Math.Max(1, fieldRb.X - fieldLt.X),
            Math.Max(1, fieldRb.Y - fieldLt.Y),
            fitted.Width,
            fitted.Height,
            work.Left,
            work.Top,
            work.Width,
            work.Height);
        if (_detachedPosition is { } detached)
        {
            var maxLeft = Math.Max(work.Left, work.Left + work.Width - fitted.Width);
            var maxTop = Math.Max(work.Top, work.Top + work.Height - fitted.Height);
            _window.Left = Math.Clamp(detached.X, work.Left, maxLeft);
            _window.Top = Math.Clamp(detached.Y, work.Top, maxTop);
            _detachedPosition = ReadWindowPosition(_window);
            _lastAutoPosition = new Point(placed.Left, placed.Top);
            return;
        }

        _window.Left = placed.Left;
        _window.Top = placed.Top;
        // WPF 會把 Left／Top 對齊裝置像素；自動定位點必須跟實際視窗位置一致，否則拖曳黏回會差不到 1 DIP。
        _lastAutoPosition = ReadWindowPosition(_window);
    }

    private static Point ReadWindowPosition(Window window) => new(window.Left, window.Top);

    public void OnWindowDragged()
    {
        if (_window is null)
            return;
        var source = PresentationSource.FromVisual(_window);
        var transform = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var work = GetTargetWorkAreaDip(transform);
        var kbW = Math.Max(_window.ActualWidth, _window.DesiredSize.Width);
        var kbH = Math.Max(_window.ActualHeight, _window.DesiredSize.Height);
        var auto = _lastAutoPosition ?? new Point(_window.Left, _window.Top);
        var resolved = OnScreenKeyboardPolicy.ResolveDraggedPosition(
            _window.Left,
            _window.Top,
            auto.X,
            auto.Y,
            kbW,
            kbH,
            work.Left,
            work.Top,
            work.Width,
            work.Height);
        _window.Left = resolved.Left;
        _window.Top = resolved.Top;
        var actual = ReadWindowPosition(_window);
        _detachedPosition = resolved.Detached ? actual : null;
        if (!resolved.Detached)
            _lastAutoPosition = actual;
    }

    /// <summary>取得輸入欄所在螢幕的工作區（DIP），涵蓋 100%／120% 縮放與多螢幕。</summary>
    private Rect GetTargetWorkAreaDip(Matrix transformFromDevice)
    {
        try
        {
            var hwnd = GetTargetHwnd();
            if (hwnd != IntPtr.Zero)
            {
                var monitor = MonitorFromWindow(hwnd, 2);
                var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
                {
                    var lt = transformFromDevice.Transform(new Point(info.rcWork.Left, info.rcWork.Top));
                    var rb = transformFromDevice.Transform(new Point(info.rcWork.Right, info.rcWork.Bottom));
                    return new Rect(lt, rb);
                }
            }
        }
        catch
        {
            // 取不到螢幕資訊時退回主螢幕工作區。
        }

        return SystemParameters.WorkArea;
    }

    private bool TryReadTarget(out NumericEditState state, out Action<NumericEditState> writer)
    {
        state = new NumericEditState();
        writer = _ => { };
        if (_stopped || _target is null ||
            !OnScreenKeyboardPolicy.ShouldShow(true, CreateFocusSnapshot(_target)))
            return false;
        EnsureTargetFocused();
        if (_target is TextBox textBox)
        {
            state = new NumericEditState
            {
                Text = textBox.Text ?? "",
                CaretIndex = textBox.CaretIndex,
                SelectionStart = textBox.SelectionStart,
                SelectionLength = textBox.SelectionLength
            };
            writer = next =>
            {
                textBox.Text = next.Text;
                textBox.CaretIndex = Math.Clamp(next.CaretIndex, 0, textBox.Text.Length);
                textBox.SelectionStart = Math.Clamp(next.SelectionStart, 0, textBox.Text.Length);
                textBox.SelectionLength = Math.Clamp(next.SelectionLength, 0, textBox.Text.Length - textBox.SelectionStart);
                textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            };
            return true;
        }

        if (_target is PasswordBox password)
        {
            state = new NumericEditState
            {
                Text = password.Password ?? "",
                CaretIndex = (password.Password ?? "").Length,
                SelectionStart = (password.Password ?? "").Length
            };
            writer = next => password.Password = next.Text;
            return true;
        }

        if (_target is ComboBox combo && combo.IsEditable)
        {
            var inner = FindEditableTextBox(combo);
            if (inner is not null)
            {
                _target = inner;
                return TryReadTarget(out state, out writer);
            }

            state = new NumericEditState
            {
                Text = combo.Text ?? "",
                CaretIndex = (combo.Text ?? "").Length,
                SelectionStart = (combo.Text ?? "").Length
            };
            writer = next => combo.Text = next.Text;
            return true;
        }

        return false;
    }

    private void CommitTarget()
    {
        if (_target is TextBox textBox)
            textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        else if (_target is ComboBox combo)
            combo.GetBindingExpression(ComboBox.TextProperty)?.UpdateSource();
    }

    private void EnsureTargetFocused()
    {
        if (_target is null)
            return;
        if (!_target.IsKeyboardFocusWithin)
            _target.Focus();
    }

    private IntPtr GetTargetHwnd()
    {
        if (_target is null)
            return IntPtr.Zero;
        var window = Window.GetWindow(_target);
        return window is null ? IntPtr.Zero : new WindowInteropHelper(window).Handle;
    }

    private static OnScreenKeyboardFieldDescriptor Describe(FrameworkElement input)
    {
        string? path = null;
        string? clr = null;
        string? text = null;
        var acceptsReturn = false;
        var isPassword = input is PasswordBox;
        var isCombo = input is ComboBox combo && combo.IsEditable;
        double width = input.ActualWidth > 0 ? input.ActualWidth : input.Width;

        if (input is TextBox textBox)
        {
            text = textBox.Text;
            acceptsReturn = textBox.AcceptsReturn;
            var binding = textBox.GetBindingExpression(TextBox.TextProperty);
            path = binding?.ParentBinding?.Path?.Path;
            clr = ResolveBoundTypeName(binding);

            // 可編輯 ComboBox 內建輸入框通常沒有自己的 ToolTip／名稱，改讀外層 ComboBox。
            if (FindParentComboBox(textBox) is ComboBox owner)
            {
                path ??= owner.GetBindingExpression(ComboBox.TextProperty)?.ParentBinding?.Path?.Path;
                clr ??= ResolveBoundTypeName(owner.GetBindingExpression(ComboBox.TextProperty));
                input = owner;
                width = owner.ActualWidth > 0 ? owner.ActualWidth : owner.Width;
                isCombo = owner.IsEditable;
                text = string.IsNullOrEmpty(text) ? owner.Text : text;
            }
        }
        else if (input is ComboBox comboBox)
        {
            text = comboBox.Text;
            var binding = comboBox.GetBindingExpression(ComboBox.TextProperty);
            path = binding?.ParentBinding?.Path?.Path;
            clr = ResolveBoundTypeName(binding);
        }
        else if (input is PasswordBox password)
        {
            text = password.Password;
        }

        return new OnScreenKeyboardFieldDescriptor
        {
            AttachedKind = OnScreenKeyboardAssist.GetKind(input),
            BindingPath = path,
            BoundClrTypeName = clr,
            ToolTip = input.ToolTip as string,
            Name = input.Name,
            Text = text,
            Width = double.IsNaN(width) ? 0 : width,
            AcceptsReturn = acceptsReturn,
            IsPassword = isPassword,
            IsEditableComboBox = isCombo
        };
    }

    private static string? ResolveBoundTypeName(System.Windows.Data.BindingExpression? binding)
    {
        if (binding?.ResolvedSource is null || string.IsNullOrWhiteSpace(binding.ResolvedSourcePropertyName))
            return null;

        var source = binding.ResolvedSource;
        var name = binding.ResolvedSourcePropertyName;
        var prop = source.GetType().GetProperty(name);
        if (prop is null)
            return null;
        var type = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
        return type.Name;
    }

    private static OnScreenKeyboardFocusSnapshot CreateFocusSnapshot(FrameworkElement input)
    {
        var combo = input as ComboBox ?? FindParentComboBox(input);
        return new OnScreenKeyboardFocusSnapshot
        {
            IsTextInput = true,
            IsReadOnlyOrDisabled = IsReadOnlyOrDisabled(input),
            IsOnScreenKeyboard = false,
            IsNonInputSurface = false,
            IsComboBox = combo is not null,
            ComboBoxIsEditable = combo?.IsEditable == true,
            ComboBoxIsReadOnly = combo?.IsReadOnly == true,
            SuppressAutoShow = OnScreenKeyboardAssist.GetSuppressAutoShow(input) ||
                               (combo is not null && OnScreenKeyboardAssist.GetSuppressAutoShow(combo))
        };
    }

    private static FrameworkElement? FindTextInput(DependencyObject? node)
    {
        while (node is not null)
        {
            if (OnScreenKeyboardAssist.GetSuppressAutoShow(node))
                return null;

            if (node is TextBox textBox)
            {
                if (textBox.IsReadOnly)
                    return null;
                if (FindParentComboBox(textBox) is ComboBox owner)
                {
                    if (!owner.IsEditable || owner.IsReadOnly ||
                        OnScreenKeyboardAssist.GetSuppressAutoShow(owner))
                        return null;
                    return owner;
                }
                return textBox;
            }

            if (node is PasswordBox password)
                return password;

            if (node is ComboBox combo)
                return !IsReadOnlyOrDisabled(combo) ? combo : null;

            node = GetInputParent(node);
        }

        return null;
    }

    private static bool IsReadOnlyOrDisabled(FrameworkElement input)
    {
        if (!input.IsEnabled)
            return true;
        if (input is TextBox textBox)
        {
            if (textBox.IsReadOnly)
                return true;
            var owner = FindParentComboBox(textBox);
            return owner is not null && IsReadOnlyOrDisabled(owner);
        }
        if (input is ComboBox combo)
        {
            if (!combo.IsEditable || combo.IsReadOnly)
                return true;
            var inner = FindEditableTextBox(combo);
            return inner is not null && (inner.IsReadOnly || !inner.IsEnabled);
        }
        return false;
    }

    private static ComboBox? FindParentComboBox(DependencyObject? node)
    {
        node = node is null ? null : GetInputParent(node);
        while (node is not null)
        {
            if (node is ComboBox combo)
                return combo;
            node = GetInputParent(node);
        }

        return null;
    }

    private static DependencyObject? GetInputParent(DependencyObject node)
    {
        if (node is Visual or System.Windows.Media.Media3D.Visual3D)
        {
            var visual = VisualTreeHelper.GetParent(node);
            if (visual is not null)
                return visual;
        }
        if (node is FrameworkElement { TemplatedParent: not null } element)
            return element.TemplatedParent;
        return LogicalTreeHelper.GetParent(node);
    }

    private static TextBox? FindEditableTextBox(ComboBox combo)
    {
        combo.ApplyTemplate();
        return combo.Template?.FindName("PART_EditableTextBox", combo) as TextBox;
    }

    private static bool IsKeyboardElement(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is OnScreenKeyboardWindow)
                return true;
            node = VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node);
        }

        return false;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }
}
