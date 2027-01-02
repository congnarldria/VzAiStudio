using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Newtonsoft.Json.Linq;

namespace VzAiStudio.Runtime
{
    /// <summary>
    /// 跨 .NET Framework 4.7.2 與 .NET 10 的原生 VzAiStudio.Native.dll 呼叫橋接層。
    /// 全程採顯式 UTF-8 編解碼，確保英文版 Windows（CP1252）與含中文路徑絕不亂碼。
    /// </summary>
    public static class VzNativeBridge
    {
        public const string DllName = "VzAiStudio.Native.dll";

        private static readonly object InitGate = new object();
        private static bool _dllSearchInitialized;
#if NETCOREAPP
        private static bool _resolverSet;
#endif
        private static string? _preferredNativeDirectory;
        private static string? _preferredLibTorchDirectory;

        static VzNativeBridge()
        {
            EnsureDllImportResolver();
            // 行程結束前同步已載入的 CUDA。CUDA 不可用時原生端不會為此再載入驅動。
            try { AppDomain.CurrentDomain.ProcessExit += (_, _) => ReleaseCudaRuntimeForProcessExit(); } catch { }
        }

        /// <summary>指定原生 VzAiStudio.Native.dll 與 LibTorch 搜尋目錄（可選）。</summary>
        public static string? PreferredNativeDirectory
        {
            get { lock (InitGate) return _preferredNativeDirectory; }
            set
            {
                lock (InitGate)
                {
                    _preferredNativeDirectory = string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
                    _dllSearchInitialized = false;
                }
            }
        }

        /// <summary>
        /// 在載入原生 DLL 之前指定搜尋目錄。
        /// nativeDllDirectory 放 VzAiStudio.Native.dll；libTorchDirectory 放 LibTorch DLL 或 LibTorch 根目錄。
        /// 空白表示不改該項。必須在第一次推論或探測之前呼叫。
        /// </summary>
        public static void ConfigureDllDirectories(string? nativeDllDirectory, string? libTorchDirectory)
        {
            lock (InitGate)
            {
                if (!string.IsNullOrWhiteSpace(nativeDllDirectory))
                    _preferredNativeDirectory = nativeDllDirectory!.Trim();
                if (!string.IsNullOrWhiteSpace(libTorchDirectory))
                    _preferredLibTorchDirectory = libTorchDirectory!.Trim();
                _dllSearchInitialized = false;
            }
        }

        /// <summary>確認本機系統目錄是否存在 nvcuda.dll（NVIDIA 顯示卡驅動）。無顯卡電腦不得崩潰。</summary>
        public static bool IsNvCudaPresent()
        {
            try
            {
                string sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
                return !string.IsNullOrEmpty(sys) && File.Exists(Path.Combine(sys, "nvcuda.dll"));
            }
            catch
            {
                return false;
            }
        }

