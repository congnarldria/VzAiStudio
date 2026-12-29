using System.IO;
using System.Windows;
using Microsoft.Win32;
using VzAiStudio.App.Services;
using VzAiStudio.Core.Deployment;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>各入口共用的「匯出整條流程」：檢查、確認提示、選檔，再於共用進度區塊背景執行。</summary>
internal static class FlowExportRunner
{
    private const string Title = "模型匯出";

    private static void Notice(Window? owner, string message, bool error = false) =>
        new NoticeDialog(Title, message, error) { Owner = owner }.ShowDialog();

    /// <param name="beforeRun">確認要匯出後、開始執行前呼叫（例如先關掉對話框，讓使用者看得到進度與停止鈕）。</param>
    public static async Task RunAsync(StudioSession session, Window? owner, Action? beforeRun = null)
    {
        var hub = LongOperationHub.Shared;
        try
        {
            var project = session.ActiveProject ?? throw new InvalidOperationException("請先開啟專案。");
            if (hub.IsRunning) { Notice(owner, "已有長時間作業執行中，請等待完成或先按「停止」。"); return; }
            var plan = await Task.Run(() => VzFlowModelExporter.Inspect(project));
            if (!plan.CanExport) { Notice(owner, plan.Describe(), true); return; }
            var prov = plan.TrainingData;
        bool evalOnly = plan.BlocksReleaseExport;
        if (evalOnly)
        {
            if (new ConfirmDialog("已阻擋正式匯出", VzAiStudio.Core.ExternalData.TrainingProvenanceStore.BlockMessage(prov!) + "\n\n按「確定」改走評估用匯出。") { Owner = owner }.ShowDialog() != true) return;
            if (new ConfirmDialog("【嚴重警告】評估用匯出", VzAiStudio.Core.ExternalData.TrainingProvenanceStore.EvaluationWarning(prov!) + "\n\n確定了解並繼續？", "僅評估") { Owner = owner }.ShowDialog() != true) return;
        }
        string confirm = plan.ConfirmationText;
            if (confirm.Length > 0 && new ConfirmDialog(plan.HasMultipleEndpoints ? "流程有多個末端" : "匯出前提醒", confirm + "\n\n仍要匯出整條流程嗎？") { Owner = owner }.ShowDialog() != true)
                return;
            string safe = string.Concat(project.Document.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            var dlg = new SaveFileDialog { Title = evalOnly ? "評估用匯出（僅評估，禁止商用）" : "匯出整條流程 .vzmodel", Filter = "VzAiStudio 產線模型 (*.vzmodel)|*.vzmodel", FileName = (safe.Length == 0 ? "flow" : safe) + ".vzmodel" };
        if (evalOnly) dlg.FileName = VzAiStudio.Core.ExternalData.DataLicense.MarkFileName(dlg.FileName);
            if (dlg.ShowDialog(owner) != true) return;

            Window? finalOwner = owner;
            if (beforeRun is not null) { finalOwner = owner?.Owner; beforeRun(); }
            if (!hub.TryBegin("匯出模型", "正在匯出整條流程…", out var token))
            {
                Notice(finalOwner, "已有長時間作業執行中，請等待完成或先按「停止」。");
                return;
            }
            string dest = dlg.FileName, outcome = "完成", status = "";
            VzFlowExportPlan? done = null;
            try
            {
                done = await Task.Run(() => VzFlowModelExporter.Export(project, dest,
                    (msg, n, total) => hub.Report(msg, n, total, $"{n}/{total}", force: true), token, evalOnly));
                status = (done.EvaluationOnly ? "【僅評估，禁止商用】已匯出：" : "已匯出整條流程：") + done.OutputPath;
                session.Logs.Info(status);
            }
            catch (OperationCanceledException) { outcome = "已停止"; status = "模型匯出已停止，未寫入檔案。"; }
            catch (Exception ex)
            {
                outcome = "失敗";
                status = "匯出 .vzmodel 失敗：" + ex.Message;
                session.Logs.Error(Title, status, ex);
            }
            finally { hub.Finish(outcome, status); }
            if (done is not null) Notice(finalOwner, status + "\n\n" + done.Describe());
            else if (outcome == "失敗") Notice(finalOwner, status, true);
        }
        catch (Exception ex)
        {
            session.Logs.Error(Title, "匯出 .vzmodel 失敗：" + ex.Message, ex);
            Notice(owner, ex.Message, true);
        }
    }
}
