namespace VzAiStudio.Core.Imaging.Sources;

/// <summary>
/// 灰階模型遇上彩圖時的確認規則。預設取消，絕不在背後默默轉灰。
/// </summary>
public static class GrayColorTrainGuard
{
    public const string DialogTitle = "灰階模型與彩圖";

    public static string BuildMessage(int colorImageCount) =>
        $"⚠ 將丟棄 {colorImageCount} 張彩圖的顏色資訊（例如紅鏽），不建議；建議同一料號用同一格式取像，或改訓練彩色模型。是否仍要繼續？";

    /// <summary>對話框預設選取消。測試以此常數核對。</summary>
    public static bool DefaultIsCancel => true;

    public static int CountColorSamples(IEnumerable<int> channels) =>
        channels.Count(c => c == 3);

    public static bool NeedsConfirm(bool modelIsGrayscale, IEnumerable<int> sampleChannels) =>
        modelIsGrayscale && CountColorSamples(sampleChannels) > 0;
}
