#pragma once

#include <string>

namespace vz {

/// 單次原生推論的低開銷診斷。時間單位皆為毫秒。
struct InferDiagSample {
    double native_wall_ms = 0;
    double thread_cpu_ms = 0;
    double cache_lock_wait_ms = 0;
    double stamp_ms = 0;
    double forward_wall_ms = 0;
    int intra_threads = 0;
    int aten_threads = 0;
    int omp_threads = 0;
    int concurrent = 0;
    int calls = 0;
};

/// 進入原生推論時遞增同行程並發計數，離開時遞減。
struct InferDiagConcurrentGuard {
    InferDiagConcurrentGuard();
    ~InferDiagConcurrentGuard();
    InferDiagConcurrentGuard(const InferDiagConcurrentGuard&) = delete;
    InferDiagConcurrentGuard& operator=(const InferDiagConcurrentGuard&) = delete;
};

/// 重設目前執行緒的累計診斷。兩段式流程在一次 Run 內會呼叫多次原生推論。
void infer_diag_reset_thread();

/// 記錄一次原生推論，並累加到目前執行緒。
void infer_diag_record(const InferDiagSample& sample);

/// 讀取目前執行緒最近一次與累計診斷，寫成 JSON。
std::string infer_diag_thread_json();

/// 目前執行緒累計樣本。
InferDiagSample infer_diag_thread_accum();

/// 行程內正在進行的原生推論數。
int infer_diag_concurrent();

/// 目前執行緒 CPU 時間（毫秒）。失敗時回傳 0。
double infer_diag_thread_cpu_ms();

}  // namespace vz
