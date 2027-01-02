#include "vz_torch_runtime.h"
#include "vz_json.h"
#include "vz_cpu_share.h"

#include <torch/csrc/jit/runtime/graph_executor.h>

#include <ATen/Parallel.h>
#include <ATen/Context.h>

#include <algorithm>
#include <cctype>
#include <cstdlib>
#include <fstream>
#include <iostream>
#include <mutex>
#include <sstream>
#include <string>
#include <thread>
#include <vector>

#if defined(_M_X64) || defined(_M_IX86) || defined(__x86_64__) || defined(__i386__)
#include <pmmintrin.h>
#include <xmmintrin.h>
#endif

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#endif

#ifndef VZ_LIBTORCH_HAS_CUDA
#define VZ_LIBTORCH_HAS_CUDA 0
#endif

#if VZ_LIBTORCH_HAS_CUDA
#include <torch/cuda.h>
#ifdef _WIN32
#include <windows.h>
#endif
#endif

namespace vz {

std::string normalize_device_mode(std::string mode, bool prefer_cuda) {
    for (char& c : mode)
        c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    if (mode == "cuda" || mode == "gpu")
        return "cuda";
    if (mode == "cpu")
        return "cpu";
    if (mode == "auto" || mode.empty())
        return prefer_cuda ? "auto" : "cpu";
    return prefer_cuda ? "auto" : "cpu";
}

#if defined(_WIN32)
static std::wstring libtorch_lib_dir_w() {
    wchar_t buf[MAX_PATH] = {};
    DWORD n = GetEnvironmentVariableW(L"VZ_LIBTORCH_DIR", buf, MAX_PATH);
    std::wstring root;
    if (n > 0 && n < MAX_PATH) {
        root.assign(buf, n);
    } else if (GetFileAttributesW(L"D:\\third_party\\libtorch\\lib") != INVALID_FILE_ATTRIBUTES) {
        return L"D:\\third_party\\libtorch\\lib";
    } else if (GetFileAttributesW(L"C:\\third_party\\libtorch-cpu\\lib") != INVALID_FILE_ATTRIBUTES) {
        return L"C:\\third_party\\libtorch-cpu\\lib";
    }
    if (root.empty()) return {};
    if (!root.empty() && (root.back() == L'\\' || root.back() == L'/'))
        root.pop_back();
    std::wstring lib = root + L"\\lib";
    if (GetFileAttributesW(lib.c_str()) != INVALID_FILE_ATTRIBUTES)
        return lib;
    return root;
}

static std::string wide_to_utf8(const std::wstring& w) {
    if (w.empty()) return {};
    int n = WideCharToMultiByte(CP_UTF8, 0, w.c_str(), static_cast<int>(w.size()), nullptr, 0, nullptr, nullptr);
    if (n <= 0) return {};
    std::string out(static_cast<size_t>(n), '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.c_str(), static_cast<int>(w.size()), &out[0], n, nullptr, nullptr);
    return out;
}

static std::wstring utf8_to_wide(const std::string& s) {
    if (s.empty()) return {};
    int n = MultiByteToWideChar(CP_UTF8, 0, s.c_str(), static_cast<int>(s.size()), nullptr, 0);
    if (n <= 0) return {};
    std::wstring out(static_cast<size_t>(n), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.c_str(), static_cast<int>(s.size()), &out[0], n);
    return out;
}

static std::string module_path_utf8(const wchar_t* file_name) {
    HMODULE mod = GetModuleHandleW(file_name);
    if (!mod) return {};
    wchar_t buf[MAX_PATH] = {};
    DWORD n = GetModuleFileNameW(mod, buf, MAX_PATH);
    if (n == 0 || n >= MAX_PATH) return {};
    return wide_to_utf8(std::wstring(buf, n));
}

void ensure_cublas_workspace_config() {
    wchar_t buf[64] = {};
    DWORD n = GetEnvironmentVariableW(L"CUBLAS_WORKSPACE_CONFIG", buf, 64);
    std::wstring value = L":4096:8";
    if (n > 0 && n < 64 && buf[0])
        value.assign(buf, n);
    SetEnvironmentVariableW(L"CUBLAS_WORKSPACE_CONFIG", value.c_str());
    std::string narrow = wide_to_utf8(value);
    if (narrow.empty()) narrow = ":4096:8";
    _putenv_s("CUBLAS_WORKSPACE_CONFIG", narrow.c_str());
}

static HMODULE load_from_libtorch_lib(const wchar_t* file_name) {
    std::wstring dir = libtorch_lib_dir_w();
    if (dir.empty() || !file_name) return nullptr;
    std::wstring path = dir + L"\\" + file_name;
    if (GetFileAttributesW(path.c_str()) == INVALID_FILE_ATTRIBUTES) return nullptr;
    // 以完整路徑 LoadLibraryW，不依賴 SetDefaultDllDirectories。先前 LoadLibraryEx 搜尋旗標在未呼叫該 API 時會失敗。
    HMODULE h = LoadLibraryW(path.c_str());
    if (h) return h;
    return LoadLibraryExW(
        path.c_str(),
        nullptr,
        LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS | LOAD_LIBRARY_SEARCH_USER_DIRS);
}

void pin_libtorch_cuda_search() {
    ensure_cublas_workspace_config();
    std::wstring dir = libtorch_lib_dir_w();
    if (dir.empty()) return;
    SetDllDirectoryW(dir.c_str());
    AddDllDirectory(dir.c_str());
}
#endif

bool cuda_visible_devices_allow_runtime();

#if VZ_LIBTORCH_HAS_CUDA && defined(_WIN32)
static void preload_libtorch_cu126_runtime() {
    // 只從 LibTorch 自己的 lib 目錄以完整路徑預載 CUDA 12.6。
    // 絕不可預載 sam-cuda 的 CUDA 12.8：nvrtc 12.8 會找 nvrtc-builtins64_128.dll，LibTorch cu126 會失敗。
    static const wchar_t* names[] = {
        L"cudart64_12.dll",
        L"cublas64_12.dll",
        L"cublasLt64_12.dll",
        L"cufft64_11.dll",
        L"curand64_10.dll",
        L"cusolver64_11.dll",
        L"cusparse64_12.dll",
        L"nvrtc64_120_0.dll",
        L"nvrtc-builtins64_126.dll",
        L"nvJitLink_120_0.dll",
        L"cudnn64_9.dll"
    };
    for (const wchar_t* name : names)
        load_from_libtorch_lib(name);
}

static bool ensure_torch_cuda_loaded() {
    static bool attempted = false;
    static bool loaded = false;
    if (attempted) return loaded;
    attempted = true;
    // 先確認 nvcuda.dll 存在，才載入 torch_cuda.dll。只用 Driver API，不引入 CUDA runtime 標頭。
    // 注意：CUDA 版 LibTorch 在 MSVC 會 delay-load torch_cuda.dll／c10_cuda.dll。
    // 這只是延遲載入，不是錯誤；無 NVIDIA 驅動時本函式直接回傳 false，DLL 初始化期不應因此當機。
    // 無顯卡電腦仍建議部署 CPU-only LibTorch，避免行程啟動時去解析 CUDA 相依 DLL。
    // CUDA_VISIBLE_DEVICES 已隱藏全部裝置時，連 nvcuda 都不要載，避免結束時驅動 DLL 先卸載。
    if (!cuda_visible_devices_allow_runtime())
        return false;
    pin_libtorch_cuda_search();
    HMODULE nv = LoadLibraryA("nvcuda.dll");
    if (!nv) return false;
    preload_libtorch_cu126_runtime();
    HMODULE tc = load_from_libtorch_lib(L"torch_cuda.dll");
    if (!tc) tc = LoadLibraryA("torch_cuda.dll");
    loaded = (tc != nullptr);
    return loaded;
}
#endif

#if !defined(_WIN32)
void pin_libtorch_cuda_search() {}
void ensure_cublas_workspace_config() {
    const char* cur = std::getenv("CUBLAS_WORKSPACE_CONFIG");
    if (cur && cur[0]) return;
    setenv("CUBLAS_WORKSPACE_CONFIG", ":4096:8", 0);
}
#endif

static std::string read_process_env_utf8(const char* name) {
#ifdef _WIN32
    if (!name || !name[0]) return {};
    SetLastError(ERROR_SUCCESS);
    char buf[4096] = {};
    DWORD n = GetEnvironmentVariableA(name, buf, static_cast<DWORD>(sizeof(buf)));
    if (n == 0) {
        // 變數不存在與空字串都回 0。空字串代表 CUDA 看不到任何裝置。
        if (GetLastError() == ERROR_ENVVAR_NOT_FOUND)
            return std::string("\x1");  // 用不可能出現的值表示「未設定」
        return {};
    }
    if (n >= sizeof(buf)) return std::string(buf);
    return std::string(buf, n);
#else
    const char* v = std::getenv(name);
    if (!v) return std::string("\x1");
    return std::string(v);
#endif
}

static std::string trim_ascii(std::string s) {
    while (!s.empty() && (s.front() == ' ' || s.front() == '\t' || s.front() == '\r' || s.front() == '\n'))
        s.erase(s.begin());
    while (!s.empty() && (s.back() == ' ' || s.back() == '\t' || s.back() == '\r' || s.back() == '\n'))
        s.pop_back();
    return s;
}

bool cuda_visible_devices_allow_runtime() {
    // CUDA_VISIBLE_DEVICES=-1 或空字串時，驅動仍可能被 nvcuda／cudart 初始化，
    // 但 torch::cuda::is_available() 會回報不可用。若此時仍載入 CUDA，行程結束卸載
    // nvdxgdmal64.dll 後，驅動回呼可能再跳進去，造成 0xC0000005。
    const std::string raw = read_process_env_utf8("CUDA_VISIBLE_DEVICES");
    if (raw == "\x1")
        return true;
    const std::string value = trim_ascii(raw);
    if (value.empty())
        return false;
    bool any_device = false;
    std::string token;
    for (size_t i = 0; i <= value.size(); ++i) {
        const char c = (i < value.size()) ? value[i] : ',';
        if (c == ',') {
            const std::string part = trim_ascii(token);
            token.clear();
            if (part.empty() || part == "-1")
                continue;
            any_device = true;
        } else {
            token.push_back(c);
        }
    }
    return any_device;
}

void prepare_cuda_runtime_for_process() {
    ensure_cublas_workspace_config();
#ifdef _WIN32
    pin_libtorch_cuda_search();
#endif
#if VZ_LIBTORCH_HAS_CUDA && defined(_WIN32)
    if (cuda_visible_devices_allow_runtime())
        ensure_torch_cuda_loaded();
#endif
}

bool cuda_available_safe() {
#if VZ_LIBTORCH_HAS_CUDA
    try {
        if (!cuda_visible_devices_allow_runtime())
            return false;
#ifdef _WIN32
        ensure_cublas_workspace_config();
        if (!ensure_torch_cuda_loaded()) return false;
#endif
        return torch::cuda::is_available() && torch::cuda::device_count() > 0;
    } catch (...) {
        return false;
    }
#else
    return false;
#endif
}

std::string cuda_runtime_diagnostics_json() {
    std::ostringstream os;
    os << "{";
#ifdef _WIN32
    wchar_t win32[128] = {};
    DWORD n = GetEnvironmentVariableW(L"CUBLAS_WORKSPACE_CONFIG", win32, 128);
    std::string win32s = (n > 0 && n < 128) ? wide_to_utf8(std::wstring(win32, n)) : "";
    const char* crt = std::getenv("CUBLAS_WORKSPACE_CONFIG");
    os << "\"cublasWin32\":\"" << win32s << "\","
       << "\"cublasCrt\":\"" << (crt ? crt : "") << "\",";
    // 只檢查檔案是否存在。LoadLibrary(nvcuda) 會把 NVIDIA 驅動使用者態 DLL 拉進行程，
    // CUDA 不可用時再於結束階段卸載，容易變成 nvdxgdmal64.dll_unloaded。
    const bool nvcuda = GetFileAttributesW(L"C:\\Windows\\System32\\nvcuda.dll") != INVALID_FILE_ATTRIBUTES;
    os << "\"nvcudaPresent\":" << (nvcuda ? "true" : "false") << ",";
    os << "\"loaded\":{";
    const wchar_t* names[] = {
        L"VzAiStudio.Native.dll", L"torch_cuda.dll", L"c10_cuda.dll", L"cudart64_12.dll",
        L"cublas64_12.dll", L"cublasLt64_12.dll", L"nvrtc64_120_0.dll",
        L"nvrtc-builtins64_126.dll", L"nvrtc-builtins64_128.dll", L"cudnn64_9.dll", L"nvcuda.dll"
    };
    bool first = true;
    for (const wchar_t* name : names) {
        std::string path = module_path_utf8(name);
        if (path.empty()) continue;
        if (!first) os << ",";
        first = false;
        std::string key = wide_to_utf8(name);
        os << "\"" << key << "\":\"";
        for (char c : path) {
            if (c == '\\' || c == '"') os << '\\';
            os << c;
        }
        os << "\"";
    }
    os << "},";
#else
    const char* crt = std::getenv("CUBLAS_WORKSPACE_CONFIG");
    os << "\"cublasCrt\":\"" << (crt ? crt : "") << "\",";
#endif
    os << "\"cudaAvailable\":" << (cuda_available_safe() ? "true" : "false")
       << ",\"libtorchHasCuda\":" << (VZ_LIBTORCH_HAS_CUDA ? "true" : "false")
       << "}";
    return os.str();
}

int default_cpu_threads() {
    cpu_share_ensure_init();
    return cpu_share_physical_cores();
}

void apply_cpu_threads(int threads) {
    cpu_share_ensure_init();
    cpu_share_pin_interop_once();
    // 與分割引擎相同：明確指定的執行緒數優先於機器 OMP 鎖定，自動模式才沿用推論分配。
    if (threads > 0) {
        threads = std::max(1, std::min(threads, 256));
        cpu_share_set_this_thread_threads(threads);
        return;
    }
    cpu_share_apply_infer_threads();
}

CpuTrainAtenGuard::CpuTrainAtenGuard(bool cpu, int threads) {
    if (!cpu || threads <= 0)
        return;
    threads = std::max(1, std::min(threads, 256));
    try {
        prev = at::get_num_threads();
        if (prev != threads) {
            at::set_num_threads(threads);
            active = true;
        }
    } catch (...) {
        active = false;
    }
    cpu_share_set_this_thread_threads(threads);
}

CpuTrainAtenGuard::~CpuTrainAtenGuard() {
    if (!active || prev <= 0)
        return;
    try {
        at::set_num_threads(prev);
    } catch (...) {
    }
}

void restore_cpu_ieee_fp_mode() {
    // CUDA 初始化後主機 MXCSR 可能變成 FTZ／DAZ。只恢復本執行緒 IEEE，不改 ATen 全域 flushDenormal，
    // 以免推論或其他模型吃到被行程級改過的浮點模式。這項仍待 2080 Ti 本機核對，不是已證實的根因。
#if defined(_M_X64) || defined(_M_IX86) || defined(__x86_64__) || defined(__i386__)
    _MM_SET_FLUSH_ZERO_MODE(_MM_FLUSH_ZERO_OFF);
    _MM_SET_DENORMALS_ZERO_MODE(_MM_DENORMALS_ZERO_OFF);
#endif
}

std::string cpu_ieee_fp_mode_text() {
    std::ostringstream os;
#if defined(_M_X64) || defined(_M_IX86) || defined(__x86_64__) || defined(__i386__)
    const unsigned csr = _mm_getcsr();
    os << "mxcsr=0x" << std::hex << csr << std::dec
       << " ftz=" << ((csr & 0x8000u) ? 1 : 0)
       << " daz=" << ((csr & 0x0040u) ? 1 : 0);
#else
    os << "mxcsr=unsupported";
#endif
    return os.str();
}

void prepare_detr_cuda_train() {
#if VZ_LIBTORCH_HAS_CUDA
    configure_cudnn_runtime_once();
    try { at::globalContext().setBenchmarkCuDNN(false); } catch (...) {}
    try { at::globalContext().setDeterministicCuDNN(true); } catch (...) {}
    try { at::globalContext().setAllowTF32CuBLAS(false); } catch (...) {}
    try { at::globalContext().setAllowTF32CuDNN(false); } catch (...) {}
#endif
}

void restore_detr_cuda_train(
    bool benchmark,
    bool deterministic_cudnn,
    bool allow_tf32_cublas,
    bool allow_tf32_cudnn) {
#if VZ_LIBTORCH_HAS_CUDA
    try { at::globalContext().setBenchmarkCuDNN(benchmark); } catch (...) {}
    try { at::globalContext().setDeterministicCuDNN(deterministic_cudnn); } catch (...) {}
    try { at::globalContext().setAllowTF32CuBLAS(allow_tf32_cublas); } catch (...) {}
    try { at::globalContext().setAllowTF32CuDNN(allow_tf32_cudnn); } catch (...) {}
#else
    (void)benchmark;
    (void)deterministic_cudnn;
    (void)allow_tf32_cublas;
    (void)allow_tf32_cudnn;
#endif
}

DetrCudaTrainGuard::DetrCudaTrainGuard(bool cuda) {
    if (!cuda)
        return;
#if VZ_LIBTORCH_HAS_CUDA
    try {
        auto& ctx = at::globalContext();
        prev_benchmark = ctx.benchmarkCuDNN();
        prev_deterministic_cudnn = ctx.deterministicCuDNN();
        prev_tf32_cublas = ctx.allowTF32CuBLAS();
        prev_tf32_cudnn = ctx.allowTF32CuDNN();
        active = true;
    } catch (...) {
        active = false;
    }
    prepare_detr_cuda_train();
#endif
}

DetrCudaTrainGuard::~DetrCudaTrainGuard() {
    if (!active)
        return;
    restore_detr_cuda_train(prev_benchmark, prev_deterministic_cudnn, prev_tf32_cublas, prev_tf32_cudnn);
}

void release_cuda_runtime_for_process_exit() {
#if VZ_LIBTORCH_HAS_CUDA
    // 只用 torch/cuda.h 的 synchronize。不可 include c10/cuda/*，那些標頭會拉進 cuda_runtime_api.h，
    // 本專案故意不啟用 CUDA 語言、也不把 CUDA toolkit include 交給 MSVC。
    // 不可呼叫 cuda_available_safe()：它在尚未載入 CUDA 時會去 LoadLibrary nvcuda／torch_cuda。
#ifdef _WIN32
    if (!GetModuleHandleW(L"torch_cuda.dll") && !GetModuleHandleW(L"cudart64_12.dll") &&
        !GetModuleHandleW(L"nvcuda.dll"))
        return;
#endif
    try {
        if (torch::cuda::is_available() && torch::cuda::device_count() > 0)
            torch::cuda::synchronize();
    } catch (...) {
    }
#endif
}

static bool env_flag_enabled(const char* name) {
    std::string s;
#ifdef _WIN32
    char buf[64] = {0};
    DWORD n = GetEnvironmentVariableA(name, buf, static_cast<DWORD>(sizeof(buf)));
    if (n == 0 || n >= sizeof(buf)) return false;
    s.assign(buf, n);
#else
    const char* v = std::getenv(name);
    if (v == nullptr || *v == '\0') return false;
    s.assign(v);
#endif
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    while (!s.empty() && (s.back() == ' ' || s.back() == '\r' || s.back() == '\n')) s.pop_back();
    return s == "1" || s == "true" || s == "yes" || s == "on";
}

void configure_cudnn_runtime_once() {
#if VZ_LIBTORCH_HAS_CUDA
    static std::once_flag flag;
    std::call_once(flag, []() {
        try {
            // 預設關閉。cudnn benchmark 會在第一次遇到新的 (N,C,H,W) 時窮舉演算法，
            // 兩段式流程的裁切尺寸幾乎每張都不同，開啟後尾部耗時容易超過 1 秒。
            // 需要舊行為時設 VZ_CUDNN_BENCHMARK=1。所有引擎都走這裡，不再各自開關。
            const bool on = env_flag_enabled("VZ_CUDNN_BENCHMARK");
            at::globalContext().setBenchmarkCuDNN(on);
        } catch (...) {
        }
    });
#endif
}

void prepare_yolo_bn_eval_cudnn() {
#if VZ_LIBTORCH_HAS_CUDA
    // 決定性演算法要求 CUBLAS_WORKSPACE_CONFIG。必須在 cuBLAS handle 建立前讓 CRT getenv 看得到。
    ensure_cublas_workspace_config();
    // BN 檢查要比的是「推論是否仍用當批統計」，不是 cuDNN 為不同 batch 挑不同核心造成的浮點差。
    // 關閉 benchmark／TF32，並要求決定性演算法，避免把核心差異誤判成 BN 沒凍結。
    // 這組旗標仍只在本檔設定，YOLO 檢查不再直接呼叫 globalContext。
    try { at::globalContext().setBenchmarkCuDNN(false); } catch (...) {}
    try { at::globalContext().setDeterministicCuDNN(true); } catch (...) {}
    try { at::globalContext().setAllowTF32CuBLAS(false); } catch (...) {}
    try { at::globalContext().setAllowTF32CuDNN(false); } catch (...) {}
    try { at::globalContext().setDeterministicAlgorithms(true, false); } catch (...) {}
#endif
}

void configure_infer_runtime_once() {
    static std::once_flag flag;
    std::call_once(flag, []() {
        try {
            // 兩段式分割是 eager UNet，不走 TorchScript。YOLO／RT-DETR 才走 JIT。
            // profiling executor 會依第一次看到的形狀特化，新尺寸可能 bailout 再編譯。
            // 預設改走 SIMPLE executor，並關掉 profiling。需要舊行為時設 VZ_JIT_PROFILING=1。
            const bool profiling = env_flag_enabled("VZ_JIT_PROFILING");
            torch::jit::getProfilingMode() = profiling;
            torch::jit::getExecutorMode() = profiling;
        } catch (...) {
        }
        configure_cudnn_runtime_once();
    });
}

DeviceChoice resolve_device(const std::string& mode_in, bool prefer_cuda, bool want_fp16, int cpu_threads) {
    ensure_cublas_workspace_config();
    configure_infer_runtime_once();
    DeviceChoice c;
    c.requested = normalize_device_mode(mode_in, prefer_cuda);
    c.cpu_threads = cpu_threads <= 0 ? 0 : std::max(1, std::min(cpu_threads, 256));

    if (c.requested == "cpu") {
        // 強制 CPU 時不要為了問 CUDA 而載入 torch_cuda。探測 API 仍可另外查 GPU。
        restore_cpu_ieee_fp_mode();
        c.ok = true;
        c.use_cuda = false;
        c.use_fp16 = false;
        c.device = torch::Device(torch::kCPU);
        c.resolved = "cpu";
        c.message = "強制使用 CPU（float32）。即使本機有顯卡，也可用此模式驗證 CPU 路徑。";
        apply_cpu_threads(c.cpu_threads);
        return c;
    }

    const bool cuda = cuda_available_safe();

    if (c.requested == "cuda") {
        if (!cuda) {
            c.ok = false;
            c.error = "無法啟用 CUDA：未偵測到可用 CUDA 顯卡。";
            c.message = c.error;
            c.resolved = "cuda";
            return c;
        }
        c.ok = true;
        c.use_cuda = true;
        c.use_fp16 = want_fp16;
        c.device = torch::Device(torch::kCUDA, 0);
        c.resolved = "cuda";
        c.message = "已偵測到可用 CUDA，使用 GPU 執行。";
        return c;
    }

    if (cuda) {
        c.ok = true;
        c.use_cuda = true;
        c.use_fp16 = want_fp16;
        c.device = torch::Device(torch::kCUDA, 0);
        c.resolved = "cuda";
        c.message = "已偵測到可用 CUDA，使用 GPU 執行。";
        return c;
    }

    c.ok = true;
    c.use_cuda = false;
    c.use_fp16 = false;
    c.device = torch::Device(torch::kCPU);
    c.resolved = "cpu";
    c.message = "未偵測到可用 CUDA 顯卡，自動改用 CPU 執行";
    restore_cpu_ieee_fp_mode();
    apply_cpu_threads(c.cpu_threads);
    return c;
}

#if VZ_LIBTORCH_HAS_CUDA && defined(_WIN32)
static bool query_nvcuda_name(int index, std::string& out_name) {
    HMODULE mod = LoadLibraryA("nvcuda.dll");
    if (!mod) return false;
    using fn_cuInit = int(__stdcall*)(unsigned int);
    using fn_cuDeviceGet = int(__stdcall*)(int*, int);
    using fn_cuDeviceGetName = int(__stdcall*)(char*, int, int);
    auto cuInit_p = reinterpret_cast<fn_cuInit>(GetProcAddress(mod, "cuInit"));
    auto cuDeviceGet_p = reinterpret_cast<fn_cuDeviceGet>(GetProcAddress(mod, "cuDeviceGet"));
    auto cuDeviceGetName_p = reinterpret_cast<fn_cuDeviceGetName>(GetProcAddress(mod, "cuDeviceGetName"));
    if (!cuInit_p || !cuDeviceGet_p || !cuDeviceGetName_p) return false;
    if (cuInit_p(0) != 0) return false;
    int dev = 0;
    if (cuDeviceGet_p(&dev, index) != 0) return false;
    char buf[256] = {};
    if (cuDeviceGetName_p(buf, sizeof(buf) - 1, dev) == 0 && buf[0] != '\0')
        out_name = buf;
    return !out_name.empty();
}
#endif

std::string device_name(const torch::Device& d) {
    if (d.is_cuda()) {
#if VZ_LIBTORCH_HAS_CUDA && defined(_WIN32)
        try {
            std::string name;
            if (query_nvcuda_name(d.index(), name) && !name.empty())
                return name;
        } catch (...) {
        }
#endif
        return "CUDA:" + std::to_string(d.index());
    }
    return "CPU";
}

std::string torch_version_text() {
#ifdef TORCH_VERSION
    return TORCH_VERSION;
#else
    return "LibTorch-C++";
#endif
}

void apply_training_seed(uint64_t seed, bool seed_cuda) {
    // 固定 CPU 端 LibTorch 亂數產生器，讓相同 Seed 的權重初始化可重現。
    torch::manual_seed(seed);
#if VZ_LIBTORCH_HAS_CUDA
    // 強制 CPU 訓練不可為了設 CUDA 種子而初始化 torch_cuda，否則 MXCSR 可能再次被改成 FTZ／DAZ。
    if (seed_cuda && cuda_available_safe())
        torch::cuda::manual_seed_all(seed);
#endif
}

void convert_floating_dtype(torch::nn::Module& module, torch::ScalarType dtype) {
    for (auto& p : module.parameters()) {
        if (p.is_floating_point())
            p.set_data(p.to(dtype));
    }
    for (auto& b : module.buffers()) {
        if (b.is_floating_point())
            b.set_data(b.to(dtype));
    }
}

bool read_file_bytes(const std::string& path, std::vector<uint8_t>& out) {
    std::ifstream in(utf8_to_path(path), std::ios::binary);
    if (!in)
        return false;
    in.seekg(0, std::ios::end);
    auto n = static_cast<size_t>(in.tellg());
    in.seekg(0, std::ios::beg);
    out.resize(n);
    if (n)
        in.read(reinterpret_cast<char*>(out.data()), static_cast<std::streamsize>(n));
    return static_cast<bool>(in) || n == 0;
}

bool gpufix_diag_enabled() {
    return env_flag_enabled("VZ_GPUFIX_DIAG");
}

void gpufix_diag(const std::string& line) {
    if (!gpufix_diag_enabled()) return;
    std::cerr << "[VZ_GPUFIX_DIAG] " << line << std::endl;
}

}  // namespace vz
