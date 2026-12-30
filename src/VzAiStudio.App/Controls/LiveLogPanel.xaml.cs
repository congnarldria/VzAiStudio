using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Controls;

/// <summary>
/// 主視窗下方的即時記錄面板。
/// 開啟時從 studio.log 載入最近約 2,000 列，之後改訂閱記憶體緩衝區；
/// 以計時器批次更新畫面，關閉時停止 UI 更新。
/// </summary>
public partial class LiveLogPanel : UserControl
{
    private readonly ObservableCollection<StudioLogLiveLine> _visible = new();
    private readonly StudioLogLiveBuffer _buffer = new();
    private readonly List<StudioLogLiveLine> _pending = new();
    private readonly object _pendingGate = new();
    private readonly DispatcherTimer _batchTimer;

    private StudioLogService? _log;
    private IDisposable? _subscription;
    private ScrollViewer? _scrollViewer;
    private bool _uiActive;
    private bool _autoScroll = true;
    private bool _suppressLevelEvents;
    private bool _scrollHooked;
    private bool _capturingOpen;
    private long _appliedSequence;
    private List<StudioLogLiveLine>? _openQueue;

    public LiveLogPanel()
    {
        InitializeComponent();
        LogList.ItemsSource = _visible;
        _batchTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(StudioLogLiveLimits.UiBatchMilliseconds)
        };
        _batchTimer.Tick += (_, _) => FlushPending();
        Loaded += OnLoaded;
        Unloaded += (_, _) => StopLiveUpdates();
        ResumeScrollButton.Visibility = Visibility.Collapsed;
    }

    /// <summary>使用者按「關閉」時通知主視窗收合面板。</summary>
    public event Action? RequestClose;

    /// <summary>綁定記錄服務。可在主視窗建構完成後呼叫一次。</summary>
    public void Attach(StudioLogService log)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>面板顯示時載入歷史並開始接收即時列。</summary>
    public void StartLiveUpdates()
    {
        if (_log is null)
            return;

        StopLiveUpdates();
        _uiActive = true;
        _autoScroll = true;
        ResumeScrollButton.Visibility = Visibility.Collapsed;

        _openQueue = new List<StudioLogLiveLine>();
        _capturingOpen = true;
        _subscription = _log.LiveBuffer.Subscribe(line =>
        {
            lock (_pendingGate)
            {
                if (!_uiActive)
                    return;
                if (_capturingOpen)
                    _openQueue?.Add(line);
                else
                    _pending.Add(line);
            }
        });

        var (history, sequence) = _log.ReadRecentForLiveView(StudioLogLiveLimits.OpenLoadCount);
        _appliedSequence = sequence;
        _buffer.Reset(history);
        ApplyCurrentFilterToUi();

        lock (_pendingGate)
        {
            _pending.Clear();
            if (_openQueue is not null)
            {
                foreach (var line in _openQueue)
                {
                    if (line.Sequence > _appliedSequence)
                        _pending.Add(line);
                }
            }
            _openQueue = null;
            _capturingOpen = false;
        }

        _batchTimer.Start();
        FlushPending();
        HookScrollViewer();
        ScrollToEndIfNeeded();
    }

    /// <summary>面板關閉時停止計時器與訂閱，避免背景訊息持續改 UI。</summary>
    public void StopLiveUpdates()
    {
        _uiActive = false;
        _batchTimer.Stop();
        _subscription?.Dispose();
        _subscription = null;
        lock (_pendingGate)
            _pending.Clear();
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => HookScrollViewer();

    private void HookScrollViewer()
    {
        if (_scrollHooked)
            return;
        _scrollViewer = FindScrollViewer(LogList);
        if (_scrollViewer is null)
            return;
        _scrollViewer.ScrollChanged += OnScrollChanged;
        _scrollHooked = true;
    }

    private void FlushPending()
    {
        if (!_uiActive)
            return;

        List<StudioLogLiveLine> batch;
        lock (_pendingGate)
        {
            if (_pending.Count == 0)
            {
                UpdateCountText();
                return;
            }

            batch = new List<StudioLogLiveLine>(_pending.Count);
            foreach (var line in _pending)
            {
                if (line.Sequence > _appliedSequence)
                    batch.Add(line);
            }
            _pending.Clear();
        }

        if (batch.Count == 0)
            return;

        foreach (var line in batch)
        {
            _appliedSequence = Math.Max(_appliedSequence, line.Sequence);
            _buffer.Append(line);
            if (_buffer.Matches(line))
                _visible.Add(line);
        }

        TrimVisibleToLimit();
        UpdateCountText();
        ScrollToEndIfNeeded();
    }

    private void ApplyCurrentFilterToUi()
    {
        ApplyLevelFilterFromUi();
        _buffer.SetKeyword(SearchBox.Text);
        var lines = _buffer.GetVisibleLines();
        _visible.Clear();
        foreach (var line in lines)
            _visible.Add(line);
        UpdateCountText();
        ScrollToEndIfNeeded();
    }

    private void ApplyLevelFilterFromUi()
    {
        if (LevelAllBox.IsChecked == true)
        {
            _buffer.SetLevelFilter(new[] { "全部" });
            return;
        }

        var levels = new List<string>();
        if (LevelDebugBox.IsChecked == true) levels.Add("除錯");
        if (LevelInfoBox.IsChecked == true) levels.Add("資訊");
        if (LevelWarnBox.IsChecked == true) levels.Add("警告");
        if (LevelErrorBox.IsChecked == true) levels.Add("錯誤");
        if (LevelBindingBox.IsChecked == true) levels.Add("BINDING_ERROR");
        _buffer.SetLevelFilter(levels);
    }

    private void TrimVisibleToLimit()
    {
        int extra = _visible.Count - _buffer.DisplayLimit;
        if (extra <= 0)
            return;
        for (int i = 0; i < extra; i++)
            _visible.RemoveAt(0);
    }

    private void UpdateCountText()
    {
        CountText.Text = $"顯示 {_visible.Count} 列／來源 {_buffer.SourceCount} 列";
    }

    private void OnLevelFilterChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressLevelEvents || !IsLoaded)
            return;

        _suppressLevelEvents = true;
        try
        {
            if (ReferenceEquals(sender, LevelAllBox))
            {
                bool all = LevelAllBox.IsChecked == true;
                LevelDebugBox.IsChecked = all;
                LevelInfoBox.IsChecked = all;
                LevelWarnBox.IsChecked = all;
                LevelErrorBox.IsChecked = all;
                LevelBindingBox.IsChecked = all;
            }
            else
            {
                bool all = LevelDebugBox.IsChecked == true
                    && LevelInfoBox.IsChecked == true
                    && LevelWarnBox.IsChecked == true
                    && LevelErrorBox.IsChecked == true
                    && LevelBindingBox.IsChecked == true;
                LevelAllBox.IsChecked = all;
            }
        }
        finally
        {
            _suppressLevelEvents = false;
        }

        if (_uiActive)
            ApplyCurrentFilterToUi();
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_uiActive)
            ApplyCurrentFilterToUi();
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        var selected = LogList.SelectedItems.Cast<StudioLogLiveLine>().ToList();
        if (selected.Count == 0)
            selected = _visible.ToList();
        var text = StudioLogLiveBuffer.FormatCopyText(selected);
        if (string.IsNullOrEmpty(text))
            return;
        try { Clipboard.SetText(text); }
        catch
        {
            // 剪貼簿失敗不影響主程式。
        }
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        _buffer.ClearScreen();
        _visible.Clear();
        lock (_pendingGate)
            _pending.Clear();
        UpdateCountText();
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        if (_log is null)
            return;
        try
        {
            Directory.CreateDirectory(_log.DirectoryPath);
            Process.Start(new ProcessStartInfo(_log.DirectoryPath) { UseShellExecute = true });
        }
        catch
        {
            // 開啟資料夾失敗不影響主程式。
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => RequestClose?.Invoke();

    private void OnResumeScrollClick(object sender, RoutedEventArgs e)
    {
        _autoScroll = true;
        ResumeScrollButton.Visibility = Visibility.Collapsed;
        ScrollToEndIfNeeded();
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_scrollViewer is null)
            return;

        // 使用者往上捲時暫停自動捲動；仍停在底部則維持自動捲動。
        if (e.VerticalChange < 0 && !IsNearBottom(_scrollViewer))
        {
            _autoScroll = false;
            ResumeScrollButton.Visibility = Visibility.Visible;
            return;
        }

        if (IsNearBottom(_scrollViewer))
        {
            _autoScroll = true;
            ResumeScrollButton.Visibility = Visibility.Collapsed;
        }
    }

    private void ScrollToEndIfNeeded()
    {
        if (!_autoScroll || _visible.Count == 0)
            return;
        LogList.ScrollIntoView(_visible[^1]);
    }

    private static bool IsNearBottom(ScrollViewer viewer) =>
        viewer.ScrollableHeight <= 0 || viewer.VerticalOffset >= viewer.ScrollableHeight - 2.0;

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer viewer)
            return viewer;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var found = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
            if (found is not null)
                return found;
        }
        return null;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
        {
            OnCopyClick(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }
}
