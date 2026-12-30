#include "vz_jit_device.h"

#include <torch/csrc/jit/ir/ir.h>

#include <string>
#include <vector>

namespace vz {
namespace {

bool is_factory_node(const torch::jit::Node* node) {
    const auto kind = node->kind();
    return kind == c10::Symbol::fromQualString("aten::arange") ||
           kind == c10::Symbol::fromQualString("aten::zeros") ||
           kind == c10::Symbol::fromQualString("aten::ones") ||
           kind == c10::Symbol::fromQualString("aten::empty") ||
           kind == c10::Symbol::fromQualString("aten::full") ||
           kind == c10::Symbol::fromQualString("aten::linspace") ||
           kind == c10::Symbol::fromQualString("aten::eye") ||
           kind == c10::Symbol::fromQualString("aten::tensor") ||
           kind == c10::Symbol::fromQualString("aten::scalar_tensor");
}

void set_factory_device(torch::jit::Node* node, const torch::Device& device) {
    // 多數 factory schema 的 device 在倒數幾個引數。只改已經是 Device 常數、或尚未指定裝置的節點。
    torch::jit::Value* device_input = nullptr;
    for (size_t i = 0; i < node->inputs().size(); ++i) {
        auto* input = node->inputs()[i];
        if (input->type()->kind() == c10::TypeKind::DeviceObjType) {
            device_input = input;
            break;
        }
    }
    torch::jit::Graph* graph = node->owningGraph();
    torch::jit::Value* target = graph->insertConstant(device);
    target->node()->moveBefore(node);
    if (device_input) {
        node->replaceInputWith(device_input, target);
        return;
    }
    // 沒有 device 引數的舊 schema：在輸出後插入 to(device)，讓後續加法跟 CUDA 特徵在同一裝置。
    for (auto* output : node->outputs()) {
        if (!output->type()->cast<c10::TensorType>()) continue;
        auto* to_node = graph->create(c10::Symbol::fromQualString("aten::to"), 1);
        to_node->addInput(output);
        to_node->addInput(target);
        to_node->insertAfter(node);
        output->replaceAllUsesAfterNodeWith(to_node, to_node->output());
    }
}

void collect_graph_nodes(torch::jit::Block* block, const torch::Device& device, std::vector<torch::jit::Node*>& factories) {
    if (!block) return;
    for (auto* node : block->nodes()) {
        if (node->kind() == c10::prim::Constant && node->kindOf(c10::attr::value) == torch::jit::AttributeKind::t) {
            auto tensor = node->t(c10::attr::value);
            if (tensor.defined() && tensor.device() != device) {
                node->t_(c10::attr::value, tensor.to(device));
            }
        }
        if (is_factory_node(node)) factories.push_back(node);
        for (auto* sub : node->blocks()) {
            collect_graph_nodes(sub, device, factories);
        }
    }
}

void move_graph_to_device(const std::shared_ptr<torch::jit::Graph>& graph, const torch::Device& device) {
    if (!graph) return;
    std::vector<torch::jit::Node*> factories;
    collect_graph_nodes(graph->block(), device, factories);
    for (auto* node : factories) {
        try {
            set_factory_device(node, device);
        } catch (...) {
            // 單一節點改寫失敗時繼續處理其餘節點，最後仍會 module.to(device)。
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
    // pos_embed 這類張量常是普通屬性，不是 parameter 也不是 buffer。module.to() 失敗時必須自行搬。
    for (const auto& attr : module.named_attributes()) {
        move_tensor_attribute(module, attr.name, attr.value, device);
    }
    for (auto& child : module.named_children()) {
        move_named_attributes(child.value, device);
    }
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
    try {
        move_graph_to_device(module.get_method("forward").graph(), device);
    } catch (...) {
        // 沒有 forward 或圖不可改時，至少參數與 buffer 已在目標裝置。
    }
    for (auto& method : module.get_methods()) {
        try {
            move_graph_to_device(method.graph(), device);
        } catch (...) {
        }
    }
}

}  // namespace vz
