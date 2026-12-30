using System.Windows;
using VzAiStudio.App.Views;
using VzAiStudio.Core.Imaging.Sources;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.App.Services;

/// <summary>灰階模型遇上彩圖時先確認。預設取消，絕不默默轉灰。</summary>
public static class GrayColorTrainUi
{
    public static bool ConfirmIfNeeded(Window? owner, bool modelIsGrayscale, IEnumerable<int> sampleChannels, StudioLogService logs)
    {
        TrainRuntimeOptions.AllowDiscardColor = false;
        if (!GrayColorTrainGuard.NeedsConfirm(modelIsGrayscale, sampleChannels))
            return true;

        int n = GrayColorTrainGuard.CountColorSamples(sampleChannels);
        var message = GrayColorTrainGuard.BuildMessage(n);
        if (owner is null && System.Windows.Application.Current is null)
            return true;
        var dlg = new ConfirmDialog(GrayColorTrainGuard.DialogTitle, message, null, defaultCancel: GrayColorTrainGuard.DefaultIsCancel)
        {
            Owner = owner
        };
        bool ok = dlg.ShowDialog() == true;
        if (!ok)
        {
            logs.Warn(message + " 使用者取消訓練。");
            return false;
        }

        TrainRuntimeOptions.AllowDiscardColor = true;
        logs.Warn(message + " 使用者確認仍要繼續。");
        return true;
    }
}
