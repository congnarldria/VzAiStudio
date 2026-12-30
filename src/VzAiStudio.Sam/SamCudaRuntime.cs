using System.Diagnostics;
using System.Runtime.InteropServices;
using VzAiStudio.Core.Segmentation.Sam;

namespace VzAiStudio.Sam;

/// <summary>CUDA／cuDNN 執行期探測結果。找不到或版本不合時只回報原因，不擲例外。</summary>
public sealed class SamCudaProbeResult
{
    public bool DriverPresent { get; init; }
    public bool RuntimeReady { get; init; }
    public bool VersionReadable { get; init; }
    public string Directory { get; init; } = "";
    public string SourceLabel { get; init; } = "";
    public string CudaVersion { get; init; } = "";
    public string CudnnVersion { get; init; } = "";
    public string Reason { get; init; } = "";
    public IReadOnlyList<string> MissingFiles { get; init; } = [];
}

/// <summary>可替換的 CUDA 探測，單元測試可注入假結果。</summary>
public interface ISamCudaProbe
{
    SamCudaProbeResult Probe();
}

/// <summary>
/// 尋找 ONNX Runtime 1.32 CUDA 12 組建所需的執行期 DLL。
/// 搜尋順序：專用子資料夾 sam-cuda、程式目錄、CUDA_PATH\bin、PATH、VZ_LIBTORCH_DIR\lib。
/// LibTorch 2.9.1+cu126 附帶 CUDA 12.6，低於本套件要求的 12.8，版本不合時不得拿來載入 CUDA 提供者。
/// 同一個行程只能載入一份 cudart64_12.dll。LibTorch 必須先以完整路徑載入自己 lib 目錄的 CUDA 12.6。
/// SAM 的 CUDA 12.8 只在行程尚未載入 cudart 時，才用 LoadLibraryEx 從 sam-cuda 載入；
/// 若 LibTorch 已載入 12.6，SAM 不得再預載 12.8，也不得把 sam-cuda 加進全域 DLL 搜尋，以免污染 LibTorch。
/// </summary>
public sealed class SamCudaRuntimeProbe : ISamCudaProbe
{
    public const int RequiredCudaMajor = 12;
    public const int RequiredCudaMinor = 8;
    public const int RequiredCudnnMajor = 9;

    /// <summary>CUDA 12 提供者在 Windows 會直接或延遲載入的檔名。</summary>
    public static readonly string[] RequiredWindowsFiles =
    [
        "cudart64_12.dll",
        "cublas64_12.dll",
        "cublasLt64_12.dll",
        "cufft64_11.dll",
        "nvrtc64_120_0.dll",
        "cudnn64_9.dll",
        "cudnn_ops64_9.dll",
        "cudnn_cnn64_9.dll",
        "cudnn_adv64_9.dll",
        "cudnn_graph64_9.dll",
        "cudnn_heuristic64_9.dll",
        "cudnn_engines_precompiled64_9.dll",
        "cudnn_engines_runtime_compiled64_9.dll"
    ];

    /// <summary>SAM 專用的 CUDA 12.8 執行期檔名。同一個行程只能有一份 cudart64_12.dll。</summary>
    public static readonly string[] RequiredWindowsCudaFiles =
    [
        "cudart64_12.dll",
        "cublas64_12.dll",
        "cublasLt64_12.dll",
        "cufft64_11.dll",
        "nvrtc64_120_0.dll"
    ];

    /// <summary>cuDNN 9 檔名。同一個行程只能有一套 cuDNN，不可混用 9.8 與 9.10 的引擎 DLL。</summary>
    public static readonly string[] RequiredWindowsCudnnFiles =
    [
        "cudnn64_9.dll",
        "cudnn_ops64_9.dll",
        "cudnn_cnn64_9.dll",
        "cudnn_adv64_9.dll",
        "cudnn_graph64_9.dll",
        "cudnn_heuristic64_9.dll",
        "cudnn_engines_precompiled64_9.dll",
        "cudnn_engines_runtime_compiled64_9.dll"
    ];

