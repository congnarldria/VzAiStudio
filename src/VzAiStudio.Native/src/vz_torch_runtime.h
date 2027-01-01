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
DeviceChoice resolve_device(const std::string& mode_in, bool prefer_cuda, bool want_fp16, int cpu_threads);
std::string device_name(const torch::Device& d);
std::string torch_version_text();

/// 只把浮點參數／緩衝轉型，絕不呼叫 model->to(kFloat32/kFloat16)，以免破壞 BatchNorm2d::num_batches_tracked。
void convert_floating_dtype(torch::nn::Module& module, torch::ScalarType dtype);

/// 在建構模型（權重初始化）之前固定 LibTorch 亂數種子，確保相同 Seed 的權重初始化可重現。
/// CUDA 只在 cuda_available_safe() 確認可用時才設定，沒有 nvcuda.dll 也不會崩潰。
void apply_training_seed(uint64_t seed);

/// 預設關閉。設 VZ_GPUFIX_DIAG=1 時把對照診斷寫到 stderr，不改變訓練或推論結果。
bool gpufix_diag_enabled();
void gpufix_diag(const std::string& line);

bool read_file_bytes(const std::string& path, std::vector<uint8_t>& out);

}  // namespace vz
