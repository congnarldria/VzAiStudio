using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using VzAiStudio.Core.Hardware;

namespace VzAiStudio.App.ViewModels;

public sealed partial class MainViewModel
{
    private readonly HardwareUsageMonitor _hardwareUsage = HardwareUsageMonitor.Shared;
    private string _hardwareUsageRamText = "RAM …";
    private string _hardwareUsageVramText = "VRAM …";
    private string _hardwareUsageTooltip = "硬體使用狀態\n正在背景取樣。";
    private Brush _hardwareUsageRamBrush = Brushes.Transparent;
    private Brush _hardwareUsageVramBrush = Brushes.Transparent;
    private bool _hardwareUsageTabMode;
    private bool _hardwareUsageTabSelected;
    private bool _statusTabSelected = true;

    public ICommand ShowStatusBarStatusTabCommand { get; private set; } = null!;
    public ICommand ShowStatusBarHardwareTabCommand { get; private set; } = null!;

    /// <summary>狀態列 RAM 短文字。</summary>
    public string HardwareUsageRamText
    {
        get => _hardwareUsageRamText;
        private set => SetProperty(ref _hardwareUsageRamText, value);
    }

    /// <summary>狀態列 VRAM 短文字。</summary>
    public string HardwareUsageVramText
    {
        get => _hardwareUsageVramText;
        private set => SetProperty(ref _hardwareUsageVramText, value);
    }

    public string HardwareUsageTooltip
    {
        get => _hardwareUsageTooltip;
        private set => SetProperty(ref _hardwareUsageTooltip, value);
    }

    public Brush HardwareUsageRamBrush
    {
        get => _hardwareUsageRamBrush;
        private set => SetProperty(ref _hardwareUsageRamBrush, value);
    }

    public Brush HardwareUsageVramBrush
    {
        get => _hardwareUsageVramBrush;
        private set => SetProperty(ref _hardwareUsageVramBrush, value);
    }

    /// <summary>空間不夠時改用「狀態｜硬體使用狀態」頁籤。</summary>
    public bool HardwareUsageTabMode
    {
        get => _hardwareUsageTabMode;
        set
        {
            if (SetProperty(ref _hardwareUsageTabMode, value))
            {
                OnPropertyChanged(nameof(ShowStatusBarWideHardware));
                OnPropertyChanged(nameof(ShowStatusBarOriginalContent));
                OnPropertyChanged(nameof(ShowStatusBarHardwareTabContent));
            }
        }
    }

    public bool StatusTabSelected
    {
        get => _statusTabSelected;
        private set
        {
            if (SetProperty(ref _statusTabSelected, value))
            {
                OnPropertyChanged(nameof(ShowStatusBarOriginalContent));
                OnPropertyChanged(nameof(ShowStatusBarHardwareTabContent));
            }
        }
    }

    public bool HardwareUsageTabSelected
    {
        get => _hardwareUsageTabSelected;
        private set
        {
            if (SetProperty(ref _hardwareUsageTabSelected, value))
            {
                StatusTabSelected = !value;
                OnPropertyChanged(nameof(ShowStatusBarOriginalContent));
                OnPropertyChanged(nameof(ShowStatusBarHardwareTabContent));
            }
        }
    }

    public bool ShowStatusBarWideHardware => !HardwareUsageTabMode;
    public bool ShowStatusBarOriginalContent => !HardwareUsageTabMode || StatusTabSelected;
    public bool ShowStatusBarHardwareTabContent => HardwareUsageTabMode && HardwareUsageTabSelected;

    private void InitializeHardwareUsage()
    {
        ShowStatusBarStatusTabCommand = new RelayCommand(() =>
        {
            HardwareUsageTabSelected = false;
            StatusTabSelected = true;
        });
        ShowStatusBarHardwareTabCommand = new RelayCommand(() =>
        {
            StatusTabSelected = false;
            HardwareUsageTabSelected = true;
        });

        HardwareUsageRamBrush = ResolveBrush("TextSecondaryBrush");
        HardwareUsageVramBrush = ResolveBrush("TextSecondaryBrush");
        _hardwareUsage.LogSink = line =>
        {
            try { _session.Logs.Write("資訊", line); }
            catch { /* 日誌失敗不影響主流程 */ }
        };
        _hardwareUsage.Sampled += OnHardwareUsageSampled;
        _hardwareUsage.Start();
    }

    public void ShutdownHardwareUsage()
    {
        _hardwareUsage.Sampled -= OnHardwareUsageSampled;
        _hardwareUsage.Stop();
    }

    private void OnHardwareUsageSampled(HardwareUsageSnapshot sample)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            ApplyHardwareUsageSample(sample);
            return;
        }

        if (dispatcher.CheckAccess())
            ApplyHardwareUsageSample(sample);
        else
            dispatcher.BeginInvoke(() => ApplyHardwareUsageSample(sample));
    }

    private void ApplyHardwareUsageSample(HardwareUsageSnapshot sample)
    {
        HardwareUsageRamText = HardwareUsageFormatter.FormatRamShort(sample);
        HardwareUsageVramText = HardwareUsageFormatter.FormatVramShort(sample);
        HardwareUsageTooltip = HardwareUsageFormatter.FormatTooltip(
            sample,
            _hardwareUsage.PeakRamPrivateBytes,
            _hardwareUsage.PeakRamWorkingSetBytes,
            _hardwareUsage.PeakVramProcessBytes);
        HardwareUsageRamBrush = sample.RamOverNinetyPercent
            ? ResolveBrush("StatusNgBrush")
            : ResolveBrush("TextSecondaryBrush");
        HardwareUsageVramBrush = sample.VramOverNinetyPercent
            ? ResolveBrush("StatusNgBrush")
            : ResolveBrush("TextSecondaryBrush");
    }

    private static Brush ResolveBrush(string key)
    {
        try
        {
            if (Application.Current?.TryFindResource(key) is Brush brush)
                return brush;
        }
        catch
        {
            // 啟動初期資源尚未就緒時用預設色。
        }

        return Brushes.Gray;
    }
}
