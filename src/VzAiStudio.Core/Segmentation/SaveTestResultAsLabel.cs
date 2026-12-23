namespace VzAiStudio.Core.Segmentation;

/// <summary>
/// 預留「保存測試結果為標注」核心介面。第 6 階段尚無推理結果，必須誠實回報未啟用，不可假裝成功。
/// </summary>
public static class SaveTestResultAsLabel
{
    public const string UnavailableMessage = "第 7 階段完成推理後啟用。目前尚無測試結果可保存為標注。";

    public static SaveTestResultAsLabelResult Execute()
    {
        return new SaveTestResultAsLabelResult
        {
            Status = SaveTestResultStatus.NotAvailableUntilInference,
            Applied = false,
            Message = UnavailableMessage
        };
    }
}
