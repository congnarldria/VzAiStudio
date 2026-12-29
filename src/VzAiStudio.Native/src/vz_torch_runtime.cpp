#include "vz_torch_runtime.h"
#include "vz_json.h"
#include "vz_cpu_share.h"

#include <algorithm>
#include <cctype>
#include <fstream>
#include <string>
#include <thread>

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

#if VZ_LIBTORCH_HAS_CUDA && defined(_WIN32)
static void preload_sam_cuda_runtime() {
    char local[MAX_PATH] = {};
    DWORD n = GetEnvironmentVariableA("LOCALAPPDATA", local, MAX_PATH);
    if (n == 0 || n >= MAX_PATH) return;
    std::string dir = std::string(local) + "\\VzAiStudio\\runtime\\sam-cuda";
    const char* names[] = {
        "cudart64_12.dll", "cublas64_12.dll", "cublasLt64_12.dll", "cufft64_11.dll", "nvrtc64_120_0.dll"
    };
    for (const char* name : names) {
        std::string path = dir + "\\" + name;
        if (GetFileAttributesA(path.c_str()) == INVALID_FILE_ATTRIBUTES) continue;
        LoadLibraryA(path.c_str());
    }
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
    HMODULE nv = LoadLibraryA("nvcuda.dll");
    if (!nv) return false;
    // 同一個行程只能有一份 cudart64_12.dll。若 sam-cuda 已放 CUDA 12.8，先以完整路徑預載，
    // 之後 LibTorch 依檔名載入會重用 12.8；CUDA 12.x 向後相容，LibTorch cu126 仍可運作。
    // 若讓 LibTorch 先載入 12.6，SAM 的 CUDA 12.8 提供者之後無法再換另一份 cudart。
    preload_sam_cuda_runtime();
    HMODULE tc = LoadLibraryA("torch_cuda.dll");
    loaded = (tc != nullptr);
    return loaded;
}
#endif

bool cuda_available_safe() {
#if VZ_LIBTORCH_HAS_CUDA
    try {
#ifdef _WIN32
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

int default_cpu_threads() {
    cpu_share_ensure_init();
    return cpu_share_physical_cores();
}

void apply_cpu_threads(int threads) {
    cpu_share_ensure_init();
    cpu_share_pin_interop_once();
    if (cpu_share_env_locked()) {
        cpu_share_apply_infer_threads();
        return;
    }
    if (threads <= 0) {
        cpu_share_apply_infer_threads();
        return;
    }
    threads = std::max(1, std::min(threads, 256));
    cpu_share_set_this_thread_threads(threads);
}

DeviceChoice resolve_device(const std::string& mode_in, bool prefer_cuda, bool want_fp16, int cpu_threads) {
    DeviceChoice c;
    c.requested = normalize_device_mode(mode_in, prefer_cuda);
    c.cpu_threads = cpu_threads <= 0 ? 0 : std::max(1, std::min(cpu_threads, 256));
    const bool cuda = cuda_available_safe();

    if (c.requested == "cpu") {
        c.ok = true;
        c.use_cuda = false;
        c.use_fp16 = false;
        c.device = torch::Device(torch::kCPU);
        c.resolved = "cpu";
        c.message = "強制使用 CPU（float32）。即使本機有顯卡，也可用此模式驗證 CPU 路徑。";
        apply_cpu_threads(c.cpu_threads);
        return c;
    }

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

void apply_training_seed(uint64_t seed) {
    // 固定 CPU 端 LibTorch 亂數產生器，讓相同 Seed 的權重初始化可重現。
    torch::manual_seed(seed);
#if VZ_LIBTORCH_HAS_CUDA
    // 僅在 CUDA 確實可用時固定各 GPU 的亂數產生器；cuda_available_safe() 會先確認 nvcuda.dll 存在。
    if (cuda_available_safe())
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

}  // namespace vz
