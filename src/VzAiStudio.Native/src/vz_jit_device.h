#pragma once

#include <torch/script.h>
#include <torch/torch.h>

#include <string>

namespace vz {

/// 把 TorchScript 模組的參數、buffer、非參數屬性（例如 pos_embed）、圖內張量常數搬到目標裝置，
/// 並改寫所有子模組方法圖裡寫死的 Device 常數。
/// RT-DETR／D-FINE 在 CPU 描跡後，encoder／decoder 會留下
/// `prim::Constant[value="cpu"]`，接著 `aten::to(..., device=cpu)` 把 pos_embed 拉回 CPU。
/// 只搬 named attributes 或只改根模組 forward 都救不回來，因為真正的常數在子模組圖。
void move_script_module_to_device(torch::jit::script::Module& module, const torch::Device& device);

/// 掃描模組與所有子模組方法圖，回傳仍寫死的 Device 常數個數。
int count_hardcoded_device_constants(torch::jit::script::Module& module);

/// 若改寫後仍有寫死的 Device 常數，丟出繁中錯誤。CPU 上也能抓到舊圖。
void assert_no_hardcoded_device_constants(torch::jit::script::Module& module);

/// CPU 可跑的圖裝置自我測試：描一個含 device=cpu 的小模組，確認掃描抓得到、改寫後清乾淨。
/// json 可含 modelsDir，有權重時再載入真實 DETR TorchScript 做同樣檢查。
std::string run_jit_device_graph_self_test(const std::string& json);

}  // namespace vz
