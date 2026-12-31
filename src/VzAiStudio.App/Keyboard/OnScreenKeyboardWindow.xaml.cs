using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using VzAiStudio.Core.Keyboard;

namespace VzAiStudio.App.ScreenKeyboard;

/// <summary>
/// 不搶焦點的深色螢幕鍵盤。數字欄顯示數字鍵盤，文字欄顯示可切中／英／符號的全鍵盤。
/// </summary>
public partial class OnScreenKeyboardWindow : Window
{
    private const int GwlExstyle = -20;
    private const int WsExNoactivate = 0x08000000;
    private const int WsExToolwindow = 0x00000080;
    private const int WmMouseactivate = 0x0021;
    private const int MaNoactivate = 3;

    private readonly OnScreenKeyboardService _service;
    private OnScreenKeyboardKind _kind = OnScreenKeyboardKind.Full;
    private OnScreenKeyboardInputMode _mode = OnScreenKeyboardInputMode.English;
    private bool _shift;

    public OnScreenKeyboardWindow(OnScreenKeyboardService service)
    {
        _service = service;
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
    }

    public OnScreenKeyboardKind Kind => _kind;
    public OnScreenKeyboardInputMode Mode => _mode;

    public void ShowFor(OnScreenKeyboardKind kind, OnScreenKeyboardInputMode defaultMode, bool zhuyinAvailable, string? zhuyinError)
    {
        _kind = kind;
        _shift = false;
        if (kind == OnScreenKeyboardKind.Numeric)
        {
            _mode = OnScreenKeyboardInputMode.English;
            TitleText.Text = "數字鍵盤";
            HintText.Visibility = Visibility.Collapsed;
        }
        else
        {
            _mode = defaultMode;
            TitleText.Text = "螢幕鍵盤";
            ApplyZhuyinHint(zhuyinAvailable, zhuyinError);
        }

        RebuildKeys(zhuyinAvailable);
        if (!IsVisible)
            Show();
    }

    /// <summary>把鍵盤限制在目前工作區內，避免 1600×900 或 120% 縮放時被裁切或覆蓋輸入欄。</summary>
    public void ConstrainToWorkArea(double workWidth, double workHeight)
    {
        RootBorder.LayoutTransform = Transform.Identity;
        MaxWidth = Math.Max(280, workWidth - 16);
        MaxHeight = Math.Max(240, workHeight - 16);
        HintText.MaxWidth = Math.Max(260, Math.Min(640, MaxWidth - 28));
        UpdateLayout();

        var naturalW = Math.Max(DesiredSize.Width, ActualWidth);
        var naturalH = Math.Max(DesiredSize.Height, ActualHeight);
        if (naturalW <= 1 || naturalH <= 1)
            return;

        var withHint = HintText.Visibility == Visibility.Visible;
        var target = OnScreenKeyboardPolicy.EstimateKeyboardSize(_kind, workWidth, workHeight, withHint);
        var fitted = OnScreenKeyboardPolicy.FitKeyboardToWorkArea(
            naturalW, naturalH, workWidth, workHeight);
        var maxW = Math.Min(target.Width, fitted.Width);
        var maxH = Math.Min(target.Height, fitted.Height);
        var scale = Math.Min(1.0, Math.Min(maxW / naturalW, maxH / naturalH));
        if (scale < 0.999)
            RootBorder.LayoutTransform = new ScaleTransform(scale, scale);
        UpdateLayout();
    }

    public void SetHint(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            HintText.Visibility = Visibility.Collapsed;
            HintText.Text = "";
            return;
        }

