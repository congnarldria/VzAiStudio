using System.IO;

namespace VzAiStudio.SdkSample;

/// <summary>
/// 範例程式的輸出分流。
/// 加上 <c>--json</c> 時，標準輸出（stdout）只能有一份合法 JSON，方便其他程式直接解析；
/// 人類可讀的中文狀態說明一律改寫到標準錯誤（stderr）。沒有 <c>--json</c> 時，行為與原本相同，全部寫到標準輸出。
/// </summary>
public static class SdkSampleConsole
{
    /// <summary>人類可讀狀態說明要寫入的目的地：<c>--json</c> 時為標準錯誤，否則為標準輸出。</summary>
    public static TextWriter StatusWriter(bool json) => json ? Console.Error : Console.Out;

    /// <summary>寫一行人類可讀的狀態說明（依是否 <c>--json</c> 自動分流）。</summary>
    public static void WriteStatus(bool json, string message) => StatusWriter(json).WriteLine(message);

    /// <summary>
    /// 判斷這次執行在硬體探測之後，是否還會輸出推理結果 JSON。
    /// 只要有指定 <c>--synthetic</c>、<c>--project</c> 或 <c>--package</c>，探測之後就會繼續執行推理並輸出結果 JSON。
    /// </summary>
    public static bool WillWriteInferenceJson(SdkSampleArgs parsed) =>
        parsed.Synthetic
        || !string.IsNullOrWhiteSpace(parsed.Project)
        || !string.IsNullOrWhiteSpace(parsed.Package);

    /// <summary>
    /// 硬體探測的 JSON 要寫入的目的地。
    /// 若後面還會輸出推理結果 JSON（例如 <c>--probe --synthetic --json</c>），探測 JSON 改寫到標準錯誤，
    /// 確保標準輸出只剩推理結果這一份 JSON。
    /// </summary>
    public static TextWriter ProbeJsonWriter(SdkSampleArgs parsed) =>
        parsed.Json && WillWriteInferenceJson(parsed) ? Console.Error : Console.Out;
}
