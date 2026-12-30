using System.Windows;
using VzAiStudio.App.Views;
using VzAiStudio.Core.Gallery;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.App.Services;

/// <summary>
/// 開始訓練前的彩灰混合提示，判斷交給 MixedFormatTrainingAdvice。
/// 灰階模型遇上彩圖時先確認，預設取消，絕不默默轉灰。
/// 其他情況若樣本同時有彩色與灰階，顯示 ⚠ 提醒後繼續。
/// 呼叫端須先在背景準備好樣本；這裡只做計數與對話框。
/// </summary>
public static class GrayColorTrainUi
{
    public static bool ConfirmIfNeeded(Window? owner, bool modelIsGrayscale, IEnumerable<int> sampleChannels, StudioLogService logs)
    {
        TrainRuntimeOptions.AllowDiscardColor = false;
        MixedFormatTrainingAdvice.CountChannels(sampleChannels, out int color, out int gray);
        var decision = MixedFormatTrainingAdvice.Decide(modelIsGrayscale, color, gray);
        if (decision == MixedFormatTrainingDecision.None)
            return true;

        bool canShowDialog = owner is not null || Application.Current is not null;

        if (decision == MixedFormatTrainingDecision.WarnMixed)
        {
            var warning = MixedFormatTrainingAdvice.BuildMixedWarningMessage(color, gray);
            logs.Warn(warning);
            if (canShowDialog)
            {
                var notice = new NoticeDialog(MixedFormatTrainingAdvice.MixedWarningTitle, warning) { Owner = owner };
                notice.ShowDialog();
            }

            return true;
        }

        var message = MixedFormatTrainingAdvice.BuildColorDiscardConfirmMessage(color);
        if (!canShowDialog)
        {
            // 沒有畫面可確認時不默默轉灰，交由訓練服務的 RejectIfGrayNeedsConfirm 擋下。
            logs.Warn(message + " 無法顯示確認對話框，未允許丟棄顏色。");
            return true;
        }

        var dlg = new ConfirmDialog(
            MixedFormatTrainingAdvice.ColorDiscardTitle,
            message,
            null,
            defaultCancel: MixedFormatTrainingAdvice.DefaultIsCancel)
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
