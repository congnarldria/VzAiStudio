using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using VzAiStudio.App.ScreenKeyboard;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App;

/// <summary>
/// VzAiStudio 應用程式進入點。
/// </summary>
public partial class App : Application
{
    private bool _diagnosticsAttached;

    protected override void OnStartup(StartupEventArgs e)
    {
        AttachDiagnostics();
        base.OnStartup(e);
        StudioLogService.Default.Info(VzAiStudio.Core.Services.StudioProductVersion.StartupLogMessage(typeof(App).Assembly));
        VzAiStudio.Runtime.VzCpuShare.PrepareBeforeNativeLoad();
        // 啟動時只設 CUBLAS 與搜尋路徑，不預載 LibTorch CUDA 12.6。SAM 獨立使用時才能改走 sam-cuda 的 12.8。
        VzAiStudio.Runtime.LibTorchCudaPin.PrepareSearchPathAndCublas();
        VzAiStudio.Runtime.NativeDllLoadLog.WriteLoadedNativeModules();
        StudioLogService.Default.Info("CPU 拓樸：實體核心 " + VzAiStudio.Runtime.VzCpuShare.PhysicalCores +
            (VzAiStudio.Runtime.VzCpuShare.EnvLocked
                ? "。機器已設定 OMP_NUM_THREADS／MKL_NUM_THREADS，依機器設定、不自動分配。"
                : "。未設定 OMP／MKL 執行緒，推論採自動分配（實體核心÷CPU 模型數）。"));
        var pref = new VzAiStudio.Core.Services.StudioPreferencesService(
            VzAiStudio.Runtime.StudioAppPaths.UserHome())
            .LoadPreferences();
        if (string.Equals(pref.CpuThreadMode, "fixed", StringComparison.OrdinalIgnoreCase) && pref.CpuThreads > 0)
            VzAiStudio.Runtime.VzCpuShare.SetFixedThreads(pref.CpuThreads);
        else
            VzAiStudio.Runtime.VzCpuShare.SetFixedThreads(0);

        // 全域螢幕鍵盤：任何視窗／對話框的文字或數字欄取得焦點時自動彈出。
        OnScreenKeyboardService.Start(new StudioPreferencesService(VzAiStudio.Runtime.StudioAppPaths.UserHome()));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        StudioLogService.Default.Info($"VzAiStudio 應用程式結束，結束代碼 {e.ApplicationExitCode}。");
        try { VzAiStudio.Sam.SamRuntime.ShutdownWorkers(); }
        catch (Exception ex) { StudioLogService.Default.Warn("結束 SAM worker 失敗：" + ex.Message); }
        base.OnExit(e);
    }

    /// <summary>掛載全域例外與 WPF 綁定錯誤監聽，全部寫入 studio.log。</summary>
    private void AttachDiagnostics()
    {
        if (_diagnosticsAttached)
            return;
        _diagnosticsAttached = true;

        DispatcherUnhandledException += (_, args) =>
        {
            StudioLogService.Default.Error("DispatcherUnhandledException", "UI 執行緒發生未處理例外。", args.Exception);
            try
            {
                MessageBox.Show(
                    $"發生未預期錯誤，詳細內容已寫入日誌：\n{StudioLogService.Default.FilePath}\n\n{args.Exception.Message}",
                    "VzAiStudio 錯誤",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch
            {
                // 提示視窗本身失敗時，日誌已記錄，不再往外拋。
            }

            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var ex = args.ExceptionObject as Exception;
            StudioLogService.Default.Error(
                "AppDomain.UnhandledException",
                args.IsTerminating ? "發生未處理例外，程式即將結束。" : "發生未處理例外。",
                ex);
            if (ex is null)
                StudioLogService.Default.Error("AppDomain.UnhandledException", "例外物件：" + args.ExceptionObject);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            StudioLogService.Default.Error("TaskScheduler.UnobservedTaskException", "背景工作發生未觀察的例外。", args.Exception);
            args.SetObserved();
        };

        try
        {
            PresentationTraceSources.Refresh();
            PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
            PresentationTraceSources.DataBindingSource.Listeners.Add(new BindingErrorTraceListener());
        }
        catch (Exception ex)
        {
            StudioLogService.Default.Error("BindingTrace", "無法掛載 WPF 綁定錯誤監聽。", ex);
        }
    }

    /// <summary>把 WPF DataBinding 的錯誤追蹤寫入 studio.log 的 BINDING_ERROR 行。</summary>
    private sealed class BindingErrorTraceListener : TraceListener
    {
        private readonly object _gate = new();
        private string _pending = "";

        public override void Write(string? message)
        {
            if (string.IsNullOrEmpty(message))
                return;
            lock (_gate)
                _pending += message;
        }

        public override void WriteLine(string? message)
        {
            string text;
            lock (_gate)
            {
                text = _pending + (message ?? "");
                _pending = "";
            }

            text = text.Replace("\r", " ").Replace("\n", " ").Trim();
            if (text.Length == 0)
                return;
            StudioLogService.Default.BindingError(text);
        }
    }
}