    public static readonly string[] RequiredLinuxFiles =
    [
        "libcudart.so.12",
        "libcublas.so.12",
        "libcublasLt.so.12",
        "libcufft.so.11",
        "libcurand.so.10",
        "libcudnn.so.9"
    ];

    public SamCudaProbeResult Probe()
    {
        try
        {
            bool driver = SamDevice.IsCudaDriverPresent();
            if (!driver)
            {
                return new SamCudaProbeResult
                {
                    DriverPresent = false,
                    RuntimeReady = false,
                    Reason = SamDevice.MissingDriverMessage
                };
            }

            SamCudaProbeResult? incompatible = null;
            foreach (var candidate in EnumerateSearchDirectories())
            {
                var inspected = InspectDirectory(candidate.Directory, candidate.SourceLabel);
                if (inspected.RuntimeReady)
                    return inspected;
                // 版本不合時繼續找其他目錄；全部找不到相容組合時再回報這筆原因。
                if (inspected.VersionReadable && incompatible is null)
                    incompatible = inspected;
            }

            if (incompatible is not null)
                return incompatible;

            return new SamCudaProbeResult
            {
                DriverPresent = true,
                RuntimeReady = false,
                Reason = SamDevice.MissingRuntimeMessage +
                         " 請安裝 CUDA Toolkit 12.8 或更新的 12.x，以及 cuDNN 9.x，並確認其 bin／lib 目錄可被找到。" +
                         " LibTorch 2.9.1+cu126 的 CUDA 12.6 DLL 不能直接重用。"
            };
        }
        catch (Exception ex)
        {
            return new SamCudaProbeResult
            {
                DriverPresent = false,
                RuntimeReady = false,
                Reason = "探測 CUDA 執行期時發生例外，SAM 改用 CPU（FP32）執行：" + ex.Message
            };
        }
    }

    /// <summary>
    /// 獨立 SAM worker 專用：只從 sam-cuda 載入 CUDA 12.8 與 cuDNN 9，完全不碰 LibTorch。
    /// worker 行程沒有 LibTorch，因此可以安全地把 sam-cuda 加入 DLL 搜尋。
    /// </summary>
    public static bool TryPrepareWorkerNativeSearchPath(SamCudaProbeResult probe, out string error)
    {
        error = "";
        if (!probe.RuntimeReady || string.IsNullOrWhiteSpace(probe.Directory) || !Directory.Exists(probe.Directory))
        {
            error = string.IsNullOrWhiteSpace(probe.Reason) ? SamDevice.MissingRuntimeMessage : probe.Reason;
            return false;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                TryAddDllDirectory(probe.Directory);
                foreach (var name in RequiredWindowsFiles)
                {
                    string path = Path.Combine(probe.Directory, name);
                    if (!File.Exists(path))
                        continue;
                    try { LoadCudaDllIsolated(path); }
                    catch (Exception ex)
                    {
                        error = $"無法載入 {name}：{ex.Message}";
                        return false;
                    }
                }
            }
            else
            {
                PrependLdLibraryPath(probe.Directory);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = "準備 worker 的 CUDA DLL 搜尋路徑失敗：" + ex.Message;
            return false;
        }
    }

    /// <summary>列出目前行程已載入、與 SAM CUDA／ONNX 相關的 DLL 完整路徑。</summary>
    public static IReadOnlyList<string> ListLoadedNativeModules()
    {
        var names = new[]
        {
            "nvcuda.dll",
            "onnxruntime.dll",
            "onnxruntime_providers_cuda.dll",
            "onnxruntime_providers_shared.dll",
            "cudart64_12.dll",
            "cublas64_12.dll",
            "cublasLt64_12.dll",
            "cufft64_11.dll",
            "nvrtc64_120_0.dll",
            "cudnn64_9.dll",
            "cudnn_ops64_9.dll",
            "cudnn_cnn64_9.dll",
            "cudnn_adv64_9.dll",
            "cudnn_graph64_9.dll",
            "cudnn_heuristic64_9.dll",
            "cudnn_engines_precompiled64_9.dll",
            "cudnn_engines_runtime_compiled64_9.dll",
            "torch_cuda.dll",
            "c10_cuda.dll",
            "torch_cpu.dll",
            "c10.dll"
        };
        var found = new List<string>();
        if (!OperatingSystem.IsWindows())
            return found;
        foreach (var name in names)
        {
            try
            {
                IntPtr handle = GetModuleHandle(name);
                if (handle == IntPtr.Zero)
                    continue;
                var sb = new System.Text.StringBuilder(520);
                uint n = GetModuleFileName(handle, sb, (uint)sb.Capacity);
                if (n > 0)
                    found.Add(sb.ToString());
            }
            catch
            {
                // 單一 DLL 查詢失敗時略過，不影響其餘清單。
            }
        }

        return found;
    }