        /// <summary>確保 Windows DLL 搜尋路徑包含執行目錄、PreferredNativeDirectory 與 VZ_LIBTORCH_DIR\lib。</summary>
        public static void EnsureNativeLoaded()
        {
            if (_dllSearchInitialized)
                return;

            lock (InitGate)
            {
                if (_dllSearchInitialized)
                    return;

                // 必須在預載 c10／torch_cpu／OpenMP 之前設定執行緒環境，否則 LibTorch 會開滿所有核心。
                VzCpuShare.PrepareBeforeNativeLoad();
                // 先釘住 LibTorch cu126，再讓後續 CUDA 使用者載入。沒有 nvcuda 時不會載 CUDA DLL。
                LibTorchCudaPin.PrepareProcessCudaRuntime();

                var dirs = new List<string>();
                if (!string.IsNullOrWhiteSpace(_preferredNativeDirectory) && Directory.Exists(_preferredNativeDirectory))
                    dirs.Add(_preferredNativeDirectory!);

                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                if (!string.IsNullOrWhiteSpace(baseDir) && Directory.Exists(baseDir))
                    dirs.Add(baseDir);

                string? torchLibDir = ResolveLibTorchDllDirectory(_preferredLibTorchDirectory);
                if (string.IsNullOrEmpty(torchLibDir))
                {
                    string? libTorch = Environment.GetEnvironmentVariable("VZ_LIBTORCH_DIR");
                    torchLibDir = ResolveLibTorchDllDirectory(libTorch);
                }
                if (string.IsNullOrEmpty(torchLibDir) && Directory.Exists(@"D:\third_party\libtorch\lib"))
                    torchLibDir = @"D:\third_party\libtorch\lib";
                if (!string.IsNullOrEmpty(torchLibDir))
                    dirs.Add(torchLibDir!);

                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    // 載入前先設 DLL 搜尋目錄。SetDllDirectory 維持舊行為；AddDllDirectory 讓 Native 與 LibTorch 可分開放。
                    try
                    {
                        if (!string.IsNullOrEmpty(torchLibDir))
                            SetDllDirectoryW(torchLibDir!);
                    }
                    catch { }

                    try
                    {
                        foreach (var d in dirs)
                        {
                            if (Directory.Exists(d))
                                AddDllDirectory(d);
                        }
                    }
                    catch { }

                    try
                    {
                        string currentPath = Environment.GetEnvironmentVariable("PATH") ?? "";
                        var toPrepend = new List<string>();
                        foreach (var d in dirs)
                        {
                            if (currentPath.IndexOf(d, StringComparison.OrdinalIgnoreCase) < 0)
                                toPrepend.Add(d);
                        }
                        if (toPrepend.Count > 0)
                            Environment.SetEnvironmentVariable("PATH", string.Join(";", toPrepend) + ";" + currentPath);
                    }
                    catch { }

                    // 先預載 LibTorch 核心相依（c10.dll / torch_cpu.dll），確保 .NET Framework 4.7.2 行程不因相依搜尋順序失敗。
                    if (!string.IsNullOrEmpty(torchLibDir))
                    {
                        string c10 = Path.Combine(torchLibDir!, "c10.dll");
                        if (File.Exists(c10)) LoadLibraryW(c10);
                        string tcpu = Path.Combine(torchLibDir!, "torch_cpu.dll");
                        if (File.Exists(tcpu)) LoadLibraryW(tcpu);
                    }

                    // 優先從已知目錄預載 VzAiStudio.Native.dll
                    foreach (var d in dirs)
                    {
                        string candidate = Path.Combine(d, DllName);
                        if (File.Exists(candidate))
                        {
                            IntPtr handle = LoadLibraryW(candidate);
                            if (handle != IntPtr.Zero)
                                break;
                        }
                    }
                }
                else
                {
                    // Linux：把 LibTorch lib 目錄加入 LD_LIBRARY_PATH，並以解析器載入 VzAiStudio.Native.so。
                    try
                    {
                        string current = Environment.GetEnvironmentVariable("LD_LIBRARY_PATH") ?? "";
                        var prepend = new List<string>();
                        foreach (var d in dirs)
                        {
                            if (current.IndexOf(d, StringComparison.Ordinal) < 0)
                                prepend.Add(d);
                        }
                        if (prepend.Count > 0)
                            Environment.SetEnvironmentVariable("LD_LIBRARY_PATH", string.Join(":", prepend) + (string.IsNullOrEmpty(current) ? "" : ":" + current));
                    }
                    catch { }
                    EnsureDllImportResolver();
                }

                NativeDllLoadLog.WriteLoadedNativeModules();
                NativeDllLoadLog.WriteOne(DllName);

                _dllSearchInitialized = true;
            }
        }

        /// <summary>
        /// 行程結束前同步 CUDA。只有 torch_cuda／cudart／nvcuda 已經在行程內時才呼叫原生釋放。
        /// 舊版 DLL 沒有此匯出時略過。CUDA 不可用且從未載入驅動時直接返回。
        /// </summary>
        public static void ReleaseCudaRuntimeForProcessExit()
        {
            try
            {
                if (!LibTorchCudaPin.TryGetLoadedModulePath("torch_cuda.dll", out _) &&
                    !LibTorchCudaPin.TryGetLoadedModulePath("cudart64_12.dll", out _) &&
                    !LibTorchCudaPin.TryGetLoadedModulePath("nvcuda.dll", out _))
                    return;
                EnsureNativeLoaded();
                vz_release_cuda_runtime();
            }
            catch (EntryPointNotFoundException)
            {
            }
            catch (DllNotFoundException)
            {
            }
            catch
            {
            }
        }

