using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using VzAiStudio.Core.Segmentation;
using VzAiStudio.Core.Segmentation.Sam;
using VzAiStudio.Core.Services;
using VzAiStudio.Core.Training;

namespace VzAiStudio.Sam.Worker;

/// <summary>尋找並啟動獨立 SAM worker。失敗只回傳原因，不擲例外給 UI。</summary>
public static class SamWorkerLocator
{
    public const string ExeFileName = "VzAiStudio.SamWorker.exe";
    public const string WorkerFolderName = "sam-worker";
    public const string PathEnvVarName = "VZ_SAM_WORKER_PATH";

    /// <summary>搜尋 worker 執行檔。找不到時回傳空字串。</summary>
    public static string FindWorkerExe()
    {
        try
        {
            string? env = Environment.GetEnvironmentVariable(PathEnvVarName);
            if (!string.IsNullOrWhiteSpace(env))
            {
                // 環境變數一旦設定就只看這條路徑，方便測試模擬 worker 缺失。
                string full = Path.GetFullPath(env.Trim());
                return File.Exists(full) ? full : "";
            }

            string baseDir = AppContext.BaseDirectory;
            foreach (var candidate in new[]
                     {
                         Path.Combine(baseDir, WorkerFolderName, ExeFileName),
                         Path.Combine(baseDir, ExeFileName)
                     })
            {
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        catch
        {
            // 路徑無法解析時視為找不到 worker。
        }

        return "";
    }
}

/// <summary>
/// 主程式端的 SAM worker 工作階段。
/// 以具名管道把影像與提示送給獨立行程，該行程只載入 ONNX Runtime 與 sam-cuda，不載入 LibTorch。
/// </summary>
public sealed class SamWorkerClient : ISamSession
{
    private readonly object _gate = new();
    private readonly Process _process;
    private readonly NamedPipeClientStream _pipe;
    private readonly IntPtr _job;
    private uint _nextId = 1;
    private bool _disposed;

    public SamModelSpec Spec { get; }
    public string DeviceStatus { get; }
    public bool UsedWorkerCuda { get; }
    public int ProcessId => _process.Id;
    public IReadOnlyList<string> LoadedDlls { get; }

    private SamWorkerClient(
        Process process,
        NamedPipeClientStream pipe,
        IntPtr job,
        SamModelSpec spec,
        string deviceStatus,
        bool usedCuda,
        IReadOnlyList<string> loadedDlls)
    {
        _process = process;
        _pipe = pipe;
        _job = job;
        Spec = spec;
        DeviceStatus = deviceStatus;
        UsedWorkerCuda = usedCuda;
        LoadedDlls = loadedDlls;
    }

    /// <summary>
    /// 啟動 worker 並完成初始化。失敗時回傳 false 與繁中原因，並確保子行程已結束。
    /// requireCuda 為 true 時，worker 若沒有真正用上 CUDA 也視為失敗。
    /// </summary>
    public static bool TryStart(
        SamWeightStatus weights,
        ComputeDeviceMode mode,
        int gpuIndex,
        int cpuThreads,
        bool requireCuda,
        out SamWorkerClient? client,
        out string error)
    {
        client = null;
        error = "";
        string exe = SamWorkerLocator.FindWorkerExe();
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            error = "找不到 SAM worker 執行檔（VzAiStudio.SamWorker.exe）。";
            return false;
        }

        string pipeName = "VzAiStudio.SamWorker." + Guid.NewGuid().ToString("N");
        Process? process = null;
        NamedPipeClientStream? pipe = null;
        IntPtr job = IntPtr.Zero;
        try
        {
            job = CreateKillOnCloseJob();
            var start = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"--pipe {pipeName} --parent-pid {Environment.ProcessId}",
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            // worker 行程不要繼承主程式的 LibTorch PATH 優先權；CUDA DLL 由 worker 自己從 sam-cuda 載入。
            process = Process.Start(start) ?? throw new SamException("無法啟動 SAM worker 行程。");
            if (job != IntPtr.Zero)
                AssignProcessToJobObject(job, process.Handle);

            StudioLogService.Default.Info($"SAM worker 啟動：pid {process.Id}｜exe {exe}｜pipe {pipeName}｜要求裝置 {mode}");

            pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.None);
            if (!WaitForPipe(pipe, process, TimeSpan.FromSeconds(20)))
            {
                error = process.HasExited
                    ? "SAM worker 啟動後立即結束。" + ReadWorkerError(process)
                    : "SAM worker 具名管道連線逾時。";
                return false;
            }

            uint id = 1;
            SamWorkerProtocol.WriteFrame(pipe, new SamWorkerFrame
            {
                Type = SamWorkerMessageType.InitRequest,
                RequestId = id,
                Payload = SamWorkerProtocol.EncodeInitRequest(new SamWorkerInitRequest
                {
                    ModelsDirectory = weights.Directory,
                    DeviceMode = (int)mode,
                    GpuIndex = gpuIndex,
                    CpuThreads = cpuThreads
                })
            });

            var frame = SamWorkerProtocol.ReadFrame(pipe);
            if (frame.Type == SamWorkerMessageType.ErrorResponse)
            {
                error = SamWorkerProtocol.DecodeError(frame.Payload);
                return false;
            }

            if (frame.Type != SamWorkerMessageType.InitResponse)
            {
                error = "SAM worker 初始化回應種類不符。";
                return false;
            }

            var init = SamWorkerProtocol.DecodeInitResponse(frame.Payload);
            if (!init.Ok)
            {
                error = string.IsNullOrWhiteSpace(init.Error) ? "SAM worker 初始化失敗。" : init.Error;
                return false;
            }

            if (requireCuda && !init.UsedCuda)
            {
                error = string.IsNullOrWhiteSpace(init.DeviceStatus)
                    ? "SAM worker 沒有使用 CUDA。"
                    : init.DeviceStatus;
                return false;
            }

            var spec = weights.Manifest?.ToSpec() ?? new SamModelSpec();
            string status = string.IsNullOrWhiteSpace(init.DeviceStatus)
                ? (init.UsedCuda ? "SAM worker 使用 CUDA GPU。" : SamDevice.CpuDefaultMessage)
                : init.DeviceStatus;
            StudioLogService.Default.Info($"SAM worker 裝置：{status}｜CUDA {(init.UsedCuda ? "是" : "否")}｜DLL {init.LoadedDlls.Count} 個");
            foreach (var dll in init.LoadedDlls)
                StudioLogService.Default.Info("SAM worker 已載入：" + dll);

            client = new SamWorkerClient(process, pipe, job, spec, status, init.UsedCuda, init.LoadedDlls);
            process = null;
            pipe = null;
            job = IntPtr.Zero;
            SamWorkerHost.Register(client);
            return true;
        }
        catch (Exception ex)
        {
            error = "SAM worker 啟動失敗：" + ex.Message;
            return false;
        }
        finally
        {
            if (client is null)
            {
                try { pipe?.Dispose(); } catch { /* 啟動失敗時關閉管道 */ }
                KillProcess(process);
                CloseJob(job);
            }
        }
    }