    /// <summary>把相容的 CUDA／cuDNN 目錄加入 DLL 搜尋路徑，並預先載入關鍵 DLL。失敗只回傳原因。</summary>
    public static bool TryPrepareNativeSearchPath(SamCudaProbeResult probe, out string error)
    {
        error = "";
        if (!probe.RuntimeReady || string.IsNullOrWhiteSpace(probe.Directory) || !Directory.Exists(probe.Directory))
        {
            error = string.IsNullOrWhiteSpace(probe.Reason) ? SamDevice.MissingRuntimeMessage : probe.Reason;
            return false;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                // SAM 獨立行程不可預載 LibTorch cu126。只有行程已經或即將使用 LibTorch CUDA 時才退回 CPU。
                VzAiStudio.Runtime.LibTorchCudaPin.EnsureCublasWorkspaceConfig();

                if (VzAiStudio.Runtime.LibTorchCudaPin.ProcessUsesOrWillUseLibTorchCuda())
                {
                    error = "行程已載入或即將使用 LibTorch CUDA。ONNX Runtime 1.32 CUDA 12 需要 CUDA 12.8，不能與 LibTorch 的 CUDA 12.6 混用同一份 cudart64_12.dll。SAM 改用 CPU（FP32）執行。";
                    return false;
                }

                if (VzAiStudio.Runtime.LibTorchCudaPin.TryGetLoadedModulePath("cudart64_12.dll", out string loadedCudart))
                {
                    if (loadedCudart.IndexOf("sam-cuda", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        error = "行程已載入非 sam-cuda 的 cudart64_12.dll（" + loadedCudart + "）。SAM 改用 CPU（FP32）執行。";
                        return false;
                    }
                }

                // 只在行程尚未載入 cudart 時，才從 sam-cuda 以完整路徑載入 12.8。
                // 不用 AddDllDirectory(sam-cuda)，避免之後 LibTorch 依檔名搜到 12.8。
                foreach (var name in RequiredWindowsCudaFiles)
                {
                    string path = Path.Combine(probe.Directory, name);
                    if (!File.Exists(path))
                        continue;
                    try { LoadCudaDllIsolated(path); }
                    catch (Exception ex)
                    {
                        error = $"無法載入 {name}：{ex.Message}";
                        return false;
                    }
                }

                // 同一個行程只能有一套 cuDNN。LibTorch cu126 自帶 9.10.2；
                // 若行程已載入 cuDNN 9.x，ORT 必須重用那一套，不可再載 sam-cuda 裡另一個 minor 的引擎 DLL
                //（否則 cudnn_engines_precompiled64_9.dll 會以 0x8007007F 失敗並退回 CPU）。
                if (TryGetLoadedCudnn(out _, out int loadedMajor, out _) && loadedMajor == RequiredCudnnMajor)
                {
                    TryAddLoadedCudnnDirectory();
                    return true;
                }

                foreach (var name in RequiredWindowsCudnnFiles)
                {
                    string path = Path.Combine(probe.Directory, name);
                    if (!File.Exists(path))
                    {
                        // 目錄本身沒有 cuDNN 時，改找 LibTorch lib 裡已安裝的 9.x，仍不改 PATH。
                        if (TryFindLibTorchCudnn(out string libDir))
                        {
                            path = Path.Combine(libDir, name);
                            TryAddDllDirectory(libDir);
                        }
                    }
                    if (!File.Exists(path))
                        continue;
                    try { LoadCudaDllIsolated(path); }
                    catch (Exception ex)
                    {
                        error = $"無法載入 {name}：{ex.Message}";
                        return false;
                    }
                }
            }
            else
            {
                PrependLdLibraryPath(probe.Directory);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = "準備 CUDA DLL 搜尋路徑失敗：" + ex.Message;
            return false;
        }
    }

    internal static SamCudaProbeResult InspectDirectory(string directory, string sourceLabel)
    {
        var required = OperatingSystem.IsWindows() ? RequiredWindowsFiles : RequiredLinuxFiles;
        var missing = required.Where(name => !File.Exists(Path.Combine(directory, name))).ToList();
        if (missing.Count > 0)
        {
            // CUDA 12.8 齊全、只缺 cuDNN 時，若行程或 LibTorch 已有 cuDNN 9.x，仍視為可用。
            bool cudaPresent = OperatingSystem.IsWindows()
                ? RequiredWindowsCudaFiles.All(name => File.Exists(Path.Combine(directory, name)))
                : RequiredLinuxFiles.Where(n => !n.Contains("cudnn", StringComparison.OrdinalIgnoreCase))
                    .All(name => File.Exists(Path.Combine(directory, name)));
            bool cudnnAvailable = HasReusableCudnn9();
            if (!(cudaPresent && cudnnAvailable && missing.All(IsCudnnFileName)))
            {
                return new SamCudaProbeResult
                {
                    DriverPresent = true,
                    RuntimeReady = false,
                    Directory = directory,
                    SourceLabel = sourceLabel,
                    MissingFiles = missing,
                    Reason = $"{sourceLabel} 缺少 CUDA／cuDNN 檔案：{string.Join("、", missing.Take(4))}" +
                             (missing.Count > 4 ? " 等" : "") + "。"
                };
            }
        }

        string cudaFile = Path.Combine(directory, OperatingSystem.IsWindows() ? "cudart64_12.dll" : "libcudart.so.12");
        string cudnnFile = Path.Combine(directory, OperatingSystem.IsWindows() ? "cudnn64_9.dll" : "libcudnn.so.9");
        if (!File.Exists(cudnnFile) && TryGetLoadedCudnn(out string loadedCudnn, out _, out _))
            cudnnFile = loadedCudnn;
        else if (!File.Exists(cudnnFile) && TryFindLibTorchCudnn(out string libDir))
            cudnnFile = Path.Combine(libDir, OperatingSystem.IsWindows() ? "cudnn64_9.dll" : "libcudnn.so.9");
        bool cudaOk = TryReadVersion(cudaFile, out int cudaMajor, out int cudaMinor, out string cudaText);
        bool cudnnOk = TryReadVersion(cudnnFile, out int cudnnMajor, out int cudnnMinor, out string cudnnText);

        if (cudaOk && (cudaMajor != RequiredCudaMajor || cudaMinor < RequiredCudaMinor))
        {
            bool fromLibTorch = sourceLabel.Contains("LibTorch", StringComparison.OrdinalIgnoreCase);
            string reason = fromLibTorch && cudaMajor == 12 && cudaMinor < RequiredCudaMinor
                ? SamDevice.IncompatibleLibTorchCudaMessage + $" 實際讀到 CUDA {cudaText}，來源 {directory}。"
                : $"在 {sourceLabel} 讀到 CUDA {cudaText}，但 ONNX Runtime 1.32 CUDA 12 套件需要 CUDA 12.8 以上。SAM 改用 CPU（FP32）執行。";
            return new SamCudaProbeResult
            {
                DriverPresent = true,
                RuntimeReady = false,
                VersionReadable = true,
                Directory = directory,
                SourceLabel = sourceLabel,
                CudaVersion = cudaText,
                CudnnVersion = cudnnText,
                Reason = reason
            };
        }

        if (cudnnOk && cudnnMajor != RequiredCudnnMajor)
        {
            return new SamCudaProbeResult
            {
                DriverPresent = true,
                RuntimeReady = false,
                VersionReadable = true,
                Directory = directory,
                SourceLabel = sourceLabel,
                CudaVersion = cudaText,
                CudnnVersion = cudnnText,
                Reason = $"在 {sourceLabel} 讀到 cuDNN {cudnnText}，但本套件需要 cuDNN 9.x。SAM 改用 CPU（FP32）執行。"
            };
        }

        string versionNote = cudaOk
            ? $"CUDA {cudaText}、cuDNN {(cudnnOk ? cudnnText : "版本未讀出")}"
            : "版本未讀出，將在建立工作階段時再確認";
        return new SamCudaProbeResult
        {
            DriverPresent = true,
            RuntimeReady = true,
            VersionReadable = cudaOk,
            Directory = directory,
            SourceLabel = sourceLabel,
            CudaVersion = cudaText,
            CudnnVersion = cudnnText,
            Reason = $"已在 {sourceLabel} 找到可用的 CUDA／cuDNN 執行期（{versionNote}）。"
        };
    }

    internal static IEnumerable<(string Directory, string SourceLabel)> EnumerateSearchDirectories()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dedicated in DedicatedCudaDirectories())
        {
            if (TryAdd(dedicated.Directory, dedicated.SourceLabel, seen, out var dedicatedItem))
                yield return dedicatedItem;
        }

