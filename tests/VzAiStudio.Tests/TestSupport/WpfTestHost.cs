using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace VzAiStudio.Tests.TestSupport;

/// <summary>
/// WPF 每個行程只能建立一次 Application，因此所有 WPF 測試共用一條持續泵送訊息的 STA 執行緒。
/// 每個案例結束後關閉視窗、還原資源；逾時會讓該案例失敗，後續 WPF 案例立即失敗，不再等待。
/// </summary>
internal static class WpfTestHost
{
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly object StateLock = new();

    private static Thread? _thread;
    private static Dispatcher? _dispatcher;
    private static Application? _application;
    private static Job? _active;
    private static string? _broken;
    private static Exception? _idleDispatcherError;

    public static void Run(
        Action action,
        [CallerMemberName] string caller = "",
        [CallerFilePath] string file = "")
    {
        RunCore(action, DefaultTimeout, Describe(caller, file));
    }

    internal static void Run(string caller, string file, Action action) =>
        RunCore(action, DefaultTimeout, Describe(caller, file));

    public static string Describe(string caller, string file) =>
        Path.GetFileNameWithoutExtension(file) + "." + caller;

    public static void Stage(string stage)
    {
        lock (StateLock)
        {
            if (_active is not null && Thread.CurrentThread == _thread)
                _active.Stage = stage;
        }
    }

    public static void Pump(DispatcherPriority priority = DispatcherPriority.ApplicationIdle)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        var timedOut = false;
        var finished = false;
        var pumpLock = new object();