        HintText.Text = message;
        HintText.Visibility = Visibility.Visible;
    }

    private void ApplyZhuyinHint(bool zhuyinAvailable, string? zhuyinError)
    {
        if (_mode == OnScreenKeyboardInputMode.ChineseZhuyin && !zhuyinAvailable)
            SetHint(zhuyinError ?? WindowsBopomofoIme.MissingImeMessage);
        else if (_mode == OnScreenKeyboardInputMode.ChineseZhuyin)
            SetHint(OnScreenKeyboardEditingKeys.ZhuyinHint);
        else
            SetHint(null);
    }

    private void RebuildKeys(bool zhuyinAvailable)
    {
        KeysHost.Children.Clear();
        if (_kind == OnScreenKeyboardKind.Numeric)
        {
            BuildNumeric();
            return;
        }

        if (_mode == OnScreenKeyboardInputMode.Symbols)
            BuildSymbols();
        else if (_mode == OnScreenKeyboardInputMode.ChineseZhuyin)
            BuildZhuyin(zhuyinAvailable);
        else
            BuildEnglish();

        BuildFullFooter(zhuyinAvailable);
    }

    private void BuildNumeric()
    {
        AddRow(("7", () => _service.ApplyNumeric(NumericKeyboardKey.Digit7)),
            ("8", () => _service.ApplyNumeric(NumericKeyboardKey.Digit8)),
            ("9", () => _service.ApplyNumeric(NumericKeyboardKey.Digit9)));
        AddRow(("4", () => _service.ApplyNumeric(NumericKeyboardKey.Digit4)),
            ("5", () => _service.ApplyNumeric(NumericKeyboardKey.Digit5)),
            ("6", () => _service.ApplyNumeric(NumericKeyboardKey.Digit6)));
        AddRow(("1", () => _service.ApplyNumeric(NumericKeyboardKey.Digit1)),
            ("2", () => _service.ApplyNumeric(NumericKeyboardKey.Digit2)),
            ("3", () => _service.ApplyNumeric(NumericKeyboardKey.Digit3)));
        AddRow(("－", () => _service.ApplyNumeric(NumericKeyboardKey.Minus)),
            ("0", () => _service.ApplyNumeric(NumericKeyboardKey.Digit0)),
            ("．", () => _service.ApplyNumeric(NumericKeyboardKey.Decimal)));
        var actions = NewRow();
        actions.Children.Add(MakeBackspaceKey(() => _service.ApplyNumeric(NumericKeyboardKey.Backspace), 0));
        actions.Children.Add(MakeKey("清除", () => _service.ApplyNumeric(NumericKeyboardKey.Clear), 0));
        actions.Children.Add(MakeKey("完成", () => _service.FinishAndHide(), 0));
        KeysHost.Children.Add(actions);
    }

    private void BuildEnglish()
    {
        AddCharRow("1234567890");
        AddFullBackspace(true);
        AddCharRow(_shift ? "QWERTYUIOP" : "qwertyuiop");
        AddCharRow(_shift ? "ASDFGHJKL" : "asdfghjkl");
        AddCharRow(_shift ? "ZXCVBNM" : "zxcvbnm");
    }

    private void BuildZhuyin(bool available)
    {
        AddCandidateBar(available);
        var first = true;
        foreach (var row in ZhuyinDaqianLayout.Rows)
        {
            var panel = NewRow();
            foreach (var cap in row)
            {
                var captured = cap;
                panel.Children.Add(MakeKey(captured.Zhuyin, () =>
                {
                    if (!available)
                    {
                        SetHint(WindowsBopomofoIme.MissingImeMessage);
                        return;
                    }

                    _service.SendZhuyinKey(captured.VirtualKey);
                }, 52));
            }

            KeysHost.Children.Add(panel);
            if (first)
            {
                AddFullBackspace(available);
                first = false;
            }
        }

    }

    private void BuildSymbols()
    {
        AddCharRow("1234567890");
        AddFullBackspace(true);
        AddLiteralRow(["!", "@", "#", "$", "%", "^", "&", "*", "(", ")"]);
        AddLiteralRow(["-", "_", "=", "+", "[", "]", "{", "}", ";", ":"]);
        AddLiteralRow(["'", "\"", ",", ".", "/", "?", "\\", "|", "`", "~"]);
    }

    private void BuildFullFooter(bool zhuyinAvailable)
    {
        var langLabel = _mode == OnScreenKeyboardInputMode.ChineseZhuyin ? "中" : "英";
        var footerKeys = new List<(string Label, Action Click)>();
        if (_mode == OnScreenKeyboardInputMode.ChineseZhuyin)
        {
            footerKeys.Add(("一聲／轉換", () => SendZhuyinIfAvailable(zhuyinAvailable, 0x20)));
        }
        else
        {
            if (_mode == OnScreenKeyboardInputMode.English)
                footerKeys.Add(("Shift", ToggleShift));
            footerKeys.Add(("空白", () => _service.InsertText(" ")));
        }
        footerKeys.Add(("完成", () => _service.FinishAndHide()));
        footerKeys.Add((langLabel + "／切換", () =>
        {
            if (_mode == OnScreenKeyboardInputMode.ChineseZhuyin)
            {
                _mode = OnScreenKeyboardInputMode.English;
                _service.SwitchToEnglish();
            }
            else
            {
                _mode = OnScreenKeyboardInputMode.ChineseZhuyin;
                _service.SwitchToChinese();
            }

            ApplyZhuyinHint(zhuyinAvailable, WindowsBopomofoIme.MissingImeMessage);
            RebuildKeys(zhuyinAvailable);
        }));
        footerKeys.Add((_mode == OnScreenKeyboardInputMode.Symbols ? "ABC" : "123／符號", () =>
        {
            _mode = _mode == OnScreenKeyboardInputMode.Symbols
                ? OnScreenKeyboardInputMode.English
                : OnScreenKeyboardInputMode.Symbols;
            ApplyZhuyinHint(zhuyinAvailable, null);
            RebuildKeys(zhuyinAvailable);
        }));
        footerKeys.Add(("Esc", () => _service.FinishAndHide()));
        AddRow(footerKeys.ToArray());
    }

    private void AddCharRow(string chars)
    {
        var panel = NewRow();
        foreach (var ch in chars)
        {
            var captured = ch.ToString();
            panel.Children.Add(MakeKey(captured, () =>
            {
                _service.InsertText(captured);
                if (_shift)
                {
                    _shift = false;
                    RebuildKeys(true);
                }
            }, 52));
        }

        KeysHost.Children.Add(panel);
    }

    private void AddLiteralRow(string[] keys)
    {
        var panel = NewRow();
        foreach (var key in keys)
        {
            var captured = key;
            panel.Children.Add(MakeKey(captured, () => _service.InsertText(captured), 52));
        }

        KeysHost.Children.Add(panel);
    }

    private void AddRow(params (string Label, Action Click)[] keys)
    {
        var panel = NewRow();
        foreach (var key in keys)
        {
            var captured = key;
            panel.Children.Add(MakeKey(captured.Label, captured.Click, 0));
        }

        KeysHost.Children.Add(panel);
    }

    private static StackPanel NewRow() => new()
    {
        Orientation = Orientation.Horizontal,
        HorizontalAlignment = HorizontalAlignment.Center,
        Margin = new Thickness(0, 0, 0, 6)
    };

    private Button MakeKey(string label, Action click, double minWidth)
    {
        var button = new Button
        {
            Content = label,
            MinWidth = minWidth > 0 ? minWidth : 88,
            MinHeight = 52,
            Margin = new Thickness(3),
            FontSize = label.Length <= 2 ? 20 : 14,
            Focusable = false,
            IsTabStop = false,
            Background = (Brush)FindResource("BgElevatedBrush"),
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            BorderBrush = (Brush)FindResource("BorderStrongBrush"),
            Padding = new Thickness(8, 4, 8, 4)
        };
        button.Click += (_, _) => click();
        return button;
    }

    private void ToggleShift()
    {
        _shift = !_shift;
        RebuildKeys(true);
    }

    private void OnDragBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
            return;
        if (e.OriginalSource is DependencyObject dep && IsInsideButton(dep))
            return;
        DragMove();
        _service.OnWindowDragged();
    }

    private void OnCloseButtonClick(object sender, RoutedEventArgs e)
    {
        _service.FinishAndHide();
    }

    private static bool IsInsideButton(DependencyObject node)
    {
        var current = node;
        while (current is not null)
        {
            if (current is Button)
                return true;
            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var ex = GetWindowLong(hwnd, GwlExstyle);
        SetWindowLong(hwnd, GwlExstyle, ex | WsExNoactivate | WsExToolwindow);
        var source = HwndSource.FromHwnd(hwnd);
        source?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmMouseactivate)
        {
            handled = true;
            return new IntPtr(MaNoactivate);
        }

        return IntPtr.Zero;
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
