using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace VzAiStudio.Runtime
{
    /// <summary>
    /// 把 LibTorch CUDA 執行期釘在 VZ_LIBTORCH_DIR\lib 的 cu126 DLL。
    /// 先載 LibTorch，避免 sam-cuda 的 CUDA 12.8 以相同檔名佔住行程。
    /// 沒有 nvcuda.dll 時只設搜尋目錄與 CUBLAS 環境變數，不載 CUDA DLL，不得崩潰。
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
        private static bool _prepared;

        public static void EnsureCublasWorkspaceConfig()
        {
            try
            {
                string? current = Environment.GetEnvironmentVariable("CUBLAS_WORKSPACE_CONFIG");
                if (string.IsNullOrWhiteSpace(current))
                    Environment.SetEnvironmentVariable("CUBLAS_WORKSPACE_CONFIG", CublasWorkspaceConfig);
            }
            catch
            {
            }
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

        /// <summary>在載入 torch_cuda 或 SAM CUDA 之前呼叫。可重複呼叫。</summary>
        public static void PrepareProcessCudaRuntime()
        {
            lock (Gate)
            {
                if (_prepared)
                    return;
                _prepared = true;
            }

            EnsureCublasWorkspaceConfig();
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;

            string? lib = ResolveLibTorchLibDirectory();
            if (string.IsNullOrEmpty(lib) || !Directory.Exists(lib))
                return;

            try { SetDllDirectoryW(lib!); } catch { }
            try { AddDllDirectory(lib!); } catch { }

            if (!IsNvCudaPresent())
                return;

            foreach (string name in Cu126RuntimeDllNames)
            {
                string path = Path.Combine(lib, name);
                if (!File.Exists(path))
                    continue;
                TryLoadFromLibTorch(path);
            }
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

        private static void TryLoadFromLibTorch(string fullPath)
        {
            try
            {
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
        private static extern IntPtr LoadLibraryExW(string lpFileName, IntPtr hFile, uint dwFlags);

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetModuleFileName(IntPtr hModule, StringBuilder lpFilename, uint nSize);
    }
}