    public SamWorkerStatusResponse QueryStatus()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            uint id = _nextId++;
            SamWorkerProtocol.WriteFrame(_pipe, new SamWorkerFrame
            {
                Type = SamWorkerMessageType.StatusRequest,
                RequestId = id,
                Payload = []
            });
            var frame = SamWorkerProtocol.ReadFrame(_pipe);
            if (frame.Type != SamWorkerMessageType.StatusResponse)
                throw new SamException("SAM worker 狀態回應種類不符。");
            return SamWorkerProtocol.DecodeStatusResponse(frame.Payload);
        }
    }

    public SamSessionPrediction Predict(RgbImageBuffer image, SamPromptSnapshot prompts, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(prompts);
        if (!prompts.HasForeground)
            throw new SamException("請先在目標上點一個正點或拉一個框。");

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            if (_process.HasExited)
                throw new SamException("SAM worker 已結束，無法繼續標注。");

            uint id = _nextId++;
            var watch = Stopwatch.StartNew();
            SamWorkerProtocol.WriteFrame(_pipe, new SamWorkerFrame
            {
                Type = SamWorkerMessageType.PredictRequest,
                RequestId = id,
                Payload = SamWorkerProtocol.EncodePredictRequest(new SamWorkerPredictRequest
                {
                    Width = image.Width,
                    Height = image.Height,
                    Rgb = image.Rgb,
                    Points = prompts.Points,
                    Box = prompts.Box
                })
            });

            using var reg = ct.Register(() =>
            {
                // 取消時關閉管道，讓讀取中斷；呼叫端會看到取消或 worker 結束。
                try { _pipe.Dispose(); } catch { /* 取消時忽略關閉錯誤 */ }
            });

            SamWorkerFrame frame;
            try
            {
                frame = SamWorkerProtocol.ReadFrame(_pipe);
            }
            catch (Exception ex) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException("SAM 運算已取消。", ex, ct);
            }

            if (frame.Type == SamWorkerMessageType.ErrorResponse)
                throw new SamException(SamWorkerProtocol.DecodeError(frame.Payload));
            if (frame.Type != SamWorkerMessageType.PredictResponse)
                throw new SamException("SAM worker 預測回應種類不符。");

            var response = SamWorkerProtocol.DecodePredictResponse(frame.Payload);
            if (!response.Ok)
                throw new SamException(string.IsNullOrWhiteSpace(response.Error) ? "SAM worker 預測失敗。" : response.Error);
            if (response.Mask.Length != image.Width * image.Height)
                throw new SamException("SAM worker 回傳的遮罩尺寸與影像不符。");

            StudioLogService.Default.Info(
                $"SAM worker 預測完成：{response.TotalMilliseconds:0} ms｜encoder {response.EncodeMilliseconds:0} ms｜decoder {response.DecodeMilliseconds:0} ms｜{DeviceStatus}");

            return new SamSessionPrediction
            {
                Mask = response.Mask,
                Score = response.Score,
                EncodeMilliseconds = response.EncodeMilliseconds,
                DecodeMilliseconds = response.DecodeMilliseconds,
                TotalMilliseconds = watch.Elapsed.TotalMilliseconds
            };
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            SamWorkerHost.Unregister(this);
            try
            {
                if (_pipe.IsConnected)
                {
                    SamWorkerProtocol.WriteFrame(_pipe, new SamWorkerFrame
                    {
                        Type = SamWorkerMessageType.ShutdownRequest,
                        RequestId = _nextId++,
                        Payload = []
                    });
                    try { SamWorkerProtocol.ReadFrame(_pipe); } catch { /* worker 可能已先結束 */ }
                }
            }
            catch
            {
                // 關閉請求失敗時改強制結束行程。
            }

            try { _pipe.Dispose(); } catch { /* 忽略 */ }
            KillProcess(_process);
            CloseJob(_job);
            StudioLogService.Default.Info("SAM worker 已結束：pid " + _process.Id);
        }
    }

    private static bool WaitForPipe(NamedPipeClientStream pipe, Process process, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            if (process.HasExited)
                return false;
            try
            {
                pipe.Connect(200);
                return true;
            }
            catch (TimeoutException)
            {
                // worker 尚未建立管道，繼續等。
            }
            catch (IOException)
            {
                Thread.Sleep(50);
            }
        }

        return false;
    }

    private static string ReadWorkerError(Process process)
    {
        try
        {
            string err = process.StandardError.ReadToEnd();
            return string.IsNullOrWhiteSpace(err) ? "" : " " + err.Trim();
        }
        catch
        {
            return "";
        }
    }

    internal static void KillProcess(Process? process)
    {
        if (process is null)
            return;
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch
        {
            // 行程已結束時忽略。
        }
        finally
        {
            try { process.Dispose(); } catch { /* 忽略 */ }
        }
    }

    private static IntPtr CreateKillOnCloseJob()
    {
        if (!OperatingSystem.IsWindows())
            return IntPtr.Zero;
        try
        {
            IntPtr job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
                return IntPtr.Zero;
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                }
            };
            int length = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            IntPtr ptr = Marshal.AllocHGlobal(length);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                if (!SetInformationJobObject(job, 9, ptr, (uint)length))
                {
                    CloseHandle(job);
                    return IntPtr.Zero;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }

            return job;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private static void CloseJob(IntPtr job)
    {
        if (job == IntPtr.Zero)
            return;
        try { CloseHandle(job); } catch { /* 忽略 */ }
    }

    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
}

/// <summary>追蹤仍在執行的 SAM worker，主程式關閉或切換專案時全部結束。</summary>
public static class SamWorkerHost
{
    private static readonly object Gate = new();
    private static readonly List<SamWorkerClient> Clients = [];

    internal static void Register(SamWorkerClient client)
    {
        lock (Gate)
            Clients.Add(client);
    }

    internal static void Unregister(SamWorkerClient client)
    {
        lock (Gate)
            Clients.Remove(client);
    }

    /// <summary>結束所有仍由本行程啟動的 SAM worker，避免留下孤兒行程。</summary>
    public static void ShutdownAll()
    {
        SamWorkerClient[] snapshot;
        lock (Gate)
            snapshot = [.. Clients];
        foreach (var client in snapshot)
        {
            try { client.Dispose(); }
            catch (Exception ex)
            {
                StudioLogService.Default.Warn("結束 SAM worker 時發生例外：" + ex.Message);
            }
        }
    }

    /// <summary>目前仍登記中的 worker 數量，供測試確認沒有殘留。</summary>
    public static int ActiveCount
    {
        get { lock (Gate) return Clients.Count; }
    }
}
