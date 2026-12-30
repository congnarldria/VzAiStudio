#pragma once

#include <string>

namespace vz {

/// 啟動時偵測實體核心、必要時在載入 OpenMP 前設定預設執行緒，並寫入 studio.log。
void cpu_share_ensure_init();

/// 實體核心數（Windows 以 RelationProcessorCore 計算，不含超執行緒）。
int cpu_share_physical_cores();

/// 機器或使用者是否已設定 OMP_NUM_THREADS／MKL_NUM_THREADS。已設定時不自動分配。
bool cpu_share_env_locked();

/// 設定 CPU 執行緒模式。fixed_threads<=0 表示自動（實體核心÷CPU 模型數）；>0 表示固定 N。
void cpu_share_set_mode(int fixed_threads);

/// 登記一個已開啟的推論 session。is_cpu 為 0（GPU）時不計入 CPU 模型數。回傳權杖，失敗為 0。
int cpu_share_register_session(int is_cpu);

/// 依權杖取消登記。權杖無效時忽略。
void cpu_share_unregister_session(int token);

/// session 裝置在 CPU／GPU 之間切換時更新計數。
void cpu_share_set_session_cpu(int token, int is_cpu);

/// 目前開著且走 CPU 的模型數。
int cpu_share_cpu_model_count();

/// 跨行程同時跑時，整機 CPU 模型數；0 表示未指定。
int cpu_share_peer_model_count();

/// 設定跨行程整機 CPU 模型數；0 表示只看本行程。
void cpu_share_set_peer_models(int models);

/// 計算自動分配的 intra-op 執行緒數：max(1, 實體核心÷CPU模型數)。模型數為 0 時以 1 計。
int cpu_share_compute_intra(int physical_cores, int cpu_models);

/// 在目前這條執行緒套用推論用 intra-op 執行緒數。不加跨模型鎖。
/// 回傳本執行緒實際查到的執行緒數。
int cpu_share_apply_infer_threads();

/// 查詢目前執行緒的 OpenMP／intra-op 執行緒數。
int cpu_share_this_thread_threads();

/// 測試用：只在目前執行緒設定 OpenMP 執行緒數，不改行程共用的 at::set_num_threads。
void cpu_share_set_this_thread_threads(int n);

/// 將 inter-op 固定為 1。LibTorch 尚未載入時延後到第一次推論。
void cpu_share_pin_interop_once();

/// 最近一次寫入 studio.log 的「CPU 分配」內容；數字相同時不重複寫。
std::string cpu_share_last_alloc_log();

}  // namespace vz
