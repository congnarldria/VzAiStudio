namespace VzAiStudio.Core.Gallery;

/// <summary>開始訓練前，依樣本的彩／灰組成與模型通道模式做出的提示決定。</summary>
public enum MixedFormatTrainingDecision
{
    /// <summary>不需提示。</summary>
    None,

    /// <summary>專案同時有彩色與灰階影像，但不會丟顏色資訊：顯示 ⚠ 提醒後繼續。</summary>
    WarnMixed,

    /// <summary>灰階模型遇上彩圖：需確認是否丟棄顏色，對話框預設取消。</summary>
    ConfirmDiscardColor
}

/// <summary>
/// 開始訓練前的彩灰混合提示。
/// 只做判斷與文字，不在背後把彩圖轉成灰階；是否繼續由使用者在對話框決定。
/// </summary>
public static class MixedFormatTrainingAdvice
{
    public const string MixedWarningTitle = "⚠ 影像格式混合";
    public const string ColorDiscardTitle = "⚠ 灰階模型與彩圖";

    /// <summary>模型為灰階且資料含彩圖時，開始訓練前需要確認。</summary>
    public static bool NeedsColorDiscardConfirm(bool modelIsGrayscale, int colorImageCount) =>
        modelIsGrayscale && colorImageCount > 0;

    /// <summary>確認對話框文字。預設選項應為取消。</summary>
    public static string BuildColorDiscardConfirmMessage(int colorImageCount) =>
        $"⚠ 灰階模型會把 {colorImageCount} 張彩圖轉成灰階，等於丟棄顏色資訊（例如紅鏽）。" +
        "強制把彩圖轉灰階雖然可以訓練，但不建議；建議同一料號用同一格式取像，或改訓練彩色模型。是否仍要繼續？";

    /// <summary>寫入 studio.log 的同一則說明。</summary>
    public static string BuildColorDiscardLogMessage(int colorImageCount) =>
        BuildColorDiscardConfirmMessage(colorImageCount);

    /// <summary>對話框預設選取消。</summary>
    public static bool DefaultIsCancel => true;

    /// <summary>專案同時含彩色與灰階樣本。</summary>
    public static bool IsMixed(int colorImageCount, int grayImageCount) =>
        colorImageCount > 0 && grayImageCount > 0;

    /// <summary>混合格式的 ⚠ 提醒。彩色模型不會丟顏色，灰階影像複製成三通道也不損失資訊。</summary>
    public static string BuildMixedWarningMessage(int colorImageCount, int grayImageCount) =>
        $"⚠ 影像格式混合：本次訓練樣本有彩色 {colorImageCount} 張、灰階 {grayImageCount} 張。" +
        "彩色模型會把灰階影像複製成三通道，不會損失資訊。" +
        "若改用灰階模型，彩圖會被轉成灰階並丟掉顏色資訊（例如紅鏽），雖然可以訓練但不建議。" +
        "建議同一料號用同一種相機格式取像。";

    /// <summary>
    /// 依樣本通道數（1＝灰階、3＝彩色）決定提示。
    /// 灰階模型且有彩圖：確認（預設取消）。
    /// 其他情況只要彩灰混合：顯示 ⚠ 提醒。
    /// </summary>
    public static MixedFormatTrainingDecision Decide(bool modelIsGrayscale, IEnumerable<int> sampleChannels)
    {
        ArgumentNullException.ThrowIfNull(sampleChannels);
        int color = 0;
        int gray = 0;
        foreach (var c in sampleChannels)
        {
            if (c == 3) color++;
            else if (c == 1) gray++;
        }

        return Decide(modelIsGrayscale, color, gray);
    }

    public static MixedFormatTrainingDecision Decide(bool modelIsGrayscale, int colorImageCount, int grayImageCount)
    {
        if (NeedsColorDiscardConfirm(modelIsGrayscale, colorImageCount))
            return MixedFormatTrainingDecision.ConfirmDiscardColor;
        if (IsMixed(colorImageCount, grayImageCount))
            return MixedFormatTrainingDecision.WarnMixed;
        return MixedFormatTrainingDecision.None;
    }

    public static void CountChannels(IEnumerable<int> sampleChannels, out int colorImageCount, out int grayImageCount)
    {
        colorImageCount = 0;
        grayImageCount = 0;
        foreach (var c in sampleChannels)
        {
            if (c == 3) colorImageCount++;
            else if (c == 1) grayImageCount++;
        }
    }
}