        string baseDir = AppContext.BaseDirectory;
        if (TryAdd(baseDir, "程式目錄", seen, out var item))
            yield return item;

        foreach (var cudaRoot in new[]
                 {
                     Environment.GetEnvironmentVariable("CUDA_PATH"),
                     Environment.GetEnvironmentVariable("CUDA_PATH_V12_8"),
                     Environment.GetEnvironmentVariable("CUDA_PATH_V12_9")
                 })
        {
            if (string.IsNullOrWhiteSpace(cudaRoot))
                continue;
            string bin = Path.Combine(cudaRoot, OperatingSystem.IsWindows() ? "bin" : "lib64");
            if (TryAdd(bin, "CUDA_PATH", seen, out item))
                yield return item;
            if (TryAdd(cudaRoot, "CUDA_PATH", seen, out item))
                yield return item;
        }

        string path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (TryAdd(dir.Trim(), "PATH", seen, out item))
                yield return item;
        }

        string? libTorch = Environment.GetEnvironmentVariable("VZ_LIBTORCH_DIR");
        if (string.IsNullOrWhiteSpace(libTorch) && Directory.Exists(@"D:\third_party\libtorch"))
            libTorch = @"D:\third_party\libtorch";
        if (!string.IsNullOrWhiteSpace(libTorch))
        {
            string libDir = Path.Combine(libTorch, "lib");
            if (TryAdd(libDir, "LibTorch（VZ_LIBTORCH_DIR\\lib）", seen, out item))
                yield return item;
        }
    }

    /// <summary>SAM 專用 CUDA／cuDNN 子資料夾。驗收腳本 -InstallSamGpuRuntime 會把 DLL 解到這裡。</summary>
    internal static IEnumerable<(string Directory, string SourceLabel)> DedicatedCudaDirectories()
    {
        string dedicated = VzAiStudio.Runtime.StudioAppPaths.SamCudaRuntimeDirectory();
        if (!string.IsNullOrWhiteSpace(dedicated))
            yield return (dedicated, "VzAiStudio 專用 sam-cuda");

        string baseDir = AppContext.BaseDirectory;
        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            yield return (Path.Combine(baseDir, "sam-cuda"), "程式目錄\\sam-cuda");
            // worker 放在 App 輸出的 sam-worker 子資料夾時，也要能找到上一層的 sam-cuda。
            string? parent = null;
            try
            {
                parent = Directory.GetParent(baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.FullName;
            }
            catch
            {
                parent = null;
            }

            if (!string.IsNullOrWhiteSpace(parent))
                yield return (Path.Combine(parent, "sam-cuda"), "程式目錄上一層\\sam-cuda");
        }
    }

    private static void TryAddLibTorchDirectory()
    {
        string? libTorch = Environment.GetEnvironmentVariable("VZ_LIBTORCH_DIR");
        if (string.IsNullOrWhiteSpace(libTorch) && Directory.Exists(@"D:\third_party\libtorch"))
            libTorch = @"D:\third_party\libtorch";
        if (string.IsNullOrWhiteSpace(libTorch))
            return;
        string libDir = Path.Combine(libTorch, "lib");
        if (Directory.Exists(libDir))
            TryAddDllDirectory(libDir);
    }

    /// <summary>以完整路徑與 LOAD_LIBRARY_SEARCH 旗標載入，不改 PATH。</summary>
    private static void LoadCudaDllIsolated(string fullPath)
    {
        IntPtr handle = LoadLibraryEx(
            fullPath,
            IntPtr.Zero,
            LoadLibrarySearchDllLoadDir | LoadLibrarySearchDefaultDirs | LoadLibrarySearchUserDirs);
        if (handle == IntPtr.Zero)
            throw new InvalidOperationException("LoadLibraryEx 失敗，Win32=" + Marshal.GetLastWin32Error());
    }

    private static bool TryAdd(string? directory, string label, HashSet<string> seen, out (string Directory, string SourceLabel) item)
    {
        item = default;
        if (string.IsNullOrWhiteSpace(directory))
            return false;
        try
        {
            string full = Path.GetFullPath(directory);
            if (!Directory.Exists(full) || !seen.Add(full))
                return false;
            item = (full, label);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryReadVersion(string path, out int major, out int minor, out string text)
    {
        major = 0;
        minor = 0;
        text = "";
        try
        {
            if (!File.Exists(path))
                return false;
            var info = FileVersionInfo.GetVersionInfo(path);
            if (TryParseVersion(info.ProductVersion, out major, out minor, out text))
                return true;
            if (TryParseVersion(info.FileVersion, out major, out minor, out text) && major >= 9)
                return true;
            if (info.FileMajorPart >= 9)
            {
                major = info.FileMajorPart;
                minor = info.FileMinorPart;
                text = $"{major}.{minor}";
                return true;
            }
        }
        catch
        {
            // 讀不到版本時交給後續載入失敗再回退。
        }

        return false;
    }

    /// <summary>
    /// 解析 DLL 版本字串。NVIDIA Windows redist 的 cudart 版本資源是「6,14,11,12080」這種舊檔案版本慣例，
    /// 前兩段 6.14 不是 CUDA 版本，最後一段 12080 才是 CUDA 12.8.0。LibTorch cu126 的 cudart 是 12060。
    /// cuDNN 的「9.8.0.87」仍走一般 major.minor。
    /// </summary>
    internal static bool TryParseVersion(string? raw, out int major, out int minor, out string text)
    {
        major = 0;
        minor = 0;
        text = "";
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        var parts = raw.Split(['.', ',', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            return false;
        // 實機已驗證：6.14 開頭且最後一段為 5 位數 packed（10000–99999）時，以 packed 還原 CUDA 主／次版本。
        if (parts.Length >= 4
            && parts[0] == "6"
            && parts[1] == "14"
            && int.TryParse(parts[^1], out int packed)
            && packed >= 10000
            && packed < 100000)
        {
            major = packed / 1000;
            minor = (packed % 1000) / 10;
            text = major.ToString() + "." + minor.ToString();
            return major > 0;
        }
        // 6.14 是 NVIDIA Windows 舊檔案版本慣例，不是 CUDA 6.14。packed 尾段不合時不可誤判。
        if (parts.Length >= 4 && parts[0] == "6" && parts[1] == "14")
            return false;
        if (!int.TryParse(parts[0], out major) || !int.TryParse(parts[1], out minor))
            return false;
        text = $"{major}.{minor}";
        return major > 0;
    }

    internal static bool IsCudnnFileName(string name) =>
        name.StartsWith("cudnn", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("libcudnn", StringComparison.OrdinalIgnoreCase);

    /// <summary>行程是否已載入 cuDNN 9.x（通常來自 LibTorch）。沒有載入時回傳 false，不擲例外。</summary>
    internal static bool TryGetLoadedCudnn(out string path, out int major, out int minor)
    {
        path = "";
        major = 0;
        minor = 0;
        if (!OperatingSystem.IsWindows())
            return false;
        try
        {
            IntPtr handle = GetModuleHandle("cudnn64_9.dll");
            if (handle == IntPtr.Zero)
                return false;
            var sb = new System.Text.StringBuilder(520);
            uint n = GetModuleFileName(handle, sb, (uint)sb.Capacity);
            if (n == 0)
                return false;
            path = sb.ToString();
            if (TryReadVersion(path, out major, out minor, out _))
                return major == RequiredCudnnMajor;
            // 讀不到版本時，只要模組已載入且檔名是 cuDNN 9，仍視為可重用，避免再載第二套。
            major = RequiredCudnnMajor;
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool HasReusableCudnn9()
    {
        if (TryGetLoadedCudnn(out _, out int major, out _) && major == RequiredCudnnMajor)
            return true;
        return TryFindLibTorchCudnn(out _);
    }

    internal static bool TryFindLibTorchCudnn(out string directory)
    {
        directory = "";
        string? libTorch = Environment.GetEnvironmentVariable("VZ_LIBTORCH_DIR");
        if (string.IsNullOrWhiteSpace(libTorch) && Directory.Exists(@"D:\third_party\libtorch"))
            libTorch = @"D:\third_party\libtorch";
        if (string.IsNullOrWhiteSpace(libTorch))
            return false;
        string libDir = Path.Combine(libTorch, "lib");
        string cudnn = Path.Combine(libDir, OperatingSystem.IsWindows() ? "cudnn64_9.dll" : "libcudnn.so.9");
        if (!File.Exists(cudnn))
            return false;
        if (TryReadVersion(cudnn, out int major, out _, out _) && major != RequiredCudnnMajor)
            return false;
        directory = libDir;
        return true;
    }

    private static void TryAddLoadedCudnnDirectory()
    {
        if (!TryGetLoadedCudnn(out string path, out _, out _))
            return;
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
                TryAddDllDirectory(dir);
        }
        catch
        {
            // 加不進搜尋目錄時，已載入的模組仍會被後續依檔名載入重用。
        }
    }

    private static void PrependPath(string directory)
    {
        string current = Environment.GetEnvironmentVariable("PATH") ?? "";
        if (current.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(p => string.Equals(p.Trim(), directory, StringComparison.OrdinalIgnoreCase)))
            return;
        Environment.SetEnvironmentVariable("PATH", directory + Path.PathSeparator + current);
    }

    private static void PrependLdLibraryPath(string directory)
    {
        string current = Environment.GetEnvironmentVariable("LD_LIBRARY_PATH") ?? "";
        if (current.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(p => string.Equals(p.Trim(), directory, StringComparison.Ordinal)))
            return;
        Environment.SetEnvironmentVariable("LD_LIBRARY_PATH",
            string.IsNullOrWhiteSpace(current) ? directory : directory + Path.PathSeparator + current);
    }

    private static void TryAddDllDirectory(string directory)
    {
        if (!OperatingSystem.IsWindows())
            return;
        try { AddDllDirectory(directory); }
        catch { /* 舊系統沒有此 API 時改靠 PATH */ }
    }

    private const uint LoadLibrarySearchDllLoadDir = 0x00000100;
    private const uint LoadLibrarySearchDefaultDirs = 0x00001000;
    private const uint LoadLibrarySearchUserDirs = 0x00000400;

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AddDllDirectory(string lpPathName);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string lpFileName, IntPtr hFile, uint dwFlags);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetModuleFileName(IntPtr hModule, System.Text.StringBuilder lpFilename, uint nSize);
}
