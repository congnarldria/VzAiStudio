#pragma once

#include <torch/script.h>
#include <torch/torch.h>

#include <string>

namespace vz {

/// 把 TorchScript 模組的參數、buffer、非參數屬性（例如 pos_embed）、圖內常數，以及動態產生的位置編碼搬到目標裝置。
/// RT-DETR 的 pos_embed 常在 forward 裡用 aten::arange 依特徵圖尺寸重算；描跡若在 CPU 上完成，
/// 這些節點不會跟著 jit::load 的 map_location 移動，CUDA 推論就會裝置不一致。
void move_script_module_to_device(torch::jit::script::Module& module, const torch::Device& device);

}  // namespace vz
