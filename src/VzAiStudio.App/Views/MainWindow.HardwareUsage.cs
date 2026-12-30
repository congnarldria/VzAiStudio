using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace VzAiStudio.App.Views;

public partial class MainWindow
{
    private const double StatusBarHardwareGap = 16;
    private const double StatusBarTabHysteresis = 24;
    private bool _statusBarMeasuring;

    /// <summary>
    /// 空間夠時把硬體使用狀態放在狀態列最右側；不夠時改頁籤，避免蓋到原有文字。
    /// </summary>
    private void OnMainStatusBarSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateStatusBarHardwareLayout();
    }

    private void UpdateStatusBarHardwareLayout()
    {
        if (_statusBarMeasuring || MainStatusBar is null || StatusBarOriginalRight is null ||
            StatusBarHardwareWide is null || StatusBarStatusMessage is null)
            return;

        _statusBarMeasuring = true;
        try
        {
            double available = MainStatusBar.ActualWidth - MainStatusBar.Padding.Left - MainStatusBar.Padding.Right;
            if (available <= 0)
                return;

            // 即使目前在頁籤模式、原區塊被收合，仍強制量測完整寬度，避免誤判空間足夠。
            StatusBarOriginalRight.Measure(new Size(double.PositiveInfinity, Math.Max(26, MainStatusBar.ActualHeight)));
            StatusBarHardwareWide.Measure(new Size(double.PositiveInfinity, Math.Max(26, MainStatusBar.ActualHeight)));
            double rightWidth = StatusBarOriginalRight.DesiredSize.Width;
            double hardwareWidth = Math.Max(StatusBarHardwareWide.DesiredSize.Width, MeasureHardwareTextWidth());
            double messageWidth = MeasureStatusMessageWidth();

            // 原有左訊息完整寬度 + 原有右側區塊 + 硬體區塊都要放得下，才維持獨立右側區塊。
            double needed = messageWidth + rightWidth + hardwareWidth + StatusBarHardwareGap;
            bool currentlyTabs = _vm.HardwareUsageTabMode;
            bool useTabs = currentlyTabs
                ? needed > available - StatusBarTabHysteresis
                : needed > available;
            _vm.HardwareUsageTabMode = useTabs;
        }
        finally
        {
            _statusBarMeasuring = false;
        }
    }

    private double MeasureStatusMessageWidth()
    {
        var text = StatusBarStatusMessage.Text ?? "";
        if (text.Length == 0)
            return 0;
        var typeface = new Typeface(
            StatusBarStatusMessage.FontFamily,
            StatusBarStatusMessage.FontStyle,
            StatusBarStatusMessage.FontWeight,
            StatusBarStatusMessage.FontStretch);
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            typeface,
            StatusBarStatusMessage.FontSize,
            Brushes.White,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        return formatted.WidthIncludingTrailingWhitespace;
    }

    private double MeasureHardwareTextWidth()
    {
        string text = (_vm.HardwareUsageRamText ?? "") + "   " + (_vm.HardwareUsageVramText ?? "");
        var typeface = new Typeface("Consolas");
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            typeface,
            11.5,
            Brushes.White,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        return formatted.WidthIncludingTrailingWhitespace + 18;
    }
}
