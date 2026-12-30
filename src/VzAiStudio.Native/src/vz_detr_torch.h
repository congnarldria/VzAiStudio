#pragma once

#include "vz_seg_engine.h"

#include <string>

namespace vz {

/// 是否為 RT-DETR／D-FINE 架構名稱。
bool is_detr_architecture(const std::string& architecture);

/// 以官方轉換後的訓練用 TorchScript 做 DETR 系微調。載入時依類別數重建分類頭，並加上編碼器與各 decoder 層輔助損失。
EngineResult train_detr(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user);

/// 載入 TorchScript，輸出與既有檢測相同的候選框 JSON。
EngineResult infer_detr(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels);

/// 以合成輸入量測 DETR TorchScript 單張前向耗時。缺權重時誠實失敗。
EngineResult benchmark_detr_speed(const std::string& config_json);

/// 實際執行 DETR 梯度、產品預設合成資料收斂與 BatchNorm 推論一致性測試。缺權重時誠實失敗。
EngineResult run_detr_self_test(const std::string& work_dir_or_json);

/// CPU 可跑：掃描／改寫 TorchScript 圖裡寫死的 device 常數。
EngineResult run_jit_device_graph_self_test_engine(const std::string& json);

}  // namespace vz
