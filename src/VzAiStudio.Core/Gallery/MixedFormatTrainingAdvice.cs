namespace VzAiStudio.Core.Gallery;

/// <summary>
/// 灰階模型遇上彩圖時的訓練前提示。
/// 本分支只提供判斷與文字，不改訓練流程，也不在背後把彩圖轉成灰階。
/// 開始訓練前的確認對話框由下一個分支接上；對話框預設應選取消。
/// </summary>
public static class MixedFormatTrainingAdvice
{
    /// <summary>模型為灰階且資料含彩圖時，開始訓練前需要確認。</summary>
    public static bool NeedsColorDiscardConfirm(bool modelIsGrayscale, int colorImageCount) =>
        modelIsGrayscale && colorImageCount > 0;

    /// <summary>確認對話框文字。預設選項應為取消。</summary>
    public static string BuildColorDiscardConfirmMessage(int colorImageCount) =>
        $"⚠ 將丟棄 {colorImageCount} 張彩圖的顏色資訊，不建議，是否仍要繼續？";

    /// <summary>寫入 studio.log 的同一則說明。</summary>
    public static string BuildColorDiscardLogMessage(int colorImageCount) =>
        BuildColorDiscardConfirmMessage(colorImageCount);
}
