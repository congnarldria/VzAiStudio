using VzAiStudio.App.Services;

namespace VzAiStudio.App.ViewModels;

/// <summary>長時間作業執行中切換／關閉工程時的保護：先詢問，確認後送出停止並在作業安全結束後接續原本操作。</summary>
public sealed partial class MainViewModel
{
    /// <summary>由主視窗詢問使用者是否停止目前長時間作業。回傳 true 表示同意停止。</summary>
    public Func<string, bool>? RequestConfirmStopLongOperation;

    private bool _resumeScheduled;

    /// <summary>
    /// 若有長時間作業執行中，詢問是否停止；同意則送出停止並在作業結束後於 UI 執行緒接續 <paramref name="resume"/>。
    /// 回傳 true 表示目前沒有作業，呼叫端可直接繼續。
    /// </summary>
    private bool EnsureNoLongOperationOrDefer(string actionName, Action resume)
    {
        var hub = LongOperationHub.Shared;
        if (!hub.HasActiveOperation)
            return true;

        bool agree = RequestConfirmStopLongOperation?.Invoke(
            $"目前正在執行「{hub.OperationName}」。{actionName}前需要先停止該作業。\n\n要停止並在作業安全結束後繼續嗎？") ?? false;
        if (!agree)
        {
            StatusMessage = $"已取消{actionName}：「{hub.OperationName}」仍在執行中。";
            _session.Logs.Info($"取消{actionName}：使用者選擇讓「{hub.OperationName}」繼續執行。");
            RefreshProjectUi();
            return false;
        }

        hub.RequestStop();
        StatusMessage = $"正在停止「{hub.OperationName}」，安全結束後會繼續{actionName}…";
        if (!_resumeScheduled)
        {
            _resumeScheduled = true;
            void OnFinished()
            {
                if (LongOperationHub.Shared.HasActiveOperation)
                    return;
                LongOperationHub.Shared.OperationFinished -= OnFinished;
                _resumeScheduled = false;
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(resume);
            }
            hub.OperationFinished += OnFinished;
        }
        return false;
    }
}