        /// <summary>釋放指定權重路徑在原生推論快取中的模型。舊版原生 DLL 沒有此匯出時安靜略過。</summary>
        public static void ReleaseModelCache(string weightsPath)
        {
            if (string.IsNullOrWhiteSpace(weightsPath))
                return;
            try
            {
                EnsureNativeLoaded();
                IntPtr ptr = StringToUtf8Ptr(weightsPath);
                try
                {
                    vz_release_model_cache(ptr);
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
            }
            catch (EntryPointNotFoundException)
            {
                // 舊版 VzAiStudio.Native.dll 沒有此匯出，維持舊行為。
            }
            catch (DllNotFoundException)
            {
            }
        }

        /// <summary>目前分割推論快取中的模型數。舊版原生 DLL 回傳 -1。</summary>
        public static int SegModelCacheCount()
        {
            try
            {
                EnsureNativeLoaded();
                return vz_seg_model_cache_count();
            }
            catch (EntryPointNotFoundException)
            {
                return -1;
            }
            catch
            {
                return -1;
            }
        }

        /// <summary>探測原生引擎與 CUDA／CPU 狀態。</summary>
        public static VzNativeProbeResult ProbeDevice()
        {
            var res = new VzNativeProbeResult { NvCudaPresent = IsNvCudaPresent() };
            try
            {
                EnsureNativeLoaded();
                int rc = vz_probe_device(out IntPtr ptr);
                string json = PtrToUtf8StringAndFree(ptr);
                if (rc != 0)
                {
                    res.DllLoaded = true;
                    res.Message = ReadLastError() ?? "探測原生裝置失敗。";
                    return res;
                }

                res.DllLoaded = true;
                var obj = JObject.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
                res.HasLibTorch = obj.Value<bool?>("hasLibTorch") ?? false;
                res.CudaAvailable = obj.Value<bool?>("cudaAvailable") ?? false;
                res.LibTorchHasCuda = obj.Value<bool?>("libtorchHasCuda") ?? false;
                res.DeviceCount = obj.Value<int?>("deviceCount") ?? 0;
                res.DeviceName = obj.Value<string>("deviceName") ?? "";
                res.TorchVersion = obj.Value<string>("torchVersion") ?? "";
                res.VramTotalMb = obj.Value<double?>("vramTotalMb") ?? 0;
                res.VramFreeMb = obj.Value<double?>("vramFreeMb") ?? 0;
                res.ResolvedDevice = obj.Value<string>("resolvedDevice") ?? (res.CudaAvailable ? "cuda" : "cpu");
                res.Message = obj.Value<string>("message") ?? "";
                if (res.HasLibTorch && !res.CudaAvailable && string.IsNullOrWhiteSpace(res.Message))
                    res.Message = "未偵測到可用 CUDA 顯卡，自動改用 CPU 執行（FP32）。";
                return res;
            }
            catch (DllNotFoundException ex)
            {
                res.DllLoaded = false;
                res.Message = "找不到 VzAiStudio.Native.dll 或其相依 LibTorch DLL：" + ex.Message;
                return res;
            }
            catch (Exception ex)
            {
                res.DllLoaded = false;
                res.Message = "載入原生引擎失敗：" + ex.Message;
                return res;
            }
        }

        /// <summary>
        /// 設定 CPU 執行緒模式。intraOp &gt; 0 為固定 N；0 為自動（實體核心÷CPU 模型數）。inter-op 固定為 1。
        /// </summary>
        public static void SetCpuThreads(int intraOp, int interOp = 1)
        {
            EnsureNativeLoaded();
            int rc = vz_set_cpu_threads(intraOp, interOp);
            if (rc != 0)
                throw new VzRuntimeException(ReadLastError() ?? "設定 LibTorch CPU 執行緒數失敗。");
        }

        /// <summary>查詢目前 LibTorch CPU 內部執行緒數。</summary>
        public static (int IntraOp, int InterOp) GetCpuThreads()
        {
            EnsureNativeLoaded();
            vz_get_cpu_threads(out int intra, out int inter);
            return (intra, inter);
        }

        /// <summary>重設目前執行緒的原生推論診斷累計。舊版 DLL 沒有此匯出時略過。</summary>
        public static void ResetInferDiag()
        {
            try
            {
                EnsureNativeLoaded();
                vz_infer_diag_reset_thread();
            }
            catch (EntryPointNotFoundException)
            {
            }
            catch (DllNotFoundException)
            {
            }
        }

        /// <summary>讀取目前執行緒最近一次與累計的原生推論診斷 JSON。失敗時回傳空物件。</summary>
        public static string ReadInferDiagJson()
        {
            try
            {
                EnsureNativeLoaded();
                int rc = vz_infer_diag_thread_json(out IntPtr ptr);
                string json = PtrToUtf8StringAndFree(ptr);
                if (rc != 0 || string.IsNullOrWhiteSpace(json))
                    return "{}";
                return json;
            }
            catch (EntryPointNotFoundException)
            {
                return "{}";
            }
            catch (DllNotFoundException)
            {
                return "{}";
            }
        }

        /// <summary>呼叫原生批次分割推論（支援 fastDecision=true 免複製機率圖或完整 float32 機率圖）。</summary>
        public static string InferSegmentationBatch(
            string configJson,
            byte[] contiguousImages,
            int batchCount,
            int width,
            int height,
            int channels,
            float[]? outProbs)
        {
            EnsureNativeLoaded();
            IntPtr cfgPtr = StringToUtf8Ptr(configJson);
            try
            {
                int outLen = outProbs?.Length ?? 0;
                int rc = vz_infer_segmentation_batch(
                    cfgPtr,
                    contiguousImages,
                    batchCount,
                    width,
                    height,
                    channels,
                    outProbs,
                    outLen,
                    out IntPtr outJsonPtr);
                string json = PtrToUtf8StringAndFree(outJsonPtr);
                if (rc != 0)
                    throw new VzRuntimeException(ReadLastError() ?? $"原生批次分割推論失敗（代碼 {rc}）。");
                return json;
            }
            finally
            {
                if (cfgPtr != IntPtr.Zero)
                    Marshal.FreeHGlobal(cfgPtr);
            }
        }

        /// <summary>呼叫原生極速判定分割推論（不回傳整張機率圖）。</summary>
        public static string InferSegmentationFast(
            string configJson,
            byte[] image,
            int width,
            int height,
            int channels)
        {
            EnsureNativeLoaded();
            IntPtr cfgPtr = StringToUtf8Ptr(configJson);
            try
            {
                int rc = vz_infer_segmentation_fast(cfgPtr, image, width, height, channels, out IntPtr outJsonPtr);
                string json = PtrToUtf8StringAndFree(outJsonPtr);
                if (rc != 0)
                    throw new VzRuntimeException(ReadLastError() ?? $"原生極速分割推論失敗（代碼 {rc}）。");
                return json;
            }
            finally
            {
                if (cfgPtr != IntPtr.Zero)
                    Marshal.FreeHGlobal(cfgPtr);
            }
        }

        /// <summary>呼叫原生檢測推論。</summary>
        public static string InferDetection(string configJson, byte[] image, int width, int height, int channels) =>
            CallImageJson(configJson, image, width, height, channels, vz_infer_detection, "檢測");

        /// <summary>呼叫原生分類推論。</summary>
        public static string InferClassification(string configJson, byte[] image, int width, int height, int channels, float[] cam)
        {
            EnsureNativeLoaded();
            IntPtr cfgPtr = StringToUtf8Ptr(configJson);
            try
            {
                int rc = vz_infer_classification(cfgPtr, image, width, height, channels, cam, cam.Length, out IntPtr outJsonPtr);
                string json = PtrToUtf8StringAndFree(outJsonPtr);
                if (rc != 0)
                    throw new VzRuntimeException(ReadLastError() ?? $"原生分類推論失敗（代碼 {rc}）。");
                return json;
            }
            finally
            {
                if (cfgPtr != IntPtr.Zero)
                    Marshal.FreeHGlobal(cfgPtr);
            }
        }

        /// <summary>呼叫原生定位推論。</summary>
        public static string InferLocation(string configJson, byte[] image, int width, int height, int channels) =>
            CallImageJson(configJson, image, width, height, channels, vz_infer_location, "定位");

        /// <summary>呼叫原生 OCR 推論。</summary>
        public static string InferOcr(string configJson, byte[] image, int width, int height, int channels) =>
            CallImageJson(configJson, image, width, height, channels, vz_infer_ocr, "OCR");

        /// <summary>呼叫原生非監督分割推論。</summary>
        public static string InferUnsuperSeg(string configJson, byte[] image, int width, int height, int channels, float[] scores)
        {
            EnsureNativeLoaded();
            IntPtr cfgPtr = StringToUtf8Ptr(configJson);
            try
            {
                int rc = vz_infer_unsuper_seg(cfgPtr, image, width, height, channels, scores, scores.Length, out IntPtr outJsonPtr);
                string json = PtrToUtf8StringAndFree(outJsonPtr);
                if (rc != 0)
                    throw new VzRuntimeException(ReadLastError() ?? $"原生非監督分割推論失敗（代碼 {rc}）。");
                return json;
            }
            finally
            {
                if (cfgPtr != IntPtr.Zero)
                    Marshal.FreeHGlobal(cfgPtr);
            }
        }

        /// <summary>呼叫原生非監督分類推論。</summary>
        public static string InferUnsuperCls(string configJson, byte[] image, int width, int height, int channels, float[] scores)
        {
            EnsureNativeLoaded();
            IntPtr cfgPtr = StringToUtf8Ptr(configJson);
            try
            {
                int rc = vz_infer_unsuper_cls(cfgPtr, image, width, height, channels, scores, scores.Length, out IntPtr outJsonPtr);
                string json = PtrToUtf8StringAndFree(outJsonPtr);
                if (rc != 0)
                    throw new VzRuntimeException(ReadLastError() ?? $"原生非監督分類推論失敗（代碼 {rc}）。");
                return json;
            }
            finally
            {
                if (cfgPtr != IntPtr.Zero)
                    Marshal.FreeHGlobal(cfgPtr);
            }
        }

        private delegate int ImageJsonFn(IntPtr configJson, byte[] image, int width, int height, int channels, out IntPtr outJson);

        private static string CallImageJson(string configJson, byte[] image, int width, int height, int channels, ImageJsonFn fn, string moduleName)
        {
            EnsureNativeLoaded();
            IntPtr cfgPtr = StringToUtf8Ptr(configJson);
            try
            {
                int rc = fn(cfgPtr, image, width, height, channels, out IntPtr outJsonPtr);
                string json = PtrToUtf8StringAndFree(outJsonPtr);
                if (rc != 0)
                    throw new VzRuntimeException(ReadLastError() ?? $"原生{moduleName}推論失敗（代碼 {rc}）。");
                return json;
            }
            finally
            {
                if (cfgPtr != IntPtr.Zero)
                    Marshal.FreeHGlobal(cfgPtr);
            }
        }

        private static void EnsureDllImportResolver()
        {
#if NETCOREAPP
            if (_resolverSet)
                return;
            lock (InitGate)
            {
                if (_resolverSet)
                    return;
                NativeLibrary.SetDllImportResolver(typeof(VzNativeBridge).Assembly, ResolveNativeLibrary);
                _resolverSet = true;
            }
#endif
        }

#if NETCOREAPP
        private static IntPtr ResolveNativeLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        {
            if (!string.Equals(libraryName, DllName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(libraryName, "VzAiStudio.Native", StringComparison.OrdinalIgnoreCase))
                return IntPtr.Zero;

            foreach (var candidate in CandidateNativePaths())
            {
                if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var handle))
                    return handle;
            }

            return IntPtr.Zero;
        }

