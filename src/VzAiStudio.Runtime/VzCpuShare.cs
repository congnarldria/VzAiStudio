using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace VzAiStudio.Runtime
{
    /// <summary>
    /// 多模型 CPU 推論的核心分配：不加跨模型鎖、不綁核。
    /// 自動模式為 max(1, 實體核心 ÷ 目前開著的 CPU 模型數)；GPU 模型不計入。
    /// </summary>
    public static class VzCpuShare
    {
        private static readonly object InitGate = new object();
        private static bool _prepared;
        private static bool _nativeReady;
        private static int _physicalCores;
        private static bool _envLocked;
        private static int _fixedThreads;
        private static int _cpuModels;
        private static int _peerModels;
        private static int _lastLoggedN = -1;
        private static int _lastLoggedM = -1;
        private static int _lastLoggedK = -1;

        /// <summary>CPU 執行緒：自動（核心÷模型數）。</summary>
        public const string ModeAuto = "auto";

        /// <summary>CPU 執行緒：固定 N。</summary>
        public const string ModeFixed = "fixed";

        /// <summary>
        /// 在載入 LibTorch／OpenMP 之前呼叫。偵測實體核心，必要時設定環境變數，並寫入 studio.log。
        /// </summary>
        public static void PrepareBeforeNativeLoad()
        {
            if (_prepared)
                return;
            lock (InitGate)
            {
                if (_prepared)
                    return;

                _physicalCores = VzCpuTopology.GetPhysicalCoreCount();
                string omp = Environment.GetEnvironmentVariable("OMP_NUM_THREADS") ?? "";
                string mkl = Environment.GetEnvironmentVariable("MKL_NUM_THREADS") ?? "";
                _envLocked = !string.IsNullOrWhiteSpace(omp) || !string.IsNullOrWhiteSpace(mkl);
                // 先記下機器原本有沒有設執行緒，避免稍後寫入的一半核心預設被原生 DLL 誤判。
                TrySetEnv("VZ_CPU_SHARE_ENV_LOCKED", _envLocked ? "1" : "0");

                // 兩個模型同時推論時，OpenMP 預設主動自旋會互相搶核，牆鐘拉長但執行緒 CPU 時間不高。
                // 機器若已指定等待策略則不覆寫。必須在載入 LibTorch／OpenMP 之前設定。
                TrySetEnvIfEmpty("OMP_WAIT_POLICY", "PASSIVE");
                TrySetEnvIfEmpty("KMP_BLOCKTIME", "0");

                if (_envLocked)
                {
                    WriteStudioLog("CPU 拓樸：實體核心 " + _physicalCores +
                        "。偵測到機器已設定 OMP_NUM_THREADS=" + omp +
                        "、MKL_NUM_THREADS=" + mkl +
                        "，依機器設定執行，不自動分配。");
                }
                else
                {
                    int half = Math.Max(1, _physicalCores / 2);
                    TrySetEnvIfEmpty("OMP_NUM_THREADS", half.ToString());
                    TrySetEnvIfEmpty("MKL_NUM_THREADS", half.ToString());
                    WriteStudioLog("CPU 拓樸：實體核心 " + _physicalCores +
                        "。未設定 OMP_NUM_THREADS／MKL_NUM_THREADS，已在載入 LibTorch／OpenMP 前將預設執行緒設為實體核心的一半（" +
                        half + "）。推論時再依「實體核心÷CPU 模型數」於各推論執行緒分配。");
                }
                TrySetEnv("VZ_CPU_SHARE_TOPOLOGY_LOGGED", "1");

                _prepared = true;
            }
        }

        /// <summary>原生 DLL 載入後同步初始化。DLL 不存在時仍可用 C# 計算。</summary>
        public static void EnsureNative()
        {
            PrepareBeforeNativeLoad();
            if (_nativeReady)
                return;
            lock (InitGate)
            {
                if (_nativeReady)
                    return;
                try
                {
                    VzNativeBridge.EnsureNativeLoaded();
                    Native.vz_cpu_share_init();
                    _physicalCores = Math.Max(1, Native.vz_cpu_share_physical_cores());
                    _envLocked = Native.vz_cpu_share_env_locked() != 0;
                    if (_fixedThreads > 0)
                        Native.vz_set_cpu_threads(_fixedThreads, 1);
                    if (_peerModels > 0)
                        Native.vz_cpu_share_set_peer_models(_peerModels);
                    _nativeReady = true;
                }
                catch
                {
                    _nativeReady = false;
                }
            }
        }

        /// <summary>實體核心數。</summary>
        public static int PhysicalCores
        {
            get
            {
                PrepareBeforeNativeLoad();
                return Math.Max(1, _physicalCores);
            }
        }

        /// <summary>機器是否已設定 OMP／MKL 執行緒，此時不自動分配。</summary>
        public static bool EnvLocked
        {
            get
            {
                PrepareBeforeNativeLoad();
                return _envLocked;
            }
        }

        /// <summary>目前開著的 CPU 模型數。</summary>
        public static int CpuModelCount
        {
            get
            {
                EnsureNative();
                if (_nativeReady)
                {
                    try { return Math.Max(0, Native.vz_cpu_share_cpu_model_count()); }
                    catch { }
                }
                return Math.Max(0, _cpuModels);
            }
        }

        /// <summary>設定固定執行緒數；0 表示自動。</summary>
        public static void SetFixedThreads(int threads)
        {
            _fixedThreads = threads < 0 ? 0 : Math.Min(threads, 256);
            EnsureNative();
            if (_nativeReady)
            {
                try { Native.vz_set_cpu_threads(_fixedThreads, 1); }
                catch { }
            }
        }

        /// <summary>計算自動 intra-op 執行緒數。模型數為 0 時以 1 計，避免除以零。</summary>
        public static int ComputeIntraThreads(int physicalCores, int cpuModels)
        {
            int cores = Math.Max(1, physicalCores);
            int models = cpuModels <= 0 ? 1 : cpuModels;
            return Math.Max(1, cores / models);
        }

        /// <summary>
        /// 依目前模式計算本行程每個 CPU 模型應使用的執行緒數。
        /// 機器已設定 OMP／MKL 時回傳環境值（無法解析則回傳實體核心數）。
        /// </summary>
        public static int ResolveThreads(int cpuModels, int fixedThreads = 0)
        {
            PrepareBeforeNativeLoad();
            if (_envLocked)
            {
                string raw = Environment.GetEnvironmentVariable("OMP_NUM_THREADS") ?? "";
                if (string.IsNullOrWhiteSpace(raw))
                    raw = Environment.GetEnvironmentVariable("MKL_NUM_THREADS") ?? "";
                int n;
                if (int.TryParse(raw, out n) && n > 0)
                    return Math.Min(n, 256);
                return PhysicalCores;
            }
            if (fixedThreads > 0)
                return Math.Max(1, Math.Min(fixedThreads, 256));
            int share = Math.Max(cpuModels, PeerModelCount);
            return ComputeIntraThreads(PhysicalCores, share);
        }

        /// <summary>跨行程同時跑時的整機 CPU 模型數；0 表示只看本行程。</summary>
        public static int PeerModelCount
        {
            get
            {
                PrepareBeforeNativeLoad();
                if (_peerModels > 0)
                    return _peerModels;
                string raw = Environment.GetEnvironmentVariable("VZ_CPU_SHARE_MODELS") ?? "";
                int n;
                if (int.TryParse(raw, out n) && n > 0)
                    return Math.Min(n, 256);
                return 0;
            }
        }

        /// <summary>設定跨行程整機 CPU 模型數。兩個獨立行程各跑一個模型時應設為 2。</summary>
        public static void SetPeerModels(int models)
        {
            _peerModels = models < 0 ? 0 : Math.Min(models, 256);
            try
            {
                if (_peerModels > 0)
                    Environment.SetEnvironmentVariable("VZ_CPU_SHARE_MODELS", _peerModels.ToString());
                else
                    Environment.SetEnvironmentVariable("VZ_CPU_SHARE_MODELS", null);
            }
            catch
            {
            }
            EnsureNative();
            if (_nativeReady)
            {
                try { Native.vz_cpu_share_set_peer_models(_peerModels); }
                catch { }
            }
        }

        /// <summary>登記 CPU 或 GPU session。GPU 不計入分配。</summary>
        public static int RegisterSession(bool isCpu)
        {
            EnsureNative();
            if (_nativeReady)
            {
                try { return Native.vz_cpu_share_register_session(isCpu ? 1 : 0); }
                catch { }
            }
            if (isCpu)
            {
                int m = System.Threading.Interlocked.Increment(ref _cpuModels);
                LogAllocationIfChanged(m);
            }
            return isCpu ? 1 : 2;
        }

        /// <summary>取消登記 session。</summary>
        public static void UnregisterSession(int token, bool isCpu)
        {
            if (token <= 0)
                return;
            EnsureNative();
            if (_nativeReady)
            {
                try { Native.vz_cpu_share_unregister_session(token); }
                catch { }
                return;
            }
            if (isCpu)
            {
                int m = System.Threading.Interlocked.Decrement(ref _cpuModels);
                if (m < 0)
                {
                    System.Threading.Interlocked.Exchange(ref _cpuModels, 0);
                    m = 0;
                }
                LogAllocationIfChanged(m);
            }
        }

        /// <summary>在目前推論執行緒套用分配，回傳本執行緒實際執行緒數。</summary>
        public static int ApplyInferThreads()
        {
            EnsureNative();
            if (_nativeReady)
            {
                try { return Native.vz_cpu_share_apply_infer_threads(); }
                catch { }
            }
            return ResolveThreads(Math.Max(1, _cpuModels), _fixedThreads);
        }

        /// <summary>查詢目前執行緒實際使用的執行緒數。</summary>
        public static int ThisThreadThreads()
        {
            EnsureNative();
            if (_nativeReady)
            {
                try { return Native.vz_cpu_share_this_thread_threads(); }
                catch { }
            }
            return ResolveThreads(Math.Max(1, _cpuModels), _fixedThreads);
        }

        /// <summary>測試用：只改目前執行緒的 OpenMP 執行緒數。</summary>
        public static void SetThisThreadThreads(int n)
        {
            EnsureNative();
            if (_nativeReady)
            {
                try { Native.vz_cpu_share_set_this_thread_threads(n); }
                catch { }
            }
        }

        private static void LogAllocationIfChanged(int models)
        {
            int n = PhysicalCores;
            int k = ResolveThreads(models, _fixedThreads);
            if (n == _lastLoggedN && models == _lastLoggedM && k == _lastLoggedK)
                return;
            _lastLoggedN = n;
            _lastLoggedM = models;
            _lastLoggedK = k;
            WriteStudioLog("CPU 分配：實體核心 " + n + "，同時開著 " + models + " 個 CPU 模型，每個 " + k + " 條執行緒");
        }

        private static void TrySetEnvIfEmpty(string name, string value)
        {
            try
            {
                string cur = Environment.GetEnvironmentVariable(name) ?? "";
                if (string.IsNullOrWhiteSpace(cur))
                    TrySetEnv(name, value);
            }
            catch
            {
            }
        }

        private static void TrySetEnv(string name, string value)
        {
            try { Environment.SetEnvironmentVariable(name, value); }
            catch { }
            // Linux 上 .NET 的 SetEnvironmentVariable 不一定寫進原生 getenv 看得到的環境，
            // 必須再呼叫 setenv，原生 DLL 才能讀到鎖定標記與一半核心預設。
            try
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    SetEnvironmentVariableW(name, value);
                else
                    setenv(name, value, 1);
            }
            catch
            {
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetEnvironmentVariableW(string lpName, string lpValue);

        [DllImport("libc", CallingConvention = CallingConvention.Cdecl)]
        private static extern int setenv(string name, string value, int overwrite);

        internal static void WriteStudioLog(string message)
        {
            try
            {
                string dir = StudioAppPaths.LogsDirectory();
                Directory.CreateDirectory(dir);
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "\t資訊\t" + message + Environment.NewLine;
                File.AppendAllText(Path.Combine(dir, "studio.log"), line, new UTF8Encoding(false));
            }
            catch
            {
            }
        }

        private static class Native
        {
            [DllImport(VzNativeBridge.DllName, CallingConvention = CallingConvention.Cdecl)]
            public static extern int vz_cpu_share_init();

            [DllImport(VzNativeBridge.DllName, CallingConvention = CallingConvention.Cdecl)]
            public static extern int vz_cpu_share_physical_cores();

            [DllImport(VzNativeBridge.DllName, CallingConvention = CallingConvention.Cdecl)]
            public static extern int vz_cpu_share_env_locked();

            [DllImport(VzNativeBridge.DllName, CallingConvention = CallingConvention.Cdecl)]
            public static extern int vz_cpu_share_register_session(int isCpu);

            [DllImport(VzNativeBridge.DllName, CallingConvention = CallingConvention.Cdecl)]
            public static extern void vz_cpu_share_unregister_session(int token);

            [DllImport(VzNativeBridge.DllName, CallingConvention = CallingConvention.Cdecl)]
            public static extern int vz_cpu_share_cpu_model_count();

            [DllImport(VzNativeBridge.DllName, CallingConvention = CallingConvention.Cdecl)]
            public static extern void vz_cpu_share_set_peer_models(int models);

            [DllImport(VzNativeBridge.DllName, CallingConvention = CallingConvention.Cdecl)]
            public static extern int vz_cpu_share_apply_infer_threads();

            [DllImport(VzNativeBridge.DllName, CallingConvention = CallingConvention.Cdecl)]
            public static extern int vz_cpu_share_this_thread_threads();

            [DllImport(VzNativeBridge.DllName, CallingConvention = CallingConvention.Cdecl)]
            public static extern void vz_cpu_share_set_this_thread_threads(int n);

            [DllImport(VzNativeBridge.DllName, CallingConvention = CallingConvention.Cdecl)]
            public static extern int vz_set_cpu_threads(int intraOp, int interOp);
        }
    }
}
