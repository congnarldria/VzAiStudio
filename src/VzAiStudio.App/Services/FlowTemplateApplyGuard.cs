namespace VzAiStudio.App.Services;

/// <summary>訓練、推論、匯出、SAM 或自動標註執行中，禁止切換或套用流程模板。</summary>
public static class FlowTemplateApplyGuard
{
    public static bool IsBlocked(bool hasActiveOperation, bool isRunning) => hasActiveOperation || isRunning;

    public static string BlockMessage(string operationName, string action) =>
        "目前正在執行「" + (string.IsNullOrWhiteSpace(operationName) ? "長時間作業" : operationName) +
        "」。請先按停止，或等完成後再" + action + "。";
}
