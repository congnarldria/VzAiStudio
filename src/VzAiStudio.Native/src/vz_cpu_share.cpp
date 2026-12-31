#include "vz_cpu_share.h"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <ctime>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#else
#include <dlfcn.h>
#include <unistd.h>
#endif

#ifdef VZ_WITH_LIBTORCH
#include <ATen/Parallel.h>
#endif

namespace vz {
namespace {

using omp_set_fn = void (*)(int);
using omp_get_fn = int (*)();

std::once_flag g_init_once;
std::atomic<int> g_physical{1};
std::atomic<int> g_cpu_models{0};
std::atomic<int> g_peer_models{0};
std::atomic<int> g_fixed_threads{0};
std::atomic<int> g_next_token{1};
std::atomic<bool> g_env_locked{false};
std::atomic<bool> g_interop_pinned{false};

// 只保護 session 權杖表與記錄去重，不包住推論本身。
std::mutex g_session_mutex;
std::vector<std::pair<int, int>> g_sessions;  // token -> is_cpu
std::mutex g_log_mutex;
std::string g_last_alloc_log;
int g_last_logged_n = -1;
int g_last_logged_m = -1;
int g_last_logged_k = -1;

omp_set_fn g_omp_set = nullptr;
omp_get_fn g_omp_get = nullptr;
std::once_flag g_omp_once;

std::string env_or_empty(const char* name) {
    const char* v = std::getenv(name);
    return v ? std::string(v) : std::string();
}

bool env_is_set(const char* name) {
    const char* v = std::getenv(name);
    return v != nullptr && v[0] != '\0';
}

void set_env_if_empty(const char* name, const std::string& value) {
    if (env_is_set(name))
        return;
#ifdef _WIN32
    _putenv_s(name, value.c_str());
    SetEnvironmentVariableA(name, value.c_str());
#else
    setenv(name, value.c_str(), 0);
#endif
}

int detect_physical_cores() {
#ifdef _WIN32
    DWORD len = 0;
    GetLogicalProcessorInformationEx(RelationProcessorCore, nullptr, &len);
    if (len > 0) {
        std::vector<unsigned char> buf(len);
        auto* info = reinterpret_cast<SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX*>(buf.data());
        if (GetLogicalProcessorInformationEx(RelationProcessorCore, info, &len)) {
            int cores = 0;
            DWORD offset = 0;
            while (offset < len) {
                auto* cur = reinterpret_cast<SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX*>(buf.data() + offset);
                if (cur->Relationship == RelationProcessorCore)
                    ++cores;
                if (cur->Size == 0)
                    break;
                offset += cur->Size;
            }
            if (cores > 0)
                return cores;
        }
    }

    // 舊系統沒有 Ex 時退回 GetLogicalProcessorInformation，仍只數 RelationProcessorCore。
    DWORD len2 = 0;
    GetLogicalProcessorInformation(nullptr, &len2);
    if (len2 > 0) {
        std::vector<unsigned char> buf(len2);
        auto* info = reinterpret_cast<SYSTEM_LOGICAL_PROCESSOR_INFORMATION*>(buf.data());
        if (GetLogicalProcessorInformation(info, &len2)) {
            int cores = 0;
            const int count = static_cast<int>(len2 / sizeof(SYSTEM_LOGICAL_PROCESSOR_INFORMATION));
            for (int i = 0; i < count; ++i) {
                if (info[i].Relationship == RelationProcessorCore)
                    ++cores;
            }
            if (cores > 0)
                return cores;
        }
    }
#else
    // Linux 測試環境：以實體 core id 去重，避免把邏輯處理器當成實體核心。
    std::vector<std::string> seen;
    for (int cpu = 0; cpu < 4096; ++cpu) {
        std::string core_path = "/sys/devices/system/cpu/cpu" + std::to_string(cpu) + "/topology/core_id";
        std::string pkg_path = "/sys/devices/system/cpu/cpu" + std::to_string(cpu) + "/topology/physical_package_id";
        std::ifstream core_in(core_path);
        if (!core_in)
            break;
        std::string core_id, pkg_id = "0";
        std::getline(core_in, core_id);
        std::ifstream pkg_in(pkg_path);
        if (pkg_in)
            std::getline(pkg_in, pkg_id);
        std::string key = pkg_id + ":" + core_id;
        if (std::find(seen.begin(), seen.end(), key) == seen.end())
            seen.push_back(key);
    }
    if (!seen.empty())
        return static_cast<int>(seen.size());
#endif
    unsigned n = std::thread::hardware_concurrency();
    return n == 0 ? 1 : static_cast<int>(n);
}

std::string studio_log_path() {
#ifdef _WIN32
    char home_override[MAX_PATH] = {};
    DWORD hn = GetEnvironmentVariableA("VZ_STUDIO_HOME", home_override, MAX_PATH);
    if (hn > 0 && hn < MAX_PATH)
        return std::string(home_override) + "\\logs\\studio.log";
    char buf[MAX_PATH] = {};
    DWORD n = GetEnvironmentVariableA("LOCALAPPDATA", buf, MAX_PATH);
    std::string root = (n > 0 && n < MAX_PATH) ? std::string(buf) : std::string(".");
    return root + "\\VzAiStudio\\logs\\studio.log";
#else
    const char* home_override = std::getenv("VZ_STUDIO_HOME");
    if (home_override && home_override[0])
        return std::string(home_override) + "/logs/studio.log";
    const char* xdg = std::getenv("XDG_DATA_HOME");
    const char* home = std::getenv("HOME");
    std::string root = (xdg && xdg[0]) ? std::string(xdg)
                       : (home && home[0] ? std::string(home) + "/.local/share" : std::string("."));
    return root + "/VzAiStudio/logs/studio.log";
#endif
}

void ensure_log_dir(const std::string& file) {
    auto slash = file.find_last_of("/\\");
    if (slash == std::string::npos)
        return;
    std::string dir = file.substr(0, slash);
#ifdef _WIN32
    CreateDirectoryA((dir.substr(0, dir.find_last_of("/\\"))).c_str(), nullptr);
    CreateDirectoryA(dir.c_str(), nullptr);
#else
    std::error_code ec;
    std::filesystem::create_directories(dir, ec);
#endif
}

std::string now_stamp() {
    using clock = std::chrono::system_clock;
    auto now = clock::now();
    std::time_t t = clock::to_time_t(now);
    std::tm tm{};
#ifdef _WIN32
    localtime_s(&tm, &t);
#else
    localtime_r(&t, &tm);
#endif
    auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(now.time_since_epoch()) % 1000;
    char buf[64];
    std::snprintf(buf, sizeof(buf), "%04d-%02d-%02d %02d:%02d:%02d.%03d",
                  tm.tm_year + 1900, tm.tm_mon + 1, tm.tm_mday,
                  tm.tm_hour, tm.tm_min, tm.tm_sec, static_cast<int>(ms.count()));
    return buf;
}

void append_studio_log(const std::string& message) {
    std::lock_guard<std::mutex> lk(g_log_mutex);
    try {
        const std::string path = studio_log_path();
        ensure_log_dir(path);
        std::ofstream out(path, std::ios::app);
        if (!out)
            return;
        out << now_stamp() << "\t資訊\t" << message << "\n";
    } catch (...) {
        // 記錄失敗不可影響推論。
    }
}

void resolve_omp_symbols() {
    std::call_once(g_omp_once, [] {
#ifdef _WIN32
        const char* mods[] = {"libiomp5md.dll", "libomp.dll", "vcomp140.dll", "torch_cpu.dll", nullptr};
        for (int i = 0; mods[i]; ++i) {
            HMODULE m = GetModuleHandleA(mods[i]);
            if (!m)
                m = LoadLibraryA(mods[i]);
            if (!m)
                continue;
            auto set_fn = reinterpret_cast<omp_set_fn>(GetProcAddress(m, "omp_set_num_threads"));
            auto get_fn = reinterpret_cast<omp_get_fn>(GetProcAddress(m, "omp_get_max_threads"));
            if (set_fn && get_fn) {
                g_omp_set = set_fn;
                g_omp_get = get_fn;
                break;
            }
        }
#else
        g_omp_set = reinterpret_cast<omp_set_fn>(dlsym(RTLD_DEFAULT, "omp_set_num_threads"));
        g_omp_get = reinterpret_cast<omp_get_fn>(dlsym(RTLD_DEFAULT, "omp_get_max_threads"));
        if (!g_omp_set || !g_omp_get) {
            void* h = dlopen("libgomp.so.1", RTLD_LAZY);
            if (!h)
                h = dlopen("libiomp5.so", RTLD_LAZY);
            if (h) {
                if (!g_omp_set)
                    g_omp_set = reinterpret_cast<omp_set_fn>(dlsym(h, "omp_set_num_threads"));
                if (!g_omp_get)
                    g_omp_get = reinterpret_cast<omp_get_fn>(dlsym(h, "omp_get_max_threads"));
            }
        }
#endif
    });
}

void set_this_thread_omp(int n) {
    n = std::max(1, std::min(n, 256));
    resolve_omp_symbols();
    if (g_omp_set)
        g_omp_set(n);
}

int get_this_thread_omp() {
    resolve_omp_symbols();
    if (g_omp_get)
        return std::max(1, g_omp_get());
#ifdef VZ_WITH_LIBTORCH
    try {
        return std::max(1, at::get_num_threads());
    } catch (...) {
    }
#endif
    return 1;
}

void consume_aten_lazy_init() {
#ifdef VZ_WITH_LIBTORCH
    try {
        // 先讓本執行緒完成 ATen lazy init，避免稍後第一次平行運算把 omp 設回行程預設。
        (void)at::get_num_threads();
    } catch (...) {
    }
#endif
}

int desired_intra_locked_env() {
    // 機器已指定執行緒時，沿用目前環境，不自動分配。
    const std::string omp = env_or_empty("OMP_NUM_THREADS");
    const std::string mkl = env_or_empty("MKL_NUM_THREADS");
    const std::string raw = !omp.empty() ? omp : mkl;
    int n = std::atoi(raw.c_str());
    if (n <= 0)
        n = g_physical.load();
    return std::max(1, std::min(n, 256));
}

int share_model_count() {
    // 跨行程同時跑時，本行程可能只開 1 個模型；環境變數可告知整機模型數。
    const int local = std::max(0, g_cpu_models.load());
    const int peer = std::max(0, g_peer_models.load());
    return std::max(local, peer);
}

int desired_intra() {
    if (g_env_locked.load())
        return desired_intra_locked_env();
    int fixed = g_fixed_threads.load();
    if (fixed > 0)
        return std::max(1, std::min(fixed, 256));
    return cpu_share_compute_intra(g_physical.load(), share_model_count());
}

void log_allocation_if_changed() {
    const int n = g_physical.load();
    const int m = g_cpu_models.load();
    const int k = desired_intra();
    std::lock_guard<std::mutex> lk(g_log_mutex);
    if (n == g_last_logged_n && m == g_last_logged_m && k == g_last_logged_k)
        return;
    g_last_logged_n = n;
    g_last_logged_m = m;
    g_last_logged_k = k;
    char buf[256];
    std::snprintf(buf, sizeof(buf), "CPU 分配：實體核心 %d，同時開著 %d 個 CPU 模型（整機 %d），每個 %d 條執行緒",
                  n, m, share_model_count(), k);
    g_last_alloc_log = buf;
    // 已持有 g_log_mutex，直接寫檔，避免重入。
    try {
        const std::string path = studio_log_path();
        ensure_log_dir(path);
        std::ofstream out(path, std::ios::app);
        if (out)
            out << now_stamp() << "\t資訊\t" << g_last_alloc_log << "\n";
    } catch (...) {
    }
}

bool original_env_locked() {
    // C# 會在載入本 DLL 前，先把「機器原本有沒有設 OMP／MKL」寫進這個標記。
    // 否則 C# 為了避免開滿核心而寫入的一半核心預設，會被誤判成機器設定。
    const std::string marker = env_or_empty("VZ_CPU_SHARE_ENV_LOCKED");
    if (!marker.empty())
        return marker[0] == '1';
    return env_is_set("OMP_NUM_THREADS") || env_is_set("MKL_NUM_THREADS");
}

void init_impl() {
    const int physical = std::max(1, detect_physical_cores());
    g_physical.store(physical);

    const bool locked = original_env_locked();
    g_env_locked.store(locked);

    // 必須在 OpenMP 初始化前設定。未指定時改為被動等待，避免同行程多模型互相自旋搶核。
    set_env_if_empty("OMP_WAIT_POLICY", "PASSIVE");
    set_env_if_empty("KMP_BLOCKTIME", "0");

    // 跨行程 cpushare：VZ_CPU_SHARE_MODELS 表示整台機器同時要跑的 CPU 模型數。
    const std::string peer_text = env_or_empty("VZ_CPU_SHARE_MODELS");
    int peer = std::atoi(peer_text.c_str());
    if (peer > 0)
        g_peer_models.store(std::min(peer, 256));

    const bool topology_logged = env_is_set("VZ_CPU_SHARE_TOPOLOGY_LOGGED");
    char buf[512];
    if (locked) {
        if (!topology_logged) {
            std::snprintf(buf, sizeof(buf),
                          "CPU 拓樸：實體核心 %d。偵測到機器已設定 OMP_NUM_THREADS=%s、MKL_NUM_THREADS=%s，依機器設定執行，不自動分配。",
                          physical,
                          env_or_empty("OMP_NUM_THREADS").c_str(),
                          env_or_empty("MKL_NUM_THREADS").c_str());
            append_studio_log(buf);
        }
    } else {
        const int half = std::max(1, physical / 2);
        const std::string half_text = std::to_string(half);
        // 必須在 LibTorch／OpenMP 初始化之前設定，否則預設會開滿所有核心。
        set_env_if_empty("OMP_NUM_THREADS", half_text);
        set_env_if_empty("MKL_NUM_THREADS", half_text);
        if (!topology_logged) {
            std::snprintf(buf, sizeof(buf),
                          "CPU 拓樸：實體核心 %d。未設定 OMP_NUM_THREADS／MKL_NUM_THREADS，已在載入 LibTorch／OpenMP 前將預設執行緒設為實體核心的一半（%d）。推論時再依「實體核心÷CPU 模型數」於各推論執行緒分配。",
                          physical, half);
            append_studio_log(buf);
        }
    }
}

}  // namespace

void cpu_share_ensure_init() {
    std::call_once(g_init_once, init_impl);
}

int cpu_share_physical_cores() {
    cpu_share_ensure_init();
    return g_physical.load();
}

bool cpu_share_env_locked() {
    cpu_share_ensure_init();
    return g_env_locked.load();
}

void cpu_share_set_mode(int fixed_threads) {
    cpu_share_ensure_init();
    g_fixed_threads.store(fixed_threads > 0 ? std::min(fixed_threads, 256) : 0);
    log_allocation_if_changed();
}

int cpu_share_register_session(int is_cpu) {
    cpu_share_ensure_init();
    const int token = g_next_token.fetch_add(1);
    {
        std::lock_guard<std::mutex> lk(g_session_mutex);
        g_sessions.emplace_back(token, is_cpu ? 1 : 0);
        if (is_cpu)
            g_cpu_models.fetch_add(1);
    }
    log_allocation_if_changed();
    return token;
}

void cpu_share_unregister_session(int token) {
    if (token <= 0)
        return;
    cpu_share_ensure_init();
    {
        std::lock_guard<std::mutex> lk(g_session_mutex);
        for (auto it = g_sessions.begin(); it != g_sessions.end(); ++it) {
            if (it->first == token) {
                if (it->second)
                    g_cpu_models.fetch_sub(1);
                g_sessions.erase(it);
                break;
            }
        }
        if (g_cpu_models.load() < 0)
            g_cpu_models.store(0);
    }
    log_allocation_if_changed();
}

void cpu_share_set_session_cpu(int token, int is_cpu) {
    if (token <= 0)
        return;
    cpu_share_ensure_init();
    {
        std::lock_guard<std::mutex> lk(g_session_mutex);
        for (auto& s : g_sessions) {
            if (s.first != token)
                continue;
            const int now = is_cpu ? 1 : 0;
            if (s.second == now)
                return;
            if (now)
                g_cpu_models.fetch_add(1);
            else
                g_cpu_models.fetch_sub(1);
            s.second = now;
            break;
        }
        if (g_cpu_models.load() < 0)
            g_cpu_models.store(0);
    }
    log_allocation_if_changed();
}

int cpu_share_cpu_model_count() {
    cpu_share_ensure_init();
    return std::max(0, g_cpu_models.load());
}

int cpu_share_peer_model_count() {
    cpu_share_ensure_init();
    return std::max(0, g_peer_models.load());
}

void cpu_share_set_peer_models(int models) {
    cpu_share_ensure_init();
    g_peer_models.store(models > 0 ? std::min(models, 256) : 0);
}

int cpu_share_compute_intra(int physical_cores, int cpu_models) {
    const int cores = std::max(1, physical_cores);
    const int models = cpu_models <= 0 ? 1 : cpu_models;
    return std::max(1, cores / models);
}

int cpu_share_apply_infer_threads() {
    cpu_share_ensure_init();
    cpu_share_pin_interop_once();
    consume_aten_lazy_init();
    const int n = desired_intra();
    // at::set_num_threads 會寫入行程共用 atomic，其他執行緒之後 lazy init 會吃到最後一次設定。
    // OpenMP 的 omp_set_num_threads 是每條執行緒各自的 ICV，因此只在本推論執行緒設定。
    set_this_thread_omp(n);
    return get_this_thread_omp();
}

int cpu_share_this_thread_threads() {
    cpu_share_ensure_init();
    consume_aten_lazy_init();
    return get_this_thread_omp();
}

void cpu_share_set_this_thread_threads(int n) {
    cpu_share_ensure_init();
    consume_aten_lazy_init();
    set_this_thread_omp(n);
}

void cpu_share_pin_interop_once() {
#ifdef VZ_WITH_LIBTORCH
    bool expected = false;
    if (!g_interop_pinned.compare_exchange_strong(expected, true))
        return;
    try {
        if (at::get_num_interop_threads() != 1)
            at::set_num_interop_threads(1);
    } catch (...) {
        // 已開始 inter-op 並行後不允許再改，維持現況。
    }
#else
    g_interop_pinned.store(true);
#endif
}

std::string cpu_share_last_alloc_log() {
    std::lock_guard<std::mutex> lk(g_log_mutex);
    return g_last_alloc_log;
}

}  // namespace vz
