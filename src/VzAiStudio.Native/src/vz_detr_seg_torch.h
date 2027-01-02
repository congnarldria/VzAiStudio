#pragma once

#include "vz_seg_engine.h"

#include <string>

namespace vz {

/// 是否為 RF-DETR-Seg 實例分割架構名稱。
bool is_rfdetr_seg_architecture(const std::string& architecture);

/// 安裝 RF-DETR-Seg 推論權重。目前轉檔腳本只產出 infer TorchScript，微調迴圈尚未完成。
EngineResult train_rfdetr_seg(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user);

/// 載入 RF-DETR-Seg 並暖機，讓後續第一張正式推論不必再付載入成本。
EngineResult preload_rfdetr_seg(const std::string& config_json);

/// RF-DETR-Seg 推論：輸出每個實例的類別、分數、框與原圖尺寸二值遮罩，並寫入既有分割機率圖。
EngineResult infer_rfdetr_seg_batch(
    const std::string& config_json,
    const unsigned char* images,
    int batch_count,
    int width,
    int height,
    int channels,
    float* out_probs,
    int out_probs_len);

/// 遮罩解碼、座標還原、灰階輸入與 CPU／CUDA 前向自我測試。沒有官方權重時改用內建合成 TorchScript。
EngineResult run_rfdetr_seg_self_test(const std::string& work_dir_or_json);

}  // namespace vz
