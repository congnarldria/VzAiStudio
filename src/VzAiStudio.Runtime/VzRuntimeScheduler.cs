using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace VzAiStudio.Runtime
{
    /// <summary>VzRuntimeScheduler 排程設定。</summary>
    public sealed class VzSchedulerOptions
    {
        /// <summary>
        /// 最大並發推論 Worker 數。0 表示依本機實體核心數自動計算（並保留系統／取像／HALCON 核心）。
        /// 建議絕不超過實體核心數，避免 L1/L2/L3 快取與 AVX 暫存器互踢。
        /// </summary>
        public int MaxConcurrency { get; set; }

        /// <summary>自動計算時保留給系統／取像／HALCON 的實體核心數。預設 -1（6 核以上保留 2 核、3～5 核保留 1 核）。</summary>
        public int ReservedCoresForSystem { get; set; } = -1;

        /// <summary>
        /// 舊欄位保留相容。多模型 CPU 不再強制 intra=1，改由 VzCpuShare 依「實體核心÷CPU 模型數」分配。
        /// </summary>
        public bool DisableInternalOpenMp { get; set; } = false;

        /// <summary>工作佇列上限（0 表示無上限）。</summary>
        public int MaxQueueLength { get; set; }
    }

    /// <summary>Windows 實體核心數探測工具（優先 GetLogicalProcessorInformationEx，不依賴 WMI）。</summary>
    public static class VzCpuTopology
    {
        public static int LogicalCoreCount => Math.Max(1, Environment.ProcessorCount);

        /// <summary>取得實體 CPU 核心數（排除超執行緒 HT 重複計數）。失敗時安全回退至 LogicalCoreCount。</summary>
        public static int GetPhysicalCoreCount()
        {
            try
            {
                int fromLinux = TryGetLinuxPhysicalCores();
                if (fromLinux > 0)
                    return fromLinux;

                int fromEx = TryGetPhysicalCoresEx();
                if (fromEx > 0)
                    return fromEx;

                uint len = 0;
                GetLogicalProcessorInformation(IntPtr.Zero, ref len);
                if (len == 0)
                    return LogicalCoreCount;

                IntPtr buffer = Marshal.AllocHGlobal((int)len);
                try
                {
                    if (!GetLogicalProcessorInformation(buffer, ref len))
                        return LogicalCoreCount;

                    int structSize = Marshal.SizeOf(typeof(SYSTEM_LOGICAL_PROCESSOR_INFORMATION));
                    int count = (int)(len / (uint)structSize);
                    int physicalCores = 0;
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr ptr = IntPtr.Add(buffer, i * structSize);
                        var info = (SYSTEM_LOGICAL_PROCESSOR_INFORMATION)Marshal.PtrToStructure(
                            ptr, typeof(SYSTEM_LOGICAL_PROCESSOR_INFORMATION))!;
                        if (info.Relationship == 0) // RelationProcessorCore
                            physicalCores++;
                    }
                    return physicalCores > 0 ? physicalCores : LogicalCoreCount;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            catch
            {
                return LogicalCoreCount;
            }
        }

        /// <summary>
        /// 依實體核心數計算建議的產線推論並發上限（留出系統／取像／HALCON 緩衝核，
        /// 並在 6～8 核雙通道記憶體桌上型 CPU 上預設對齊 4 路快取甜蜜點，避免 L3 快取與 DDR 頻寬互踢）。
        /// </summary>
        public static int ComputeRecommendedWorkers(int physicalCores, int reservedCores = -1)
        {
            int cores = Math.Max(1, physicalCores);
            if (reservedCores >= 0)
                return Math.Max(1, Math.Min(cores, cores - reservedCores));
            if (cores <= 2) return 1;
            if (cores <= 5) return cores - 1;
            if (cores <= 8) return 4;
            return Math.Max(4, cores - 2);
        }

        /// <summary>Linux 以 core_id 去重，避免把邏輯處理器當成實體核心。</summary>
        private static int TryGetLinuxPhysicalCores()
        {
            try
            {
                if (!Directory.Exists("/sys/devices/system/cpu"))
                    return 0;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (int cpu = 0; cpu < 4096; cpu++)
                {
                    string corePath = "/sys/devices/system/cpu/cpu" + cpu + "/topology/core_id";
                    if (!File.Exists(corePath))
                        break;
                    string coreId = File.ReadAllText(corePath).Trim();
                    string pkgPath = "/sys/devices/system/cpu/cpu" + cpu + "/topology/physical_package_id";
                    string pkgId = File.Exists(pkgPath) ? File.ReadAllText(pkgPath).Trim() : "0";
                    seen.Add(pkgId + ":" + coreId);
                }
                return seen.Count;
            }
            catch
            {
                return 0;
            }
        }

        private static int TryGetPhysicalCoresEx()
        {
            try
            {
                uint len = 0;
                GetLogicalProcessorInformationEx(0, IntPtr.Zero, ref len); // RelationProcessorCore = 0
                if (len == 0)
                    return 0;
                IntPtr buffer = Marshal.AllocHGlobal((int)len);
                try
                {
                    if (!GetLogicalProcessorInformationEx(0, buffer, ref len))
                        return 0;
                    int cores = 0;
                    int offset = 0;
                    int total = (int)len;
                    while (offset + 8 <= total)
                    {
                        int relationship = Marshal.ReadInt32(buffer, offset);
                        int size = Marshal.ReadInt32(buffer, offset + 4);
                        if (size <= 0)
                            break;
                        if (relationship == 0)
                            cores++;
                        offset += size;
                    }
                    return cores;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            catch
            {
                return 0;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_LOGICAL_PROCESSOR_INFORMATION
        {
            public UIntPtr ProcessorMask;
            public int Relationship;
            public ulong Reserved1;
            public ulong Reserved2;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetLogicalProcessorInformation(IntPtr buffer, ref uint returnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetLogicalProcessorInformationEx(int relationshipType, IntPtr buffer, ref uint returnedLength);
    }

    /// <summary>
    /// 非 OpenMP、無綁核（不設 ProcessorAffinity）、無全域大鎖的多 .vzmodel 產線並發排程器。
    /// 設計原則：
    /// 1. CPU 推論執行緒數由 VzCpuShare 自動分配（實體核心÷CPU 模型數），不再強制 intra=1。
    /// 2. 絕不手動綁核，讓 Windows 排程器自由排程。
    /// 3. Worker 數不超過實體核心數（並預留系統／取像／HALCON 核心），避免 L1/L2/L3 快取與 AVX 暫存器互踢。
    /// 4. 同模型多 ROI 優先用 SubmitBatchAsync 湊成 Batch=N，不同相機／站別模型平行派工。
    /// </summary>
    public sealed class VzRuntimeScheduler : IDisposable
    {
        private readonly BlockingCollection<Action> _queue;
        private readonly Thread[] _workers;
        private int _activeWorkers;
        private long _completedCount;
        private bool _disposed;

        public VzRuntimeScheduler(VzSchedulerOptions? options = null)
        {
            var opt = options ?? new VzSchedulerOptions();
            PhysicalCoreCount = VzCpuTopology.GetPhysicalCoreCount();
            LogicalCoreCount = VzCpuTopology.LogicalCoreCount;
            DisableInternalOpenMp = opt.DisableInternalOpenMp;

            int targetWorkers = opt.MaxConcurrency > 0
                ? Math.Max(1, Math.Min(PhysicalCoreCount, opt.MaxConcurrency))
                : VzCpuTopology.ComputeRecommendedWorkers(PhysicalCoreCount, opt.ReservedCoresForSystem);

            MaxConcurrency = targetWorkers;

            try
            {
                VzCpuShare.PrepareBeforeNativeLoad();
            }
            catch
            {
                // 無原生 DLL 的純單元測試情境允許延後處理。
            }

            _queue = opt.MaxQueueLength > 0
                ? new BlockingCollection<Action>(opt.MaxQueueLength)
                : new BlockingCollection<Action>();

            _workers = new Thread[MaxConcurrency];
            for (int i = 0; i < MaxConcurrency; i++)
            {
                var t = new Thread(WorkerLoop)
                {
                    Name = $"VzRuntimeWorker-{i + 1}",
                    IsBackground = true
                };
                // 刻意不呼叫 Thread.BeginThreadAffinity() 或設定 ProcessorAffinity，讓 Windows 自由排程。
                t.Start();
                _workers[i] = t;
            }
        }

        /// <summary>偵測到的本機實體核心數。</summary>
        public int PhysicalCoreCount { get; }

        /// <summary>本機邏輯執行緒數。</summary>
        public int LogicalCoreCount { get; }

        /// <summary>目前排程器最大並發 Worker 數。</summary>
        public int MaxConcurrency { get; }

        /// <summary>是否已關閉 LibTorch 內部 OpenMP。</summary>
        public bool DisableInternalOpenMp { get; }

        /// <summary>目前正在執行推論的 Worker 數。</summary>
        public int ActiveWorkers => Volatile.Read(ref _activeWorkers);

        /// <summary>累計已完成推論工作數。</summary>
        public long CompletedCount => Interlocked.Read(ref _completedCount);

        /// <summary>提交單張推論工作。</summary>
        public Task<VzInspectionResult> SubmitAsync(
            VzModelSession session,
            VzCameraImage image,
            CancellationToken cancellationToken = default)
        {
            if (session == null) throw new ArgumentNullException(nameof(session));
            if (image == null) throw new ArgumentNullException(nameof(image));
            return EnqueueAsync(() => session.Inspect(image), cancellationToken);
        }

        /// <summary>提交同模型批次推論（Batch=N），將多張 ROI 一次算完以最大化快取命中率。</summary>
        public Task<VzInspectionResult[]> SubmitBatchAsync(
            VzModelSession session,
            IReadOnlyList<VzCameraImage> images,
            CancellationToken cancellationToken = default)
        {
            if (session == null) throw new ArgumentNullException(nameof(session));
            if (images == null) throw new ArgumentNullException(nameof(images));
            return EnqueueAsync(() => session.InspectBatch(images), cancellationToken);
        }

        /// <summary>同時提交多個相機／站別的獨立 .vzmodel 推論並等待全部完成。</summary>
        public Task<VzInspectionResult[]> InspectManyAsync(
            IReadOnlyList<(VzModelSession Session, VzCameraImage Image)> jobs,
            CancellationToken cancellationToken = default)
        {
            if (jobs == null) throw new ArgumentNullException(nameof(jobs));
            if (jobs.Count == 0) return Task.FromResult(Array.Empty<VzInspectionResult>());

            var tasks = new Task<VzInspectionResult>[jobs.Count];
            for (int i = 0; i < jobs.Count; i++)
                tasks[i] = SubmitAsync(jobs[i].Session, jobs[i].Image, cancellationToken);
            return Task.WhenAll(tasks);
        }

        /// <summary>平行預熱多個 .vzmodel 實例。</summary>
        public Task WarmupAllAsync(IEnumerable<VzModelSession> sessions, int iterations = 1, CancellationToken cancellationToken = default)
        {
            if (sessions == null) throw new ArgumentNullException(nameof(sessions));
            var list = sessions.ToList();
            if (list.Count == 0) return Task.CompletedTask;

            var tasks = list.Select(s => EnqueueAsync(() =>
            {
                s.Warmup(iterations);
                return true;
            }, cancellationToken)).ToArray();
            return Task.WhenAll(tasks);
        }

        /// <summary>提交任意推論委派至無鎖 Worker 池（亦可供自訂測試與壓測使用）。</summary>
        public Task<T> EnqueueAsync<T>(Func<T> work, CancellationToken cancellationToken = default)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(VzRuntimeScheduler));
            if (work == null) throw new ArgumentNullException(nameof(work));

            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetCanceled(cancellationToken);
                return tcs.Task;
            }

            _queue.Add(() =>
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(cancellationToken);
                    return;
                }
                Interlocked.Increment(ref _activeWorkers);
                try
                {
                    T result = work();
                    Interlocked.Increment(ref _completedCount);
                    tcs.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
                finally
                {
                    Interlocked.Decrement(ref _activeWorkers);
                }
            }, cancellationToken);

            return tcs.Task;
        }

        private void WorkerLoop()
        {
            foreach (var job in _queue.GetConsumingEnumerable())
            {
                try
                {
                    job();
                }
                catch
                {
                    // 例外已回傳至對應 TaskCompletionSource，Worker 執行緒持續服務後續工作。
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _queue.CompleteAdding();
            foreach (var w in _workers)
            {
                if (w.IsAlive)
                    w.Join(TimeSpan.FromSeconds(5));
            }
            _queue.Dispose();
        }
    }
}
