#pragma once

#include "vz_seg_engine.h"

#include <string>

namespace vz {

/// 是否為 YOLO11 偵測或實例分割架構名稱。
bool is_yolo_architecture(const std::string& architecture);

/// 是否為 YOLO11 實例分割架構。
bool is_yolo_seg_architecture(const std::string& architecture);

/// 以官方轉換後的訓練用 TorchScript 微調 YOLO11 偵測。載入時依類別數重建分類頭。
EngineResult train_yolo_detect(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user);

/// 載入 YOLO11 偵測 TorchScript，做 letterbox、DFL 解碼與 NMS，輸出與既有檢測相同的候選框 JSON。
EngineResult infer_yolo_detect(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels);

/// 以語意遮罩轉成的實例框／遮罩微調 YOLO11-seg。
EngineResult train_yolo_seg(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user);

/// YOLO11-seg 推論：輸出個體框與 mask，並把實例 mask 寫成既有分割流程使用的機率圖。
EngineResult infer_yolo_seg_batch(
    const std::string& config_json,
    const unsigned char* images,
    int batch_count,
    int width,
    int height,
    int channels,
    float* out_probs,
    int out_probs_len);

/// 以合成輸入量測 YOLO11 TorchScript 單張前向耗時。缺權重時誠實失敗。
EngineResult benchmark_yolo_speed(const std::string& config_json);

/// 梯度、合成收斂、1／3 通道推論與 CPU 計時。缺 TorchScript 時誠實失敗。
EngineResult run_yolo_self_test(const std::string& work_dir);

}  // namespace vz
