using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace VzAiStudio.Runtime
{
    /// <summary>
    /// 把 LibTorch CUDA 執行期釘在 VZ_LIBTORCH_DIR\lib 的 cu126 DLL。
    /// 先載 LibTorch，避免 sam-cuda 的 CUDA 12.8 以相同檔名佔住行程。
    /// 沒有 nvcuda.dll 時只設搜尋目錄與 CUBLAS 環境變數，不載 CUDA DLL，不得崩潰。
    /// CUBLAS_WORKSPACE_CONFIG 必須同時寫入 Win32 環境與 CRT（_putenv_s），
    /// 否則 cuBLAS 的 getenv 看不到 C# Environment 設的值。
    /// </summary>
    public static class LibTorchCudaPin
    {
        public const string CublasWorkspaceConfig = ":4096:8";

        /// <summary>LibTorch cu126 會依檔名載入的 CUDA 執行期。必須從 libtorch\lib 以完整路徑預載。</summary>
        public static readonly string[] Cu126RuntimeDllNames =
        {
            "cudart64_12.dll",
            "cublas64_12.dll",
            "cublasLt64_12.dll",
            "cufft64_11.dll",
            "curand64_10.dll",
            "cusolver64_11.dll",
            "cusparse64_12.dll",
            "nvrtc64_120_0.dll",
            "nvrtc-builtins64_126.dll",
            "nvJitLink_120_0.dll",
            "cudnn64_9.dll"
        };

        private static readonly object Gate = new object();
        private static bool _searchPrepared;
        private static bool _libTorchCudaPreloaded;

        /// <summary>
        /// 在任何 torch_cuda／cuBLAS 初始化之前呼叫。同時寫 Win32 與 CRT，讓 getenv 看得到。
        /// 若 Win32 已有值但 CRT 是空的，把 Win32 的值同步進 CRT。
        /// </summary>
        public static void EnsureCublasWorkspaceConfig()
        {
            try
            {
                string? win32 = ReadWin32Environment("CUBLAS_WORKSPACE_CONFIG");
                string? managed = null;
                try { managed = Environment.GetEnvironmentVariable("CUBLAS_WORKSPACE_CONFIG"); } catch { }
                string? crt = ReadCrtEnvironment("CUBLAS_WORKSPACE_CONFIG");

                string value = CublasWorkspaceConfig;
                if (!string.IsNullOrWhiteSpace(win32))
                    value = win32!.Trim();
                else if (!string.IsNullOrWhiteSpace(managed))
                    value = managed!.Trim();
                else if (!string.IsNullOrWhiteSpace(crt))
                    value = crt!.Trim();

                try { Environment.SetEnvironmentVariable("CUBLAS_WORKSPACE_CONFIG", value); } catch { }
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    try { SetEnvironmentVariableW("CUBLAS_WORKSPACE_CONFIG", value); } catch { }
                    PutEnvS("CUBLAS_WORKSPACE_CONFIG", value);
                }
                else
                {
                    try { setenv("CUBLAS_WORKSPACE_CONFIG", value, 1); } catch { }
                }
            }
            catch
            {
            }
        }

        public static string ReadCublasWorkspaceConfigWin32()
        {
            return ReadWin32Environment("CUBLAS_WORKSPACE_CONFIG") ?? "";
        }

        public static string ReadCublasWorkspaceConfigCrt()
        {
            return ReadCrtEnvironment("CUBLAS_WORKSPACE_CONFIG") ?? "";
        }

        public static string? ResolveLibTorchLibDirectory()
        {
            try
            {
                string? env = Environment.GetEnvironmentVariable("VZ_LIBTORCH_DIR");
                if (!string.IsNullOrWhiteSpace(env))
                {
                    string lib = Path.Combine(env.Trim(), "lib");
                    if (Directory.Exists(lib))
                        return Path.GetFullPath(lib);
                    if (Directory.Exists(env.Trim()))
                        return Path.GetFullPath(env.Trim());
                }

                if (Directory.Exists(@"D:\third_party\libtorch\lib"))
                    return @"D:\third_party\libtorch\lib";
                if (Directory.Exists(@"C:\third_party\libtorch-cpu\lib"))
                    return @"C:\third_party\libtorch-cpu\lib";
            }
            catch
            {
            }

            return null;
        }

        public static bool IsNvCudaPresent()
        {
            try
            {
                if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    return File.Exists("/usr/lib/x86_64-linux-gnu/libcuda.so") ||
                           File.Exists("/usr/lib/x86_64-linux-gnu/libcuda.so.1");
                string sys = Environment.SystemDirectory;
                return !string.IsNullOrEmpty(sys) && File.Exists(Path.Combine(sys, "nvcuda.dll"));
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// CUDA_VISIBLE_DEVICES 未設定時允許預載 CUDA 執行期。
        /// 設成空字串、-1，或沒有任何有效裝置時，即使 nvcuda.dll 存在也不可載入 cudart／cuDNN。
        /// 否則探測會判定 CUDA 不可用並改走 CPU，但驅動 DLL 已載入，行程結束卸載時可能 0xC0000005。
        /// </summary>
        public static bool CudaVisibleDevicesAllowRuntime()
        {
            try
            {
                string? raw = Environment.GetEnvironmentVariable("CUDA_VISIBLE_DEVICES");
                if (raw is null)
                    return true;
                string value = raw.Trim();
                if (value.Length == 0)
                    return false;
                foreach (string part in value.Split(','))
                {
                    string token = part.Trim();
                    if (token.Length == 0 || token == "-1")
                        continue;
                    return true;
                }
                return false;
            }
            catch
            {
                return true;
            }
        }

        /// <summary>
        /// 只設 CUBLAS 與 LibTorch DLL 搜尋目錄，不預載 CUDA 12.6。
        /// SAM 獨立行程走這條，才能改載 sam-cuda 的 12.8。
        /// </summary>
        public static void PrepareSearchPathAndCublas()
        {
            EnsureCublasWorkspaceConfig();
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            lock (Gate)
            {
                if (_searchPrepared)
                    return;
                _searchPrepared = true;
            }

            string? lib = ResolveLibTorchLibDirectory();
            if (string.IsNullOrEmpty(lib) || !Directory.Exists(lib))
                return;

            try { SetDllDirectoryW(lib!); } catch { }
            try { AddDllDirectory(lib!); } catch { }
        }

        /// <summary>在載入 torch_cuda 之前呼叫。會預載 LibTorch cu126。可重複呼叫。</summary>
        public static void PrepareProcessCudaRuntime()
        {
            PrepareSearchPathAndCublas();
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;
            if (!IsNvCudaPresent())
                return;
            // nvcuda.dll 存在不代表 CUDA 可用。CUDA_VISIBLE_DEVICES=-1 時若仍預載 cudart，
            // 驅動會初始化背景執行緒；Auto 雖會回退 CPU，結束時仍可能跳進已卸載的 nvdxgdmal64.dll。
            if (!CudaVisibleDevicesAllowRuntime())
                return;

            lock (Gate)
            {
                if (_libTorchCudaPreloaded)
                    return;
                _libTorchCudaPreloaded = true;
            }

            string? lib = ResolveLibTorchLibDirectory();
            if (string.IsNullOrEmpty(lib) || !Directory.Exists(lib))
                return;

            foreach (string name in Cu126RuntimeDllNames)
            {
                string path = Path.Combine(lib, name);
                if (!File.Exists(path))
                    continue;
                TryLoadFromLibTorch(path);
            }
        }

        /// <summary>
        /// 行程已經或即將使用 LibTorch CUDA：已預載 cu126、已載入 Native／torch_cuda，或 cudart 來自 LibTorch。
        /// SAM 只有在這時才退回 CPU，避免和 12.8 搶同一份 cudart。
        /// </summary>
        public static bool ProcessUsesOrWillUseLibTorchCuda()
        {
            if (_libTorchCudaPreloaded)
                return true;
            if (LoadedCudaRuntimeIsLibTorchCu126())
                return true;
            if (TryGetLoadedModulePath("torch_cuda.dll", out _))
                return true;
            if (TryGetLoadedModulePath("c10_cuda.dll", out _))
                return true;
            if (TryGetLoadedModulePath("VzAiStudio.Native.dll", out _))
                return true;
            return false;
        }

        public static bool LibTorchCudaPreloaded
        {
            get { lock (Gate) return _libTorchCudaPreloaded; }
        }

        public static bool TryGetLoadedModulePath(string moduleFileName, out string path)
        {
            path = "";
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return false;
            try
            {
                IntPtr handle = GetModuleHandle(moduleFileName);
                if (handle == IntPtr.Zero)
                    return false;
                var sb = new StringBuilder(520);
                uint n = GetModuleFileName(handle, sb, (uint)sb.Capacity);
                if (n == 0)
                    return false;
                path = sb.ToString();
                return !string.IsNullOrWhiteSpace(path);
            }
            catch
            {
                return false;
            }
        }

        public static bool LoadedCudaRuntimeIsLibTorchCu126()
        {
            if (!TryGetLoadedModulePath("cudart64_12.dll", out string path))
                return false;
            string? lib = ResolveLibTorchLibDirectory();
            if (string.IsNullOrEmpty(lib))
                return false;
            try
            {
                string full = Path.GetFullPath(path);
                string prefix = Path.GetFullPath(lib).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                + Path.DirectorySeparatorChar;
                return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static IReadOnlyList<string> ListLoadedCudaRelatedModules()
        {
            var names = new[]
            {
                "VzAiStudio.Native.dll",
                "torch_cuda.dll",
                "c10_cuda.dll",
                "cudart64_12.dll",
                "cublas64_12.dll",
                "cublasLt64_12.dll",
                "nvrtc64_120_0.dll",
                "nvrtc-builtins64_126.dll",
                "nvrtc-builtins64_128.dll",
                "cudnn64_9.dll",
                "onnxruntime.dll",
                "onnxruntime_providers_cuda.dll",
                "nvcuda.dll"
            };
            var list = new List<string>();
            foreach (string name in names)
            {
                if (TryGetLoadedModulePath(name, out string path))
                    list.Add(name + "=" + path);
            }
            return list;
        }

        private static string? ReadWin32Environment(string name)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return Environment.GetEnvironmentVariable(name);
            try
            {
                var sb = new StringBuilder(256);
                uint n = GetEnvironmentVariableW(name, sb, (uint)sb.Capacity);
                if (n == 0)
                    return null;
                return sb.ToString();
            }
            catch
            {
                return Environment.GetEnvironmentVariable(name);
            }
        }

        private static string? ReadCrtEnvironment(string name)
        {
            try
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    IntPtr p = getenv(name);
                    if (p == IntPtr.Zero)
                        return null;
                    return Marshal.PtrToStringAnsi(p);
                }

                IntPtr q = getenv(name);
                if (q == IntPtr.Zero)
                    return null;
                return Marshal.PtrToStringAnsi(q);
            }
            catch
            {
                return null;
            }
        }

        private static void PutEnvS(string name, string value)
        {
            try { _putenv_s(name, value); } catch { }
        }

        private static void TryLoadFromLibTorch(string fullPath)
        {
            try
            {
                IntPtr h = LoadLibraryW(fullPath);
                if (h != IntPtr.Zero)
                    return;
                LoadLibraryExW(
                    fullPath,
                    IntPtr.Zero,
                    LoadLibrarySearchDllLoadDir | LoadLibrarySearchDefaultDirs | LoadLibrarySearchUserDirs);
            }
            catch
            {
            }
        }

        private const uint LoadLibrarySearchDllLoadDir = 0x00000100;
        private const uint LoadLibrarySearchDefaultDirs = 0x00001000;
        private const uint LoadLibrarySearchUserDirs = 0x00000400;

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetDllDirectoryW(string lpPathName);

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr AddDllDirectory(string lpPathName);

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string lpFileName);

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryExW(string lpFileName, IntPtr hFile, uint dwFlags);

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetModuleFileName(IntPtr hModule, StringBuilder lpFilename, uint nSize);

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetEnvironmentVariableW(string lpName, StringBuilder lpBuffer, uint nSize);

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetEnvironmentVariableW(string lpName, string lpValue);

        [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern int _putenv_s(string name, string value);

        [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern IntPtr getenv(string name);

        [DllImport("libc", CallingConvention = CallingConvention.Cdecl)]
        private static extern int setenv(string name, string value, int overwrite);
    }
}
