using VzAiStudio.Core.Imaging.Sources;
using VzAiStudio.Core.Services;

namespace VzAiStudio.Core.Training;

/// <summary>訓練期間的來源與顯存選項。GPU 整批 uint8 預設關閉。</summary>
public static class TrainRuntimeOptions
{
    public static bool KeepUint8DatasetOnGpu { get; set; }

    /// <summary>使用者已確認灰階模型可丟棄彩圖顏色時為 true。</summary>
    public static bool AllowDiscardColor { get; set; }

    public static string GpuFlagJson() =>
        KeepUint8DatasetOnGpu ? "true" : "false";

    public static NativeCallResult? RejectIfGrayNeedsConfirm(bool modelIsGrayscale, IEnumerable<int> sampleChannels)
    {
        if (!GrayColorTrainGuard.NeedsConfirm(modelIsGrayscale, sampleChannels))
            return null;
        if (AllowDiscardColor)
            return null;
        int n = GrayColorTrainGuard.CountColorSamples(sampleChannels);
        return new NativeCallResult
        {
            Success = false,
            Message = GrayColorTrainGuard.BuildMessage(n)
        };
    }

    public static void LogSequentialFallback(string reason)
    {
        StudioLogService.Default.Warn("⚠ 訓練改為逐張從來源位址讀取：" + reason);
    }
}
