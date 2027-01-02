#pragma once

#include "vz_utf8_path.h"

#include <torch/torch.h>

#include <filesystem>
#include <string>
#include <vector>

namespace vz {

struct DeviceChoice {
    bool ok = true;
    bool use_cuda = false;
    bool use_fp16 = false;
    int cpu_threads = 1;
    torch::Device device{torch::kCPU};
    std::string requested = "auto";
    std::string resolved = "cpu";
    std::string message;
    std::string error;
};

std::string normalize_device_mode(std::string mode, bool prefer_cuda);
/// CUDA_VISIBLE_DEVICES 未設定時允許載入 CUDA 執行期。
/// 設成空字串、-1，或沒有任何有效裝置編號時，視為沒有可用 GPU，不得載入 nvcuda／cudart。
bool cuda_visible_devices_allow_runtime();
bool cuda_available_safe();
/// 把 DLL 搜尋釘在 LibTorch lib，並在初始化 cuBLAS 之前設好 CUBLAS_WORKSPACE_CONFIG。
void pin_libtorch_cuda_search();
/// 同時寫 Win32 與 CRT 的 CUBLAS_WORKSPACE_CONFIG。必須在 torch_cuda／cuBLAS 初始化之前呼叫。
void ensure_cublas_workspace_config();
/// 釘選搜尋路徑、預載 LibTorch cu126 CUDA 執行期。沒有 nvcuda 時只設環境，不載 CUDA DLL。
void prepare_cuda_runtime_for_process();
/// 診斷 JSON：CUBLAS 的 Win32／CRT 值、已載入 CUDA 模組完整路徑、cuda 是否可用。
std::string cuda_runtime_diagnostics_json();
/// 推論期執行環境：預設關閉 TorchScript profiling／specialization，避免新尺寸觸發重新編譯。
/// 同時套用統一的 cuDNN 設定（benchmark 預設關）。
void configure_infer_runtime_once();
/// 統一設定 cuDNN benchmark：預設關閉，需要舊行為時設 VZ_CUDNN_BENCHMARK=1。
void configure_cudnn_runtime_once();
/// YOLO BatchNorm 檢查專用：關閉 cuDNN benchmark／TF32，並要求決定性演算法。
void prepare_yolo_bn_eval_cudnn();
int default_cpu_threads();
void apply_cpu_threads(int threads);
/// 強制 CPU 訓練時把 ATen intra-op 設成指定值，結束後還原。推論仍只改本執行緒 OpenMP。
struct CpuTrainAtenGuard {
    int prev = 0;
    bool active = false;
    CpuTrainAtenGuard(bool cpu, int threads);
    ~CpuTrainAtenGuard();
    CpuTrainAtenGuard(const CpuTrainAtenGuard&) = delete;
    CpuTrainAtenGuard& operator=(const CpuTrainAtenGuard&) = delete;
};
/// CUDA 初始化後，主機 MXCSR 可能被改成 FTZ／DAZ。CPU 訓練前恢復 IEEE，避免小梯度被沖成 0。
void restore_cpu_ieee_fp_mode();
/// 行程結束前同步 CUDA。只有 CUDA 執行期已經載入時才同步，不可在此時才去載入驅動。
void release_cuda_runtime_for_process_exit();
DeviceChoice resolve_device(const std::string& mode_in, bool prefer_cuda, bool want_fp16, int cpu_threads);
std::string device_name(const torch::Device& d);
std::string torch_version_text();

/// 只把浮點參數／緩衝轉型，絕不呼叫 model->to(kFloat32/kFloat16)，以免破壞 BatchNorm2d::num_batches_tracked。
void convert_floating_dtype(torch::nn::Module& module, torch::ScalarType dtype);

/// 在建構模型（權重初始化）之前固定 LibTorch 亂數種子，確保相同 Seed 的權重初始化可重現。
/// CUDA 只在 cuda_available_safe() 確認可用時才設定，沒有 nvcuda.dll 也不會崩潰。
/// seed_cuda=false 時只固定 CPU 亂數，避免強制 CPU 訓練又去初始化 CUDA。
void apply_training_seed(uint64_t seed, bool seed_cuda = true);
/// 讀取主機 FTZ／DAZ，供診斷確認 CPU 訓練是否仍在 IEEE 模式。
std::string cpu_ieee_fp_mode_text();
/// DETR CUDA 訓練：關閉 benchmark／TF32，並要求決定性 cuDNN。結束後必須還原，避免拖慢後續推論。
void prepare_detr_cuda_train();
void restore_detr_cuda_train(
    bool benchmark,
    bool deterministic_cudnn,
    bool allow_tf32_cublas,
    bool allow_tf32_cudnn);
struct DetrCudaTrainGuard {
    bool active = false;
    bool prev_benchmark = false;
    bool prev_deterministic_cudnn = false;
    bool prev_tf32_cublas = true;
    bool prev_tf32_cudnn = true;
    explicit DetrCudaTrainGuard(bool cuda);
    ~DetrCudaTrainGuard();
    DetrCudaTrainGuard(const DetrCudaTrainGuard&) = delete;
    DetrCudaTrainGuard& operator=(const DetrCudaTrainGuard&) = delete;
};

/// 預設關閉。設 VZ_GPUFIX_DIAG=1 時把對照診斷寫到 stderr，不改變訓練或推論結果。
bool gpufix_diag_enabled();
void gpufix_diag(const std::string& line);

bool read_file_bytes(const std::string& path, std::vector<uint8_t>& out);

}  // namespace vz
