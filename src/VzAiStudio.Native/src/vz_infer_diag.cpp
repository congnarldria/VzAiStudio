#include "vz_infer_diag.h"

#include <atomic>
#include <chrono>
#include <sstream>

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#else
#include <ctime>
#endif

namespace vz {
namespace {

std::atomic<int> g_concurrent{0};
thread_local InferDiagSample g_last;
thread_local InferDiagSample g_accum;

void add_sample(InferDiagSample& dst, const InferDiagSample& src) {
    dst.native_wall_ms += src.native_wall_ms;
    dst.thread_cpu_ms += src.thread_cpu_ms;
    dst.cache_lock_wait_ms += src.cache_lock_wait_ms;
    dst.stamp_ms += src.stamp_ms;
    dst.forward_wall_ms += src.forward_wall_ms;
    dst.intra_threads = src.intra_threads;
    dst.aten_threads = src.aten_threads;
    dst.omp_threads = src.omp_threads;
    if (src.concurrent > dst.concurrent)
        dst.concurrent = src.concurrent;
    dst.calls += src.calls > 0 ? src.calls : 1;
}

void append_sample_json(std::ostringstream& os, const InferDiagSample& s) {
    os << "{"
       << "\"nativeWallMs\":" << s.native_wall_ms << ","
       << "\"threadCpuMs\":" << s.thread_cpu_ms << ","
       << "\"cacheLockWaitMs\":" << s.cache_lock_wait_ms << ","
       << "\"stampMs\":" << s.stamp_ms << ","
       << "\"forwardWallMs\":" << s.forward_wall_ms << ","
       << "\"intraThreads\":" << s.intra_threads << ","
       << "\"atenThreads\":" << s.aten_threads << ","
       << "\"ompThreads\":" << s.omp_threads << ","
       << "\"concurrent\":" << s.concurrent << ","
       << "\"calls\":" << s.calls
       << "}";
}

}  // namespace

InferDiagConcurrentGuard::InferDiagConcurrentGuard() {
    g_concurrent.fetch_add(1, std::memory_order_relaxed);
}

InferDiagConcurrentGuard::~InferDiagConcurrentGuard() {
    g_concurrent.fetch_sub(1, std::memory_order_relaxed);
}

void infer_diag_reset_thread() {
    g_last = InferDiagSample{};
    g_accum = InferDiagSample{};
}

void infer_diag_record(const InferDiagSample& sample) {
    g_last = sample;
    if (g_last.calls <= 0)
        g_last.calls = 1;
    add_sample(g_accum, g_last);
}

std::string infer_diag_thread_json() {
    std::ostringstream os;
    os << "{\"last\":";
    append_sample_json(os, g_last);
    os << ",\"accum\":";
    append_sample_json(os, g_accum);
    os << ",\"concurrentNow\":" << g_concurrent.load(std::memory_order_relaxed) << "}";
    return os.str();
}

InferDiagSample infer_diag_thread_accum() {
    return g_accum;
}

int infer_diag_concurrent() {
    return g_concurrent.load(std::memory_order_relaxed);
}

double infer_diag_thread_cpu_ms() {
#ifdef _WIN32
    FILETIME create{}, exit{}, kernel{}, user{};
    if (!GetThreadTimes(GetCurrentThread(), &create, &exit, &kernel, &user))
        return 0;
    ULARGE_INTEGER k{}, u{};
    k.LowPart = kernel.dwLowDateTime;
    k.HighPart = kernel.dwHighDateTime;
    u.LowPart = user.dwLowDateTime;
    u.HighPart = user.dwHighDateTime;
    return static_cast<double>(k.QuadPart + u.QuadPart) / 10000.0;
#else
    timespec ts{};
    if (clock_gettime(CLOCK_THREAD_CPUTIME_ID, &ts) != 0)
        return 0;
    return static_cast<double>(ts.tv_sec) * 1000.0 + static_cast<double>(ts.tv_nsec) / 1.0e6;
#endif
}

}  // namespace vz