        private static IEnumerable<string> CandidateNativePaths()
        {
            var names = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? new[] { "VzAiStudio.Native.dll" }
                : new[] { "VzAiStudio.Native.so", "libVzAiStudio.Native.so" };
            var dirs = new List<string>();
            if (!string.IsNullOrWhiteSpace(_preferredNativeDirectory))
                dirs.Add(_preferredNativeDirectory!);
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            if (!string.IsNullOrWhiteSpace(baseDir))
                dirs.Add(baseDir);
            string? preferredTorch = ResolveLibTorchDllDirectory(_preferredLibTorchDirectory);
            if (!string.IsNullOrEmpty(preferredTorch))
                dirs.Add(preferredTorch!);
            string? env = Environment.GetEnvironmentVariable("VZ_LIBTORCH_DIR");
            if (!string.IsNullOrWhiteSpace(env))
            {
                dirs.Add(env!);
                dirs.Add(Path.Combine(env!, "lib"));
            }

            foreach (var dir in dirs)
            {
                foreach (var name in names)
                    yield return Path.Combine(dir, name);
            }
        }
#endif

        /// <summary>呼叫原生真實模型前向速度基準測試（不落盤）。</summary>
        public static string BenchmarkInferenceSpeed(string configJson)
        {
            EnsureNativeLoaded();
            IntPtr cfgPtr = StringToUtf8Ptr(configJson);
            try
            {
                int rc = vz_benchmark_inference_speed(cfgPtr, out IntPtr outJsonPtr);
                string json = PtrToUtf8StringAndFree(outJsonPtr);
                if (rc != 0)
                    throw new VzRuntimeException(ReadLastError() ?? $"原生推論速度量測失敗（代碼 {rc}）。");
                return json;
            }
            finally
            {
                if (cfgPtr != IntPtr.Zero)
                    Marshal.FreeHGlobal(cfgPtr);
            }
        }

