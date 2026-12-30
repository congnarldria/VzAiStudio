using System.Windows;

namespace VzAiStudio.App.Views;

/// <summary>
/// 讓主視窗與訓練視窗落在目前工作區內。
/// 1600×900 在 120% 縮放下邏輯高度約 750，必須能縮小且不裁切內容。
/// </summary>
internal static class WindowFit
{
    public static void FitToWorkArea(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        var work = SystemParameters.WorkArea;
        if (work.Width <= 0 || work.Height <= 0)
            return;

        if (window.MinWidth > work.Width)
            window.MinWidth = Math.Max(640, work.Width);
        if (window.MinHeight > work.Height)
            window.MinHeight = Math.Max(480, work.Height);

        window.MaxWidth = work.Width;
        window.MaxHeight = work.Height;
        if (window.Width > work.Width)
            window.Width = work.Width;
        if (window.Height > work.Height)
            window.Height = work.Height;
    }
}
