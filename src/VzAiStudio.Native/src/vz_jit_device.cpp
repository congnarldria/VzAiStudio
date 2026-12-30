#include "vz_jit_device.h"

#include "vz_json.h"
#include "vz_torch_runtime.h"
#include "vz_utf8_path.h"

#include <torch/csrc/jit/ir/constants.h>
#include <torch/csrc/jit/ir/ir.h>
#include <torch/csrc/jit/runtime/graph_executor.h>
#include <cmath>

#include <filesystem>
#include <sstream>
#include <stdexcept>
#include <string>
#include <vector>

namespace vz {
namespace fs = std::filesystem;
namespace {

bool is_tensor_type(const torch::jit::Value* value) {
    if (!value || !value->type()) return false;
    if (value->type()->cast<c10::TensorType>()) return true;
    return value->type()->kind() == c10::TypeKind::TensorType;
}

bool is_device_constant_value(torch::jit::Value* value) {
    if (!value) return false;
    auto iv = torch::jit::toIValue(value);
    if (!iv) return false;
    if (iv->isDevice()) return true;
    return false;
}

void collect_device_constants(torch::jit::Block* block, std::vector<torch::jit::Value*>& out) {
    if (!block) return;
    for (auto* node : block->nodes()) {
        if (node->kind() == c10::prim::Constant) {
            for (auto* output : node->outputs()) {
                if (is_device_constant_value(output)) out.push_back(output);
            }
        }
        for (auto* sub : node->blocks()) {
            collect_device_constants(sub, out);
        }
    }
}

int count_device_constants_in_graph(const std::shared_ptr<torch::jit::Graph>& graph) {
    if (!graph) return 0;
    std::vector<torch::jit::Value*> found;
    collect_device_constants(graph->block(), found);
    return static_cast<int>(found.size());
}

torch::jit::Value* find_tensor_for_device(torch::jit::Graph* graph) {
    if (!graph) return nullptr;
    for (auto* input : graph->inputs()) {
        if (is_tensor_type(input)) return input;
    }
    for (auto* node : graph->nodes()) {
        for (auto* output : node->outputs()) {
            if (is_tensor_type(output)) return output;
        }
    }
    return nullptr;
}

void move_graph_tensor_constants(torch::jit::Block* block, const torch::Device& device) {
    if (!block) return;
    for (auto* node : block->nodes()) {
        if (node->kind() == c10::prim::Constant && node->hasAttribute(c10::attr::value) &&
            node->kindOf(c10::attr::value) == torch::jit::AttributeKind::t) {
            auto tensor = node->t(c10::attr::value);
            if (tensor.defined() && tensor.device() != device) {
                node->t_(c10::attr::value, tensor.to(device));
            }
        }
        for (auto* sub : node->blocks()) {
            move_graph_tensor_constants(sub, device);
        }
    }
}

void rewrite_graph_device_constants(const std::shared_ptr<torch::jit::Graph>& graph, const torch::Device& fallback) {
    if (!graph) return;
    move_graph_tensor_constants(graph->block(), fallback);

    std::vector<torch::jit::Value*> constants;
    collect_device_constants(graph->block(), constants);
    if (constants.empty()) return;

    torch::jit::Value* tensor = find_tensor_for_device(graph.get());
    torch::jit::Value* device_value = nullptr;
    if (tensor) {
        auto* device_node = graph->create(c10::prim::device, 1);
        device_node->addInput(tensor);
        device_node->insertAfter(tensor->node());
        device_value = device_node->output();
        device_value->setType(c10::DeviceObjType::get());
    } else {
        device_value = graph->insertConstant(fallback);
    }

    for (auto* constant : constants) {
        if (!constant || constant == device_value) continue;
        constant->replaceAllUsesWith(device_value);
        if (constant->uses().empty() && constant->node()) {
            constant->node()->destroy();
        }
    }
}

void move_ivalue_tensors(torch::jit::Module& module, const torch::Device& device) {
    for (auto param : module.named_parameters(true)) {
        if (param.value.defined() && param.value.device() != device) {
            param.value.set_data(param.value.to(device));
        }
    }
    for (auto buf : module.named_buffers(true)) {
        if (buf.value.defined() && buf.value.device() != device) {
            buf.value.set_data(buf.value.to(device));
        }
    }
}

void move_tensor_attribute(torch::jit::Module& module, const std::string& name, const torch::jit::IValue& value, const torch::Device& device) {
    try {
        if (value.isTensor()) {
            auto t = value.toTensor();
            if (t.defined() && t.device() != device)
                module.setattr(name, t.to(device));
            return;
        }
        if (value.isTensorList()) {
            auto list = value.toTensorList();
            c10::List<torch::Tensor> moved;
            bool changed = false;
            for (const auto& elem : list) {
                torch::Tensor t = elem;
                if (t.defined() && t.device() != device) {
                    moved.push_back(t.to(device));
                    changed = true;
                } else {
                    moved.push_back(t);
                }
            }
            if (changed)
                module.setattr(name, moved);
        }
    } catch (...) {
        // 單一屬性搬移失敗時繼續處理其餘屬性。
    }
}

void move_named_attributes(torch::jit::Module& module, const torch::Device& device) {
    for (const auto& attr : module.named_attributes()) {
        move_tensor_attribute(module, attr.name, attr.value, device);
    }
    for (auto& child : module.named_children()) {
        move_named_attributes(child.value, device);
    }
}

void rewrite_module_graphs(torch::jit::Module& module, const torch::Device& device) {
    for (auto sub : module.modules()) {
        for (auto& method : sub.get_methods()) {
            try {
                rewrite_graph_device_constants(method.graph(), device);
            } catch (const std::exception& ex) {
                throw std::runtime_error(
                    std::string("改寫 TorchScript 子模組圖的裝置常數失敗（") + method.name() + "）：" + ex.what());
            }
        }
    }
}

int count_module_device_constants(torch::jit::Module& module) {
    int total = 0;
    for (auto sub : module.modules()) {
        for (auto& method : sub.get_methods()) {
            try {
                total += count_device_constants_in_graph(method.graph());
            } catch (...) {
            }
        }
    }
    return total;
}

torch::jit::script::Module make_tiny_cpu_module() {
    // 用 C++ 產生小模組，模擬 DETR 子模組把 device="cpu" 寫進圖。不用 Python。
    torch::jit::script::Module encoder("TinyEncoder");
    encoder.define(R"(
def forward(self, x):
    pos = torch.arange(4, device=torch.device("cpu"))
    y = x.to(device=torch.device("cpu"))
    return y + pos.to(dtype=y.dtype)
)");
    torch::jit::script::Module root("TinyDetr");
    root.register_module("encoder", encoder);
    root.define(R"(
def forward(self, x):
    return self.encoder.forward(x)
)");
    return root;
}


// 對改寫後的模組實際跑一次前向，確認輸出有定義、在目標裝置上，且數值有限。
// 與產品 DETR 前向相同，期間關閉 GraphExecutor 最佳化：LibTorch 2.9 SIMPLE executor
// 在 CUDA 上對改寫過的 DETR 子模組圖做最佳化時會丟 invalid vector subscript。
std::string forward_check_device_graph(torch::jit::script::Module& module, const torch::Device& device, const std::string& label) {
    torch::jit::GraphOptimizerEnabledGuard no_graph_optimizer(false);
    torch::NoGradGuard ng;
    // 不切 eval：D-FINE 訓練圖在 eval 模式前向會出現 Double/Float 型別不符，產品訓練路徑也不切 eval。
    auto x = torch::rand({1, 3, 640, 640}).to(device);
    auto out = module.forward({x});
    if (device.is_cuda()) torch::cuda::synchronize();
    std::vector<torch::Tensor> tensors;
    if (out.isTensor()) {
        tensors.push_back(out.toTensor());
    } else if (out.isTuple()) {
        for (const auto& e : out.toTuple()->elements()) {
            const c10::IValue item = e;
            if (item.isTensor()) tensors.push_back(item.toTensor());
        }
    } else if (out.isList()) {
        for (const auto& e : out.toList()) {
            const c10::IValue item = e;
            if (item.isTensor()) tensors.push_back(item.toTensor());
        }
    }
    if (tensors.empty()) {
        throw std::runtime_error(label + " 前向沒有回傳張量。");
    }
    for (const auto& t : tensors) {
        if (!t.defined()) throw std::runtime_error(label + " 前向輸出未定義。");
        if (t.device().type() != device.type()) {
            throw std::runtime_error(label + " 前向輸出裝置是 " + t.device().str() + "，預期 " + device.str() + "。");
        }
        const double s = t.to(torch::kCPU).to(torch::kFloat64).sum().item<double>();
        if (!std::isfinite(s)) throw std::runtime_error(label + " 前向輸出含有非有限數值。");
    }
    return device.str();
}

}  // namespace

void move_script_module_to_device(torch::jit::script::Module& module, const torch::Device& device) {
    try {
        module.to(device);
    } catch (...) {
        // 部分 TorchScript 在 to() 失敗時仍可逐一把參數搬過去。
    }
    move_ivalue_tensors(module, device);
    move_named_attributes(module, device);
    rewrite_module_graphs(module, device);
    assert_no_hardcoded_device_constants(module);
    // LibTorch 2.9 的 SIMPLE executor 若開啟 GraphExecutor 最佳化，CUDA 執行改寫過裝置的 DETR 子模組圖
    // （D-FINE 的 infer／train、RT-DETR 的 train）會丟 RuntimeError: invalid vector subscript。
    // 直接把裝置常數換成目標裝置、或只在第一次前向關閉最佳化，之後恢復，都仍會復發。
    // 這個函式只由 DETR 載入路徑呼叫；關閉後不恢復，後續前向與反向才不會再走到有問題的最佳化圖。
    // 旗標是行程全域，載入 DETR 之後，同一行程裡其他 TorchScript 模型也不再做這項圖最佳化。
    torch::jit::setGraphExecutorOptimize(false);
}

int count_hardcoded_device_constants(torch::jit::script::Module& module) {
    return count_module_device_constants(module);
}

void assert_no_hardcoded_device_constants(torch::jit::script::Module& module) {
    const int left = count_module_device_constants(module);
    if (left > 0) {
        throw std::runtime_error(
            "TorchScript 圖仍有 " + std::to_string(left) +
            " 個寫死的 device 常數（常見為 device=\"cpu\"）。"
            "這是 CPU 描跡把裝置寫進 aten::to／arange 造成的，只搬參數或 named attribute 無法修正。"
            "載入時應改寫子模組圖；若仍失敗，請用目前版本重新載入，或依 docs/DETR_DETECTION.md 以 C++ 檢查並重新產生權重。");
    }
}

std::string run_jit_device_graph_self_test(const std::string& json) {
    std::string err;
    Json js = json.empty() ? Json{} : Json::parse(json, err);
    if (!err.empty()) throw std::runtime_error("圖裝置自我測試 JSON 無效：" + err);

    auto tiny = make_tiny_cpu_module();
    const int before = count_hardcoded_device_constants(tiny);
    if (before <= 0) {
        throw std::runtime_error("小測試模組描跡後沒有寫死的 device 常數，無法驗證掃描。");
    }
    move_script_module_to_device(tiny, torch::kCPU);
    const int after = count_hardcoded_device_constants(tiny);
    if (after != 0) {
        throw std::runtime_error("小測試模組改寫後仍有寫死的 device 常數。");
    }
    {
        torch::NoGradGuard ng;
        auto out = tiny.forward({torch::ones({1, 4})}).toTensor();
        if (!out.defined() || out.device().is_cuda()) {
            throw std::runtime_error("小測試模組在 CPU 前向失敗。");
        }
    }

    // 圖裝置自我測試的進入點不會設定 executor。產品預設關閉 profiling，走 SIMPLE executor。
    // 這裡比照產品，否則測試會走 profiling executor，攔不到 SIMPLE executor 的 CUDA 錯誤。
    torch::jit::getProfilingMode() = false;
    torch::jit::getExecutorMode() = false;
    prepare_cuda_runtime_for_process();
    int loaded = 0;
    int cpu_forward = 0;
    int cuda_forward = 0;
    int before_load = 0;
    const std::string models_dir = js.get_string("modelsDir");
    if (!models_dir.empty()) {
        const char* names[] = {
            "RtDetrR18.train.torchscript.pt",
            "RtDetrR18.infer.torchscript.pt",
            "DFineN.train.torchscript.pt",
            "DFineN.infer.torchscript.pt",
        };
        for (const char* name : names) {
            auto path = fs::path(utf8_to_path(models_dir)) / name;
            if (!fs::exists(path)) continue;
            auto module = torch::jit::load(path_to_utf8(path), torch::kCPU);
            before_load += count_hardcoded_device_constants(module);
            move_script_module_to_device(module, torch::kCPU);
            if (count_hardcoded_device_constants(module) != 0) {
                throw std::runtime_error(std::string(name) + " 改寫後仍有寫死的 device 常數。");
            }
            // 不只數常數：真的跑前向。先前只檢查常數個數，沒攔到改寫後前向的 invalid vector subscript。
            forward_check_device_graph(module, torch::Device(torch::kCPU), std::string(name) + " CPU");
            ++cpu_forward;
            if (cuda_available_safe()) {
                auto cuda_module = torch::jit::load(path_to_utf8(path), torch::Device(torch::kCUDA, 0));
                move_script_module_to_device(cuda_module, torch::Device(torch::kCUDA, 0));
                if (count_hardcoded_device_constants(cuda_module) != 0) {
                    throw std::runtime_error(std::string(name) + " 搬到 CUDA 後仍有寫死的 device 常數。");
                }
                forward_check_device_graph(cuda_module, torch::Device(torch::kCUDA, 0), std::string(name) + " CUDA");
                ++cuda_forward;
            }
            ++loaded;
        }
        if (loaded > 0 && before_load <= 0) {
            throw std::runtime_error("已載入 DETR TorchScript，但掃描不到寫死的 device 常數，檢查可能失效。");
        }
    }

    std::ostringstream os;
    os << "{\"ok\":true,\"tinyBefore\":" << before
       << ",\"tinyAfter\":" << after
       << ",\"loadedModels\":" << loaded
       << ",\"modelsBeforeRewrite\":" << before_load
       << ",\"cpuForward\":" << cpu_forward
       << ",\"cudaForward\":" << cuda_forward
       << "}";
    return os.str();
}

}  // namespace vz