        /// <summary>建立純 ASCII 暫存目錄，防止英文版 Windows（CP1252）與非 ASCII 使用者名稱造成 LibTorch 路徑錯誤。</summary>
        public static string CreateAsciiTempDirectory(string prefix = "vzrt")
        {
            string baseTemp = Path.GetTempPath();
            if (!IsPureAscii(baseTemp))
            {
                string publicDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VzAiRt");
                baseTemp = IsPureAscii(publicDir) ? publicDir : @"C:\VzAiRt";
            }
            string root = Path.Combine(baseTemp, "VzAiRt");
            string dir = Path.Combine(root, prefix + "_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        /// <summary>把使用者給的 LibTorch 路徑解析成實際放 DLL 的目錄。</summary>
        private static string? ResolveLibTorchDllDirectory(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;
            string root = path!.Trim();
            if (Directory.Exists(root) && File.Exists(Path.Combine(root, "c10.dll")))
                return root;
            string lib = Path.Combine(root, "lib");
            if (Directory.Exists(lib))
                return lib;
            return Directory.Exists(root) ? root : null;
        }

        internal static bool IsPureAscii(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] > 127) return false;
            }
            return true;
        }

        private static string? ReadLastError()
        {
            try
            {
                IntPtr p = vz_get_last_error();
                if (p == IntPtr.Zero) return null;
                string s = PtrToUtf8String(p);
                return string.IsNullOrWhiteSpace(s) ? null : s;
            }
            catch
            {
                return null;
            }
        }

        private static IntPtr StringToUtf8Ptr(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text ?? "");
            IntPtr ptr = Marshal.AllocHGlobal(bytes.Length + 1);
            if (bytes.Length > 0)
                Marshal.Copy(bytes, 0, ptr, bytes.Length);
            Marshal.WriteByte(ptr, bytes.Length, 0);
            return ptr;
        }

        private static string PtrToUtf8StringAndFree(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return "";
            try
            {
                return Pipeline.VzJsonSafe.Sanitize(PtrToUtf8String(ptr));
            }
            finally
            {
                vz_free_string(ptr);
            }
        }

        private static string PtrToUtf8String(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return "";
            int len = 0;
            while (Marshal.ReadByte(ptr, len) != 0)
                len++;
            if (len == 0) return "";
            // 推論 JSON 每張都會配置；走執行緒池可降低大型物件堆積壓力。
            byte[] bytes = VzInferBufferPool.RentBytes(len);
            try
            {
                Marshal.Copy(ptr, bytes, 0, len);
                return Encoding.UTF8.GetString(bytes, 0, len);
            }
            finally
            {
                VzInferBufferPool.ReturnBytes(bytes);
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string lpLibFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetDllDirectoryW(string lpPathName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr AddDllDirectory(string lpPathName);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr vz_get_last_error();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void vz_free_string(IntPtr s);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int vz_probe_device(out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int vz_release_cuda_runtime();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void vz_cpu_share_set_peer_models(int models);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int vz_cpu_share_peer_model_count();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int vz_set_cpu_threads(int intraOp, int interOp);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int vz_get_cpu_threads(out int outIntraOp, out int outInterOp);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int vz_release_model_cache(IntPtr weightsUtf8);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int vz_seg_model_cache_count();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void vz_infer_diag_reset_thread();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int vz_infer_diag_thread_json(out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int vz_benchmark_inference_speed(IntPtr configJson, out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int vz_infer_segmentation_batch(
            IntPtr configJson,
            byte[] images,
            int batchCount,
            int width,
            int height,
            int channels,
            float[]? outProbs,
            int outProbsLen,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int vz_infer_segmentation_fast(
            IntPtr configJson,
            byte[] image,
            int width,
            int height,
            int channels,
            out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int vz_infer_detection(
            IntPtr configJson, byte[] image, int width, int height, int channels, out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int vz_infer_classification(
            IntPtr configJson, byte[] image, int width, int height, int channels, float[] outCam, int outCamLen, out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int vz_infer_location(
            IntPtr configJson, byte[] image, int width, int height, int channels, out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int vz_infer_ocr(
            IntPtr configJson, byte[] image, int width, int height, int channels, out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int vz_infer_unsuper_seg(
            IntPtr configJson, byte[] image, int width, int height, int channels, float[] outScore, int outScoreLen, out IntPtr outJson);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int vz_infer_unsuper_cls(
            IntPtr configJson, byte[] image, int width, int height, int channels, float[] outScore, int outScoreLen, out IntPtr outJson);
    }
}
