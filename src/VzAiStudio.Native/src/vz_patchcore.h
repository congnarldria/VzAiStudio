#pragma once

#include "vz_json.h"
#include "vz_seg_engine.h"
#include <string>

namespace vz::patchcore {

/// config 的 architecture 是否指定 PatchCore。
bool requested(const Json& cfg);

/// 模型檔開頭是否為 PatchCore 容器標記。推論一律以檔案內容為準，呼叫端傳入的 architecture 不影響。
bool is_model_file(const std::string& path);

/// 只用 OK 圖建立 PatchCore 記憶庫。classification 決定預設檔名。
EngineResult train(const Json& cfg, const Json& samples, const std::string& output_dir,
                   volatile int* stop_flag, vz_progress_cb progress, void* user, bool classification);

/// 推論。out_score 為 width*height 的 0..1 熱圖（0.5 為訓練時校準的門檻）。
EngineResult infer(const Json& cfg, const unsigned char* image, int width, int height, int channels,
                   float* out_score, int out_score_len, bool classification);

/// 改回其他架構訓練成功後，若最佳檢查點仍是舊的 PatchCore 模型就換成新權重。
void refresh_stale_best(const std::string& weights);

/// 釋放指定權重路徑的推論快取。
void release_infer_cache(const std::string& weights);

}  // namespace vz::patchcore
