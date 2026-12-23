#include "vz_torch_runtime.h"
#include "vz_json.h"

#include <algorithm>
#include <cctype>
#include <fstream>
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
static bool ensure_torch_cuda_loaded() {
    static bool attempted = false;
    static bool loaded = false;
    if (attempted) return loaded;
    attempted = true;
    // 先確認 nvcuda.dll 存在，才載入 torch_cuda.dll。只用 Driver API，不引入 CUDA runtime 標頭。
    HMODULE nv = LoadLibraryA("nvcuda.dll");
    if (!nv) return false;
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
    unsigned n = std::thread::hardware_concurrency();
    return n == 0 ? 1 : static_cast<int>(n);
}

void apply_cpu_threads(int threads) {
    if (threads <= 0)
        threads = default_cpu_threads();
    threads = std::max(1, std::min(threads, 256));
    at::set_num_threads(threads);
}

DeviceChoice resolve_device(const std::string& mode_in, bool prefer_cuda, bool want_fp16, int cpu_threads) {
    DeviceChoice c;
    c.requested = normalize_device_mode(mode_in, prefer_cuda);
    c.cpu_threads = cpu_threads <= 0 ? default_cpu_threads() : std::max(1, std::min(cpu_threads, 256));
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

std::filesystem::path utf8_to_path(const std::string& path) {
#if defined(_WIN32)
    if (path.empty()) return {};
    int wlen = MultiByteToWideChar(CP_UTF8, 0, path.data(), static_cast<int>(path.size()), nullptr, 0);
    if (wlen <= 0) return std::filesystem::path(path);
    std::wstring w(static_cast<size_t>(wlen), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, path.data(), static_cast<int>(path.size()), w.data(), wlen);
    return std::filesystem::path(w);
#else
    return std::filesystem::path(path);
#endif
}

std::string path_to_utf8(const std::filesystem::path& path) {
#if defined(_WIN32)
    const std::wstring w = path.wstring();
    if (w.empty()) return {};
    int ulen = WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), nullptr, 0, nullptr, nullptr);
    if (ulen <= 0) return {};
    std::string out(static_cast<size_t>(ulen), '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), out.data(), ulen, nullptr, nullptr);
    return out;
#else
    return path.string();
#endif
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
