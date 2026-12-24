using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace VzAiStudio.App.Controls;

/// <summary>
/// VzAiStudio 吉祥物控制項：暖琥珀橘圓角六邊形加上兩顆深色膠囊眼。
/// 會監聽所在視窗的滑鼠移動，讓兩顆眼睛即時、平滑地朝滑鼠方向看；
/// 滑鼠離開視窗時回到正中直視，並在可見時偶爾自然眨眼。
/// 只使用純 2D 向量與輕量計時器，不依賴 GPU，CPU-only 環境也能正常運作。
/// </summary>
public partial class VzMascotIcon : UserControl
{
    /// <summary>眼睛最大位移（1024 座標系單位）。</summary>
    private const double MaxEyeOffset = 46.0;

    /// <summary>位移飽和距離：滑鼠離吉祥物中心約此距離（DIP）時，眼睛位移接近最大值。</summary>
    private const double SaturationDistance = 260.0;

    /// <summary>身體跟隨滑鼠左右方向的最大微傾斜角度。</summary>
    private const double MaxBodyTilt = 1.5;

    /// <summary>每影格的平滑追隨係數（越大越快跟上）。</summary>
    private const double LerpFactor = 0.28;

    private readonly DispatcherTimer _animationTimer;
    private readonly DispatcherTimer _blinkTimer;
    private readonly Random _random = new();

    private Window? _hostWindow;
    private double _targetX;
    private double _targetY;
    private double _currentX;
    private double _currentY;
    private double _blinkProgress = -1; // 小於 0 表示目前沒有在眨眼
    private DateTime _lastTick;

    public VzMascotIcon()
    {
        InitializeComponent();

        // 約 60fps 的輕量計時器；只在需要追隨或眨眼時啟動，靜止後自動停止，閒置不佔 CPU。
        _animationTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _animationTimer.Tick += OnAnimationTick;

        _blinkTimer = new DispatcherTimer();
        _blinkTimer.Tick += OnBlinkTimerTick;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachToWindow();
        UpdateBlinkTimerState();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // 卸載時解除所有事件與計時器，避免記憶體洩漏。
        DetachFromWindow();
        _animationTimer.Stop();
        _blinkTimer.Stop();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible)
        {
            _animationTimer.Stop();
            _blinkProgress = -1;
            SetBlinkScale(1);
        }

        UpdateBlinkTimerState();
    }

    private void AttachToWindow()
    {
        var window = Window.GetWindow(this);
        if (window is null || ReferenceEquals(window, _hostWindow))
            return;

        DetachFromWindow();
        _hostWindow = window;
        // 使用 Preview 事件，即使滑鼠停在其他控制項上也能收到移動通知。
        _hostWindow.PreviewMouseMove += OnHostPreviewMouseMove;
        _hostWindow.MouseLeave += OnHostMouseLeave;
    }

    private void DetachFromWindow()
    {
        if (_hostWindow is null)
            return;

        _hostWindow.PreviewMouseMove -= OnHostPreviewMouseMove;
        _hostWindow.MouseLeave -= OnHostMouseLeave;
        _hostWindow = null;
    }

    private void OnHostPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!IsVisible || !IsLoaded || ActualWidth <= 0 || ActualHeight <= 0)
            return;

        try
        {
            // 滑鼠相對吉祥物中心的方向向量（DIP）。
            var mouse = e.GetPosition(this);
            var dx = mouse.X - ActualWidth / 2;
            var dy = mouse.Y - ActualHeight / 2;
            var length = Math.Sqrt(dx * dx + dy * dy);
            if (length < 0.001)
            {
                SetTarget(0, 0);
                return;
            }

            // 平滑映射：len / (len + k)，近距離反應靈敏、遠距離逐漸飽和，並限制在安全範圍內。
            var magnitude = MaxEyeOffset * (length / (length + SaturationDistance * 0.35));
            magnitude = Math.Min(magnitude, MaxEyeOffset);

            // 控制項本身可能被 Viewbox 以外的配置縮放，位移以 1024 座標系表示，不受顯示尺寸影響。
            SetTarget(dx / length * magnitude, dy / length * magnitude);
        }
        catch (InvalidOperationException)
        {
            // 控制項尚未完成配置時忽略這次移動。
        }
    }

    private void OnHostMouseLeave(object sender, MouseEventArgs e)
    {
        // 滑鼠離開視窗：平滑回到正中直視。
        SetTarget(0, 0);
    }

    private void SetTarget(double x, double y)
    {
        _targetX = x;
        _targetY = y;
        StartAnimation();
    }

    private void StartAnimation()
    {
        if (!_animationTimer.IsEnabled && IsVisible)
        {
            _lastTick = DateTime.UtcNow;
            _animationTimer.Start();
        }
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        var dt = Math.Max(1, (now - _lastTick).TotalMilliseconds);
        _lastTick = now;
        // 依實際經過時間換算追隨比例，計時器偶爾延遲時速度仍一致。
        var factor = 1 - Math.Pow(1 - LerpFactor, dt / 16.0);

        _currentX += (_targetX - _currentX) * factor;
        _currentY += (_targetY - _currentY) * factor;

        var settled = Math.Abs(_targetX - _currentX) < 0.15 && Math.Abs(_targetY - _currentY) < 0.15;
        if (settled)
        {
            _currentX = _targetX;
            _currentY = _targetY;
        }

        LeftEyeShift.X = _currentX;
        LeftEyeShift.Y = _currentY;
        RightEyeShift.X = _currentX;
        RightEyeShift.Y = _currentY;

        // 身體跟著滑鼠左右方向極細微地傾斜（最多 ±1.5°）。
        BodyTilt.Angle = MaxBodyTilt * (_currentX / MaxEyeOffset);

        var blinking = UpdateBlink(dt);

        if (settled && !blinking)
            _animationTimer.Stop();
    }

    /// <summary>推進眨眼動畫；回傳目前是否仍在眨眼。</summary>
    private bool UpdateBlink(double dt)
    {
        if (_blinkProgress < 0)
            return false;

        const double blinkDurationMs = 180;
        _blinkProgress += dt / blinkDurationMs;
        if (_blinkProgress >= 1)
        {
            _blinkProgress = -1;
            SetBlinkScale(1);
            return false;
        }

        // 前半段收合、後半段張開，最低保留一點高度避免完全消失。
        var phase = _blinkProgress < 0.5 ? _blinkProgress * 2 : (1 - _blinkProgress) * 2;
        SetBlinkScale(1 - 0.9 * phase);
        return true;
    }

    private void SetBlinkScale(double scale)
    {
        LeftEyeBlink.ScaleY = scale;
        RightEyeBlink.ScaleY = scale;
    }

    private void OnBlinkTimerTick(object? sender, EventArgs e)
    {
        if (IsVisible && IsLoaded)
        {
            _blinkProgress = 0;
            StartAnimation();
        }

        ScheduleNextBlink();
    }

    private void ScheduleNextBlink()
    {
        // 每 4～7 秒自然眨一次眼。
        _blinkTimer.Interval = TimeSpan.FromMilliseconds(_random.Next(4000, 7001));
    }

    private void UpdateBlinkTimerState()
    {
        if (IsLoaded && IsVisible)
        {
            if (!_blinkTimer.IsEnabled)
            {
                ScheduleNextBlink();
                _blinkTimer.Start();
            }
        }
        else
        {
            _blinkTimer.Stop();
        }
    }
}