        var operation = dispatcher.BeginInvoke(priority, new Action(() => frame.Continue = false));
        using var timer = new System.Threading.Timer(_ =>
        {
            lock (pumpLock)
            {
                if (finished || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                    return;
                timedOut = true;
                try
                {
                    dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => frame.Continue = false));
                }
                catch (InvalidOperationException)
                {
                    frame.Continue = false;
                }
            }
        }, null, TimeSpan.FromSeconds(15), Timeout.InfiniteTimeSpan);

        try
        {
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            lock (pumpLock)
                finished = true;
            if (operation.Status == DispatcherOperationStatus.Pending)
                operation.Abort();
        }

        if (timedOut)
            throw new TimeoutException("WPF 測試在 15 秒內未能泵送完 Dispatcher 訊息。");
    }

    private static void RunCore(Action action, TimeSpan timeout, string name)
    {
        var clock = Stopwatch.StartNew();
        if (Thread.CurrentThread == _thread)
            throw new InvalidOperationException($"WPF 測試 {name} 不可在共用 WPF 執行緒內重複進入 WpfTestHost.Run。");

        ThrowIfBroken(name);
        if (!Gate.Wait(timeout))
            throw new TimeoutException($"WPF 測試 {name} 等待前一個 WPF 測試超過 {timeout.TotalSeconds:g} 秒。");

        try
        {
            ThrowIfBroken(name);
            var job = new Job(name);
            try
            {
                EnsureStarted(job, clock, timeout);
                var dispatcher = _dispatcher!;
                if (!(_thread?.IsAlive ?? false) || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                    throw Broken(name, "共用 WPF 執行緒或 Dispatcher 已結束。");

                var operation = dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => Execute(job, action)));
                if (operation.Status == DispatcherOperationStatus.Aborted)
                    throw Broken(name, "無法將測試排入 WPF Dispatcher。");

                // Dispatcher 關閉時會中止佇列中的工作；一併等待，避免等到逾時才發現。
                var remaining = Remaining(clock, timeout);
                if (!job.Done.Wait(remaining))
                {
                    lock (StateLock)
                    {
                        if (!job.Completed)
                        {
                            job.Abandoned = true;
                            var message =
                                $"WPF 測試 {name} 超過 {timeout.TotalSeconds:g} 秒仍未完成（階段：{job.Stage}）。" +
                                "為避免整個測試行程卡住，此案例判定失敗；同一個 WPF Application 無法重建，後續 WPF 測試將直接失敗。";
                            _broken = message;
                            operation.Abort();
                        }
                    }
                }

                lock (StateLock)
                {
                    if (job.Abandoned || !job.Completed)
                        throw new TimeoutException(_broken ?? $"WPF 測試 {name} 逾時。");
                }

                job.Error?.Throw();
            }
            catch (InvalidOperationException ex) when (
                _dispatcher is { } d && (d.HasShutdownStarted || d.HasShutdownFinished))
            {
                throw new InvalidOperationException($"WPF 測試 {name} 失敗：共用 WPF Dispatcher 已關閉。", ex);
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    private static void EnsureStarted(Job job, Stopwatch clock, TimeSpan timeout)
    {
        if (_thread is null)
        {
            var thread = new Thread(ThreadMain)
            {
                IsBackground = true,
                Name = "VzAiStudio WPF tests"
            };
            thread.SetApartmentState(ApartmentState.STA);
            _thread = thread;
            thread.Start();
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown();
        }

        if (!_ready.Wait(Remaining(clock, timeout)))
        {
            var message = $"WPF 測試 {job.Name} 等待共用 STA 執行緒啟動超過 {timeout.TotalSeconds:g} 秒。";
            lock (StateLock) _broken = message;
            throw new TimeoutException(message);
        }

        if (_startupError is not null)
            throw new InvalidOperationException($"WPF 測試 {job.Name} 無法啟動共用 STA 執行緒。", _startupError);
    }

    private static readonly ManualResetEventSlim _ready = new(false);
    private static Exception? _startupError;

    private static void ThreadMain()
    {
        try
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            if (Application.Current is not null)
                throw new InvalidOperationException("已有其他測試在共用 WPF 執行緒以外建立 Application，請將該測試改用 WpfTestHost。");

            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            dispatcher.UnhandledException += OnDispatcherUnhandledException;
            _dispatcher = dispatcher;
            _application = app;
            _ready.Set();
            Dispatcher.Run();
        }
        catch (Exception ex)
        {
            if (!_ready.IsSet)
            {
                _startupError = ex;
                _ready.Set();
            }
            else
            {
                lock (StateLock)
                {
                    _broken ??= "共用 WPF 執行緒發生未處理例外：" + ex;
                    if (_active is { } job && !job.Completed)
                    {
                        job.Error ??= ExceptionDispatchInfo.Capture(ex);
                        job.Completed = true;
                        job.Done.Set();
                    }
                }
            }
        }
        finally
        {
            lock (StateLock)
            {
                _broken ??= "共用 WPF 執行緒已結束。";
                if (_active is { } job && !job.Completed)
                {
                    job.Error ??= ExceptionDispatchInfo.Capture(new InvalidOperationException(_broken));
                    job.Completed = true;
                    job.Done.Set();
                }
            }
            _ready.Set();
        }
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // 背景 UI 回呼的例外應讓測試失敗，而不是讓整個 testhost 崩潰。
        e.Handled = true;
        lock (StateLock)
        {
            if (_active is not null)
                _active.AsyncErrors.Add(e.Exception);
            else
                _idleDispatcherError ??= e.Exception;
        }
    }

    private static void Execute(Job job, Action action)
    {
        lock (StateLock)
        {
            if (job.Abandoned)
                return;
            _active = job;
            job.Stage = "初始化";
            if (_idleDispatcherError is not null)
            {
                job.AsyncErrors.Add(_idleDispatcherError);
                _idleDispatcherError = null;
            }
        }

        var app = _application!;
        var dispatcher = _dispatcher!;
        var originalProperties = new Dictionary<object, object>();
        var cleanupErrors = new List<Exception>();

        void TryCleanup(Action cleanup)
        {
            try { cleanup(); }
            catch (Exception ex) { cleanupErrors.Add(ex); }
        }

        try
        {
            foreach (System.Collections.DictionaryEntry entry in app.Properties)
                originalProperties[entry.Key] = entry.Value!;

            if (job.AsyncErrors.Count == 0)
            {
                Stage("執行測試");
                action();
            }
        }
        catch (Exception ex)
        {
            job.Error = ExceptionDispatchInfo.Capture(ex);
        }
        finally
        {
            Stage("清理視窗與資源");
            TryCleanup(() =>
            {
                if (Mouse.Captured is not null)
                    Mouse.Capture(null);
                Keyboard.ClearFocus();
            });
            TryCleanup(() => CloseWindows(app));
            if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                TryCleanup(() => Pump(DispatcherPriority.ContextIdle));
            TryCleanup(() => CloseWindows(app));
            TryCleanup(() =>
            {
                app.MainWindow = null!;
                // 每個案例都從空白的應用程式資源開始，案例自行載入所需主題。
                app.Resources = new ResourceDictionary();

                app.Properties.Clear();
                foreach (var entry in originalProperties)
                    app.Properties[entry.Key] = entry.Value;
            });
            TryCleanup(() => Keyboard.ClearFocus());

            lock (StateLock)
            {
                if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                {
                    _broken ??= $"WPF 測試 {job.Name} 關閉了共用 Dispatcher。";
                    cleanupErrors.Add(new InvalidOperationException(_broken));
                }

                var errors = new List<Exception>();
                if (job.Error is not null)
                    errors.Add(job.Error.SourceException);
                errors.AddRange(job.AsyncErrors);
                errors.AddRange(cleanupErrors);

                if (errors.Count == 1)
                    job.Error = ExceptionDispatchInfo.Capture(errors[0]);
                else if (errors.Count > 1)
                    job.Error = ExceptionDispatchInfo.Capture(
                        new AggregateException($"WPF 測試 {job.Name} 執行或清理時發生多個錯誤。", errors));

                _active = null;
                job.Completed = true;
                job.Done.Set();
            }
        }
    }

    private static void CloseWindows(Application app)
    {
        var errors = new List<Exception>();
        foreach (var window in app.Windows.Cast<Window>().Reverse().ToArray())
        {
            try
            {
                if (!app.Windows.Cast<Window>().Contains(window))
                    continue;
                window.Close();
                if (app.Windows.Cast<Window>().Contains(window))
                    throw new InvalidOperationException($"無法關閉 WPF 測試視窗 {window.GetType().Name}。");
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        }
        if (errors.Count > 0)
            throw new AggregateException("關閉 WPF 測試視窗失敗。", errors);
    }

    private static void Shutdown()
    {
        try
        {
            var dispatcher = _dispatcher;
            var thread = _thread;
            if (dispatcher is null || thread is null || !thread.IsAlive || dispatcher.HasShutdownFinished)
                return;
            lock (StateLock)
            {
                if (_active is not null)
                    return;
            }
            dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
            {
                try
                {
                    if (_application is not null)
                        CloseWindows(_application);
                    _application?.Shutdown();
                }
                finally
                {
                    dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(dispatcher.InvokeShutdown));
                }
            }));
            if (Thread.CurrentThread != thread)
                thread.Join(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // 行程結束時不再拋出清理例外；背景執行緒不會阻止行程退出。
        }
    }

    private static TimeSpan Remaining(Stopwatch clock, TimeSpan timeout)
    {
        var remaining = timeout - clock.Elapsed;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private static void ThrowIfBroken(string name)
    {
        string? broken;
        lock (StateLock) broken = _broken;
        if (broken is not null)
            throw new InvalidOperationException($"WPF 測試 {name} 未執行：{broken}");
    }

    private static InvalidOperationException Broken(string name, string reason)
    {
        lock (StateLock) _broken ??= reason;
        return new InvalidOperationException($"WPF 測試 {name} 失敗：{reason}");
    }

    private sealed class Job(string name)
    {
        public string Name { get; } = name;
        public string Stage { get; set; } = "等待 Dispatcher";
        public ManualResetEventSlim Done { get; } = new(false);
        public bool Completed { get; set; }
        public bool Abandoned { get; set; }
        public ExceptionDispatchInfo? Error { get; set; }
        public List<Exception> AsyncErrors { get; } = new();
    }
}
