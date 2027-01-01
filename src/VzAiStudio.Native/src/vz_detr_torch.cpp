#include "vz_detr_torch.h"

#include "vz_jit_device.h"
#include "vz_json.h"
#include "vz_pixel_load.h"
#include "vz_torch_runtime.h"
#include "vz_utf8_path.h"

#include <torch/script.h>
#include <torch/torch.h>

#include <algorithm>
#include <atomic>
#include <cctype>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdlib>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <mutex>
#include <sstream>
#include <stdexcept>
#include <string>
#include <thread>
#include <vector>

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#endif

namespace vz {
namespace fs = std::filesystem;

namespace {

constexpr double kScoreBias = -4.59511985013459;  // bias_init_with_prob(0.01)

struct DetrBox {
    int class_id = 1;
    float x = 0, y = 0, w = 0, h = 0;
};

struct DetrSample {
    int width = 0, height = 0, channels = 3;
    std::vector<uint8_t> image;
    std::vector<uint8_t> ignore;
    std::vector<DetrBox> boxes;
};

struct DetrOutputs {
    torch::Tensor logits;
    torch::Tensor boxes;
    std::vector<std::pair<torch::Tensor, torch::Tensor>> aux;
};

std::string lower_copy(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}

bool is_head_param(const std::string& name) {
    const std::string n = lower_copy(name);
    return n.find("score_head") != std::string::npos ||
           n.find("bbox_head") != std::string::npos ||
           n.find("enc_score") != std::string::npos ||
           n.find("enc_bbox") != std::string::npos ||
           n.find("class_embed") != std::string::npos ||
           n.find("bbox_embed") != std::string::npos ||
           n.find("denoising_class_embed") != std::string::npos;
}

bool is_score_head_param(const std::string& name) {
    const std::string n = lower_copy(name);
    if (n.find("denoising_class_embed") != std::string::npos) return false;
    return n.find("enc_score_head") != std::string::npos ||
           n.find("dec_score_head") != std::string::npos ||
           n.find("class_embed") != std::string::npos;
}

void to_gray(DetrSample& s) {
    if (s.channels == 1) return;
    std::vector<uint8_t> g(static_cast<size_t>(s.width * s.height));
    for (int i = 0; i < s.width * s.height; ++i) {
        int r = s.image[i * 3], gv = s.image[i * 3 + 1], b = s.image[i * 3 + 2];
        g[i] = static_cast<uint8_t>((r * 77 + gv * 150 + b * 29) >> 8);
    }
    s.image.swap(g);
    s.channels = 1;
}

// 預訓練骨幹吃 3 通道。灰階複製成 R=G=B，避免 CUDA 上 1 通道首層卷積找不到框。
// 舊檢查點若首層已是 1 通道，仍走原本的單通道路徑。
void gray_to_rgb(DetrSample& s) {
    if (s.channels == 3) return;
    if (s.channels != 1) {
        throw std::runtime_error("DETR 灰階複製成三通道時，來源必須是 1 通道。");
    }
    std::vector<uint8_t> rgb(static_cast<size_t>(s.width * s.height * 3));
    for (int i = 0; i < s.width * s.height; ++i) {
        const uint8_t v = s.image[static_cast<size_t>(i)];
        rgb[static_cast<size_t>(i * 3)] = v;
        rgb[static_cast<size_t>(i * 3 + 1)] = v;
        rgb[static_cast<size_t>(i * 3 + 2)] = v;
    }
    s.image.swap(rgb);
    s.channels = 3;
}

bool wants_gray_channel(const std::string& channel_mode) {
    return channel_mode == "Gray" || channel_mode == "Grayscale";
}

bool load_sample(const Json& js, DetrSample& s, std::string& error) {
    s.width = js.get_int("width");
    s.height = js.get_int("height");
    s.channels = js.get_int("channels", 3);
    if (s.width <= 0 || s.height <= 0 || (s.channels != 1 && s.channels != 3)) {
        error = "DETR 樣本寬高或通道數無效。";
        return false;
    }
    int pixels = s.width * s.height;
    if (!vz::load_u8_image(js, "imagePtr", "imageStride", "imagePath", s.width, s.height, s.channels, s.image, error)) {
        error = "無法讀取 DETR 樣本影像：" + js.get_string("imagePath");
        return false;
    }
    if (!vz::load_u8_mask(js, "ignorePtr", "ignoreStride", "ignorePath", s.width, s.height, s.ignore, error, true)) {
        error = "無法讀取 DETR 不學習遮罩。";
        return false;
    }
    if (js.has("boxes") && js.get("boxes").type == Json::Type::Array) {
        for (const auto& b : js.get("boxes").a) {
            DetrBox box;
            box.class_id = std::max(1, b.get_int("classId", 1));
            box.x = static_cast<float>(b.get_number("x"));
            box.y = static_cast<float>(b.get_number("y"));
            box.w = static_cast<float>(b.get_number("w"));
            box.h = static_cast<float>(b.get_number("h"));
            s.boxes.push_back(box);
        }
    }
    return true;
}

torch::Tensor sample_to_nchw(const DetrSample& s, int dw, int dh) {
    auto t = torch::from_blob(
                 const_cast<uint8_t*>(s.image.data()),
                 {s.height, s.width, s.channels},
                 torch::kUInt8)
                 .clone();
    t = t.permute({2, 0, 1}).to(torch::kFloat32).div(255.0).unsqueeze(0);
    if (s.height != dh || s.width != dw) {
        t = torch::nn::functional::interpolate(
            t,
            torch::nn::functional::InterpolateFuncOptions()
                .size(std::vector<int64_t>{dh, dw})
                .mode(torch::kBilinear)
                .align_corners(false));
    }
    t = t.squeeze(0);
    // 自我測試影像已是 640，不會走 interpolate。permute 後 contig=0。
    // 訓練描跡吃的是連續 NCHW；D-FINE 的 CUDA depthwise／積分投影對步長比較敏感。
    return t.contiguous();
}

torch::Tensor detr_device_input(const DetrSample& s, int dw, int dh, const torch::Device& device) {
    auto input = sample_to_nchw(s, dw, dh).unsqueeze(0).to(device).to(torch::kFloat32);
    return input.contiguous();
}

torch::jit::script::Module load_module(const std::string& path, const torch::Device& device) {
    if (path.empty() || !fs::exists(utf8_to_path(path))) {
        throw std::runtime_error("找不到 DETR TorchScript 權重：" + path);
    }
    // map_location 會把參數搬到目標裝置，但 CPU 描跡寫進子模組圖的 device="cpu" 不會跟著動。
    auto module = torch::jit::load(path, device);
    move_script_module_to_device(module, device);
    return module;
}

struct DetrDeadline {
    volatile int* user_stop = nullptr;
    std::atomic<int> timed_out{0};
    std::chrono::steady_clock::time_point end{};
    bool has_deadline = false;
    int timeout_seconds = 0;

    bool stopped() {
        if (user_stop && *user_stop) return true;
        if (timed_out.load()) return true;
        if (has_deadline && std::chrono::steady_clock::now() >= end) {
            timed_out.store(1);
            return true;
        }
        return false;
    }

    volatile int* flag_ptr() { return user_stop; }
};

void start_deadline(DetrDeadline& d, int timeout_seconds, volatile int* user_stop) {
    d.user_stop = user_stop;
    d.timeout_seconds = timeout_seconds;
    if (timeout_seconds > 0) {
        d.has_deadline = true;
        d.end = std::chrono::steady_clock::now() + std::chrono::seconds(timeout_seconds);
    }
}

std::string timeout_message(const char* what, int timeout_seconds) {
    return std::string(what) + "超過 " + std::to_string(timeout_seconds) +
           " 秒仍未完成，已停止等待。請取消後重試，或檢查 CUDA 是否卡住。";
}

std::vector<std::string> split_dotted(const std::string& name) {
    std::vector<std::string> parts;
    std::string cur;
    for (char c : name) {
        if (c == '.') {
            if (!cur.empty()) parts.push_back(cur);
            cur.clear();
        } else {
            cur.push_back(c);
        }
    }
    if (!cur.empty()) parts.push_back(cur);
    return parts;
}

void setattr_tensor(torch::jit::Module& root, const std::string& dotted, const torch::Tensor& value) {
    auto parts = split_dotted(dotted);
    if (parts.empty()) throw std::runtime_error("DETR 參數名稱是空的。");
    torch::jit::Module cur = root;
    for (size_t i = 0; i + 1 < parts.size(); ++i) {
        cur = cur.attr(parts[i]).toModule();
    }
    cur.setattr(parts.back(), value);
}

int score_head_classes(torch::jit::Module& module) {
    int fallback = 0;
    for (auto p : module.named_parameters()) {
        const std::string n = lower_copy(p.name);
        if (n.find("weight") == std::string::npos || p.value.dim() != 2) continue;
        if (n.find("dec_score_head") != std::string::npos) {
            return static_cast<int>(p.value.size(0));
        }
        if (n.find("class_embed") != std::string::npos &&
            n.find("denoising_class_embed") == std::string::npos &&
            n.find("enc_out_class_embed") == std::string::npos) {
            fallback = static_cast<int>(p.value.size(0));
        }
    }
    return fallback;
}

void convert_first_conv_to_gray(torch::jit::Module& module) {
    // D-FINE 骨幹含大量 1 通道 depthwise 卷積，不可把第一個 1ch 權重誤判成已轉灰階。
    // 只改第一層輸入通道為 3 的卷積；若已是 1 通道則略過。
    bool saw_stem_gray = false;
    for (auto p : module.named_parameters()) {
        if (p.value.dim() != 4) continue;
        if (p.value.size(1) == 3) {
            // mean 會留下非葉張量，Adam 無法最佳化；先 detach 再設回可訓練。
            auto gray = p.value.detach().mean(1, true).contiguous();
            gray.set_requires_grad(p.value.requires_grad());
            setattr_tensor(module, p.name, gray.to(p.value.device()));
            return;
        }
        if (p.value.size(1) == 1) {
            const std::string n = lower_copy(p.name);
            if (n.find("stem") != std::string::npos || n.find("conv1") != std::string::npos ||
                n.find("patch_embed") != std::string::npos || n.find("projection") != std::string::npos) {
                saw_stem_gray = true;
            }
        }
    }
    if (saw_stem_gray) return;
    throw std::runtime_error("找不到可改成灰階的第一層 3 通道卷積。");
}

void rebuild_class_heads(torch::jit::Module& module, int num_classes) {
    const int current = score_head_classes(module);
    if (current == num_classes) return;
    if (current <= 0) throw std::runtime_error("找不到 DETR 分類頭，無法依節點類別數重建。");

    for (auto p : module.named_parameters()) {
        const std::string n = lower_copy(p.name);
        const bool is_cls_head =
            n.find("enc_score_head") != std::string::npos ||
            n.find("dec_score_head") != std::string::npos ||
            (n.find("class_embed") != std::string::npos && n.find("denoising_class_embed") == std::string::npos);
        if (is_cls_head && n.find("weight") != std::string::npos && p.value.dim() == 2) {
            auto w = torch::empty({num_classes, p.value.size(1)}, p.value.options());
            torch::nn::init::xavier_uniform_(w);
            setattr_tensor(module, p.name, w);
        } else if (is_cls_head && n.find("bias") != std::string::npos && p.value.dim() == 1) {
            auto b = torch::full({num_classes}, kScoreBias, p.value.options());
            setattr_tensor(module, p.name, b);
        } else if (n.find("denoising_class_embed") != std::string::npos && p.value.dim() == 2) {
            auto e = torch::zeros({num_classes + 1, p.value.size(1)}, p.value.options());
            if (num_classes > 0) {
                torch::nn::init::normal_(e.narrow(0, 0, num_classes));
            }
            setattr_tensor(module, p.name, e);
        }
    }
    if (score_head_classes(module) != num_classes) {
        throw std::runtime_error("重建 DETR 分類頭後類別數仍不符。");
    }
}

int first_conv_in_channels(torch::jit::Module& module) {
    bool saw_stem_gray = false;
    for (auto p : module.named_parameters()) {
        if (p.value.dim() != 4) continue;
        if (p.value.size(1) == 3) return 3;
        if (p.value.size(1) == 1) {
            const std::string n = lower_copy(p.name);
            if (n.find("stem") != std::string::npos || n.find("conv1") != std::string::npos ||
                n.find("patch_embed") != std::string::npos || n.find("projection") != std::string::npos) {
                saw_stem_gray = true;
            }
        }
    }
    return saw_stem_gray ? 1 : 0;
}

void freeze_batch_norm_modules(torch::jit::Module& module) {
    // LibTorch 的 modules() 回傳值，不能綁成非 const 參考。
    for (auto sub : module.modules()) {
        const auto type_name = sub.type()->name() ? sub.type()->name()->qualifiedName() : std::string();
        if (type_name.find("BatchNorm") != std::string::npos) {
            sub.eval();
        }
    }
}

std::vector<torch::Tensor> snapshot_running_mean(torch::jit::Module& module) {
    std::vector<torch::Tensor> out;
    for (auto b : module.named_buffers()) {
        if (b.name.find("running_mean") != std::string::npos) {
            out.push_back(b.value.detach().to(torch::kCPU).clone());
        }
    }
    return out;
}

bool running_mean_unchanged(const std::vector<torch::Tensor>& before, torch::jit::Module& module) {
    auto after = snapshot_running_mean(module);
    if (before.size() != after.size() || before.empty()) return false;
    for (size_t i = 0; i < before.size(); ++i) {
        if (!torch::equal(before[i], after[i])) return false;
    }
    return true;
}

void adapt_loaded_module(torch::jit::Module& module, int channels, int num_classes, bool rebuild_heads) {
    if (channels <= 1) convert_first_conv_to_gray(module);
    if (rebuild_heads) rebuild_class_heads(module, num_classes);
    freeze_batch_norm_modules(module);
}

DetrOutputs parse_outputs(const torch::jit::IValue& out) {
    if (!out.isTuple()) throw std::runtime_error("DETR TorchScript 輸出不是張量元組。");
    auto tup = out.toTuple();
    const auto n = tup->elements().size();
    if (n < 2 || n % 2 != 0) throw std::runtime_error("DETR TorchScript 輸出個數無效。");
    DetrOutputs parsed;
    parsed.logits = tup->elements()[0].toTensor();
    parsed.boxes = tup->elements()[1].toTensor();
    for (size_t i = 2; i < n; i += 2) {
        parsed.aux.emplace_back(tup->elements()[i].toTensor(), tup->elements()[i + 1].toTensor());
    }
    return parsed;
}

DetrOutputs forward_detr(torch::jit::script::Module& module, const torch::Tensor& input) {
    // 訓練描跡吃連續 NCHW。自我測試 640 圖在 permute 後 contig=0；CUDA 路徑對步長較敏感。
    auto x = input.is_contiguous() ? input : input.contiguous();
    return parse_outputs(module.forward({x}));
}

std::string tensor_diag(const torch::Tensor& t) {
    if (!t.defined()) return "undefined";
    std::ostringstream os;
    os << "device=" << t.device().str()
       << " dtype=" << t.scalar_type()
       << " contig=" << (t.is_contiguous() ? 1 : 0)
       << " ndim=" << t.dim();
    if (t.dim() > 0) {
        os << " sizes=";
        for (int64_t i = 0; i < t.dim(); ++i) {
            if (i) os << "x";
            os << t.size(i);
        }
    }
    try {
        os << " channels_last=" << (t.suggest_memory_format() == torch::MemoryFormat::ChannelsLast ? 1 : 0);
    } catch (...) {
    }
    if (t.numel() > 0 && t.is_floating_point()) {
        try {
            auto cpu = t.detach().to(torch::kCPU).to(torch::kFloat32).contiguous();
            os << " min=" << cpu.min().item<float>()
               << " max=" << cpu.max().item<float>()
               << " finite=" << (torch::isfinite(cpu).all().item<bool>() ? 1 : 0);
        } catch (...) {
            os << " stats=unavailable";
        }
    }
    return os.str();
}

void detr_diag_forward(const char* stage, const torch::Tensor& input, const DetrOutputs& outs) {
    if (!gpufix_diag_enabled()) return;
    gpufix_diag(std::string(stage) + " input " + tensor_diag(input));
    gpufix_diag(std::string(stage) + " logits " + tensor_diag(outs.logits));
    gpufix_diag(std::string(stage) + " boxes " + tensor_diag(outs.boxes));
    gpufix_diag(std::string(stage) + " auxCount=" + std::to_string(outs.aux.size()));
}

// 最小成本指派（Hungarian）。queries 通常 300，CPU 可接受。
std::vector<int> hungarian(const std::vector<std::vector<double>>& cost) {
    const int n = static_cast<int>(cost.size());
    const int m = n == 0 ? 0 : static_cast<int>(cost[0].size());
    const int dim = std::max(n, m);
    const double inf = 1e18;
    std::vector<std::vector<double>> a(dim, std::vector<double>(dim, 0.0));
    for (int i = 0; i < n; ++i)
        for (int j = 0; j < m; ++j)
            a[i][j] = cost[i][j];
    std::vector<double> u(dim + 1), v(dim + 1);
    std::vector<int> p(dim + 1), way(dim + 1);
    for (int i = 1; i <= dim; ++i) {
        p[0] = i;
        int j0 = 0;
        std::vector<double> minv(dim + 1, inf);
        std::vector<char> used(dim + 1, false);
        do {
            used[j0] = true;
            int i0 = p[j0], j1 = 0;
            double delta = inf;
            for (int j = 1; j <= dim; ++j) {
                if (used[j]) continue;
                double cur = a[i0 - 1][j - 1] - u[i0] - v[j];
                if (cur < minv[j]) {
                    minv[j] = cur;
                    way[j] = j0;
                }
                if (minv[j] < delta) {
                    delta = minv[j];
                    j1 = j;
                }
            }
            for (int j = 0; j <= dim; ++j) {
                if (used[j]) {
                    u[p[j]] += delta;
                    v[j] -= delta;
                } else {
                    minv[j] -= delta;
                }
            }
            j0 = j1;
        } while (p[j0] != 0);
        do {
            int j1 = way[j0];
            p[j0] = p[j1];
            j0 = j1;
        } while (j0);
    }
    std::vector<int> assign(n, -1);
    for (int j = 1; j <= dim; ++j) {
        if (p[j] >= 1 && p[j] <= n && j <= m) assign[p[j] - 1] = j - 1;
    }
    return assign;
}

torch::Tensor box_cxcywh_to_xyxy(const torch::Tensor& b) {
    auto cx = b.select(1, 0), cy = b.select(1, 1), w = b.select(1, 2), h = b.select(1, 3);
    return torch::stack({cx - 0.5 * w, cy - 0.5 * h, cx + 0.5 * w, cy + 0.5 * h}, 1);
}

torch::Tensor giou_loss(const torch::Tensor& pred, const torch::Tensor& tgt) {
    auto p = box_cxcywh_to_xyxy(pred);
    auto t = box_cxcywh_to_xyxy(tgt);
    auto ix1 = torch::max(p.select(1, 0), t.select(1, 0));
    auto iy1 = torch::max(p.select(1, 1), t.select(1, 1));
    auto ix2 = torch::min(p.select(1, 2), t.select(1, 2));
    auto iy2 = torch::min(p.select(1, 3), t.select(1, 3));
    auto iw = (ix2 - ix1).clamp_min(0);
    auto ih = (iy2 - iy1).clamp_min(0);
    auto inter = iw * ih;
    auto area_p = (p.select(1, 2) - p.select(1, 0)).clamp_min(0) * (p.select(1, 3) - p.select(1, 1)).clamp_min(0);
    auto area_t = (t.select(1, 2) - t.select(1, 0)).clamp_min(0) * (t.select(1, 3) - t.select(1, 1)).clamp_min(0);
    auto uni = area_p + area_t - inter;
    auto iou = inter / uni.clamp_min(1e-6);
    auto cx1 = torch::min(p.select(1, 0), t.select(1, 0));
    auto cy1 = torch::min(p.select(1, 1), t.select(1, 1));
    auto cx2 = torch::max(p.select(1, 2), t.select(1, 2));
    auto cy2 = torch::max(p.select(1, 3), t.select(1, 3));
    auto enclose = (cx2 - cx1).clamp_min(0) * (cy2 - cy1).clamp_min(0);
    auto giou = iou - (enclose - uni) / enclose.clamp_min(1e-6);
    return (1.0 - giou).mean();
}

torch::Tensor detr_loss(
    const torch::Tensor& logits,
    const torch::Tensor& boxes,
    const DetrSample& sample,
    int num_classes) {
    const int queries = static_cast<int>(logits.size(1));
    const int cls = std::min(num_classes, static_cast<int>(logits.size(2)));
    auto prob = logits.sigmoid().squeeze(0);
    auto pred = boxes.squeeze(0);
    std::vector<DetrBox> gts;
    for (const auto& box : sample.boxes) {
        int cx = std::clamp(static_cast<int>(box.x + box.w * 0.5f), 0, std::max(0, sample.width - 1));
        int cy = std::clamp(static_cast<int>(box.y + box.h * 0.5f), 0, std::max(0, sample.height - 1));
        if (!sample.ignore.empty() && sample.ignore[cy * sample.width + cx]) continue;
        gts.push_back(box);
    }

    auto cls_target = torch::zeros({queries, cls}, logits.options());
    torch::Tensor l1 = torch::zeros({}, logits.options());
    torch::Tensor giou = torch::zeros({}, logits.options());
    int matched = 0;
    if (!gts.empty()) {
        std::vector<std::vector<double>> cost(gts.size(), std::vector<double>(queries, 0.0));
        auto prob_cpu = prob.detach().to(torch::kCPU);
        auto pred_cpu = pred.detach().to(torch::kCPU);
        auto pa = prob_cpu.accessor<float, 2>();
        auto ba = pred_cpu.accessor<float, 2>();
        for (size_t gi = 0; gi < gts.size(); ++gi) {
            int cid = std::clamp(gts[gi].class_id, 1, cls) - 1;
            float tcx = (gts[gi].x + gts[gi].w * 0.5f) / std::max(1, sample.width);
            float tcy = (gts[gi].y + gts[gi].h * 0.5f) / std::max(1, sample.height);
            float tw = gts[gi].w / std::max(1, sample.width);
            float th = gts[gi].h / std::max(1, sample.height);
            for (int q = 0; q < queries; ++q) {
                double c_cls = -static_cast<double>(pa[q][cid]);
                double c_l1 = std::abs(ba[q][0] - tcx) + std::abs(ba[q][1] - tcy) +
                              std::abs(ba[q][2] - tw) + std::abs(ba[q][3] - th);
                cost[gi][q] = c_cls + 5.0 * c_l1;
            }
        }
        auto assign = hungarian(cost);
        std::vector<torch::Tensor> pred_m, tgt_m;
        for (size_t gi = 0; gi < gts.size(); ++gi) {
            int q = assign[gi];
            if (q < 0 || q >= queries) continue;
            int cid = std::clamp(gts[gi].class_id, 1, cls) - 1;
            cls_target[q][cid] = 1.0;
            float tcx = (gts[gi].x + gts[gi].w * 0.5f) / std::max(1, sample.width);
            float tcy = (gts[gi].y + gts[gi].h * 0.5f) / std::max(1, sample.height);
            float tw = std::max(1e-4f, gts[gi].w / std::max(1, sample.width));
            float th = std::max(1e-4f, gts[gi].h / std::max(1, sample.height));
            pred_m.push_back(pred[q].unsqueeze(0));
            tgt_m.push_back(torch::tensor({tcx, tcy, tw, th}, pred.options()).unsqueeze(0));
            ++matched;
        }
        if (matched > 0) {
            auto pred_cat = torch::cat(pred_m, 0);
            auto tgt_cat = torch::cat(tgt_m, 0);
            l1 = (pred_cat - tgt_cat).abs().mean();
            giou = giou_loss(pred_cat, tgt_cat);
        }
    }

    auto p = logits.squeeze(0).sigmoid();
    if (p.size(1) > cls) p = p.narrow(1, 0, cls);
    auto alpha = 0.25;
    auto gamma = 2.0;
    auto pos = cls_target;
    auto neg = 1.0 - cls_target;
    auto pos_loss = -alpha * torch::pow(1.0 - p, gamma) * torch::log(p.clamp_min(1e-6)) * pos;
    auto neg_loss = -(1.0 - alpha) * torch::pow(p, gamma) * torch::log((1.0 - p).clamp_min(1e-6)) * neg;
    // 官方 RT-DETR／D-FINE：focal 先對類別平均再對 query 加總，並乘上 query 數、除以 GT 數。
    // 若對全部 query 取 mean，分類梯度會小兩個數量級，合成資料 12 步內分數上不去。
    const double num_boxes = static_cast<double>(std::max(1, matched));
    auto focal = (pos_loss + neg_loss).mean(1).sum() * static_cast<double>(queries) / num_boxes;
    if (matched > 0) {
        l1 = l1 * 4.0;  // 先前是四座標平均，改回官方的座標加總
        giou = giou * static_cast<double>(matched);
    }
    return focal + 5.0 * l1 + 2.0 * giou;
}

double box_iou_xywh(double ax, double ay, double aw, double ah, double bx, double by, double bw, double bh) {
    const double ax2 = ax + aw, ay2 = ay + ah, bx2 = bx + bw, by2 = by + bh;
    const double ix1 = std::max(ax, bx), iy1 = std::max(ay, by);
    const double ix2 = std::min(ax2, bx2), iy2 = std::min(ay2, by2);
    const double inter = std::max(0.0, ix2 - ix1) * std::max(0.0, iy2 - iy1);
    const double uni = aw * ah + bw * bh - inter;
    return uni > 0 ? inter / uni : 0;
}

// 訓練曲線 recall 必須跟推論同一套框：scoreFloor=0.05、IoU>=0.5。
// 舊算法只看 scores>0.3。D-FINE 20 輪後最高分仍可能低於 0.3，但推論已能對上 GT。
double detr_train_recall(
    const torch::Tensor& logits,
    const torch::Tensor& boxes,
    const DetrSample& sample,
    int num_classes) {
    if (sample.boxes.empty())
        return 1.0;
    auto scores = logits.sigmoid().squeeze(0).to(torch::kCPU).contiguous();
    auto pred = boxes.squeeze(0).to(torch::kCPU).contiguous();
    if (scores.dim() != 2 || pred.dim() != 2)
        return 0.0;
    const int queries = static_cast<int>(scores.size(0));
    const int cls = std::min(num_classes, static_cast<int>(scores.size(1)));
    auto sa = scores.accessor<float, 2>();
    auto ba = pred.accessor<float, 2>();
    int matched = 0;
    std::vector<char> used(static_cast<size_t>(queries), 0);
    for (const auto& gt : sample.boxes) {
        int best_q = -1;
        double best_iou = 0.5;
        for (int q = 0; q < queries; ++q) {
            if (used[static_cast<size_t>(q)])
                continue;
            float best = sa[q][0];
            for (int c = 1; c < cls; ++c) {
                if (sa[q][c] > best)
                    best = sa[q][c];
            }
            if (!std::isfinite(best) || best < 0.05f)
                continue;
            const double cx = ba[q][0] * sample.width;
            const double cy = ba[q][1] * sample.height;
            const double bw = std::max(1.0, static_cast<double>(ba[q][2]) * sample.width);
            const double bh = std::max(1.0, static_cast<double>(ba[q][3]) * sample.height);
            const double x0 = cx - bw * 0.5;
            const double y0 = cy - bh * 0.5;
            const double iou = box_iou_xywh(gt.x, gt.y, gt.w, gt.h, x0, y0, bw, bh);
            if (iou >= best_iou) {
                best_iou = iou;
                best_q = q;
            }
        }
        if (best_q >= 0) {
            used[static_cast<size_t>(best_q)] = 1;
            ++matched;
        }
    }
    return static_cast<double>(matched) / static_cast<double>(sample.boxes.size());
}

torch::Tensor detr_total_loss(const DetrOutputs& outs, const DetrSample& sample, int num_classes) {
    auto loss = detr_loss(outs.logits, outs.boxes, sample, num_classes);
    for (const auto& aux : outs.aux) {
        loss = loss + detr_loss(aux.first, aux.second, sample, num_classes);
    }
    return loss;
}

void set_train_scope(torch::jit::script::Module& module, bool head_only) {
    for (auto p : module.named_parameters()) {
        bool train = !head_only || is_head_param(p.name);
        if (p.value.is_floating_point()) p.value.set_requires_grad(train);
    }
}

bool is_backbone_param(const std::string& name) {
    return lower_copy(name).find("backbone") != std::string::npos;
}

std::string score_head_grad_json(torch::jit::script::Module& module) {
    std::ostringstream os;
    os << "[";
    bool first = true;
    bool all_nonzero = true;
    int count = 0;
    for (auto p : module.named_parameters()) {
        if (!is_score_head_param(p.name)) continue;
        ++count;
        double g = 0;
        bool has = p.value.grad().defined();
        if (has) g = p.value.grad().abs().sum().item<double>();
        if (!has || !(g > 0)) all_nonzero = false;
        if (!first) os << ",";
        first = false;
        os << "{\"name\":\"" << json_escape(p.name) << "\",\"gradAbsSum\":" << g
           << ",\"nonzero\":" << ((has && g > 0) ? "true" : "false") << "}";
    }
    os << "]";
    std::ostringstream wrap;
    wrap << "{\"ok\":" << (all_nonzero && count > 0 ? "true" : "false")
         << ",\"scoreHeadCount\":" << count
         << ",\"allNonzero\":" << (all_nonzero && count > 0 ? "true" : "false")
         << ",\"heads\":" << os.str() << "}";
    return wrap.str();
}

std::mutex g_detr_cache_mutex;
std::string g_detr_cache_key;
// 行程生命期常駐，避免 Windows 結束時靜態解構 CUDA Module，而 torch_cuda 已先卸載，造成 0xC0000409。
torch::jit::script::Module* g_detr_cache_module = nullptr;
bool g_detr_cache_ready = false;

torch::jit::script::Module cached_infer_module(const std::string& weights, const torch::Device& device, int channels) {
    std::error_code ec;
    auto wpath = utf8_to_path(weights);
    auto fsize = fs::file_size(wpath, ec);
    auto fmtime = fs::last_write_time(wpath, ec).time_since_epoch().count();
    std::ostringstream ks;
    ks << weights << "|" << fsize << "|" << fmtime << "|" << device_name(device) << "|ch" << channels;
    std::lock_guard<std::mutex> lock(g_detr_cache_mutex);
    if (g_detr_cache_ready && g_detr_cache_module && g_detr_cache_key == ks.str()) {
        // 快取命中仍要把參數、buffer 與 pos_embed 等屬性再搬一次，避免跨裝置重用後張量留在舊裝置。
        move_script_module_to_device(*g_detr_cache_module, device);
        return *g_detr_cache_module;
    }
    auto module = load_module(weights, device);
    if (channels <= 1) convert_first_conv_to_gray(module);
    freeze_batch_norm_modules(module);
    module.eval();
    move_script_module_to_device(module, device);
    if (!g_detr_cache_module)
        g_detr_cache_module = new torch::jit::script::Module(std::move(module));
    else
        *g_detr_cache_module = std::move(module);
    g_detr_cache_key = ks.str();
    g_detr_cache_ready = true;
    return *g_detr_cache_module;
}

}  // namespace

void release_detr_infer_cache(const std::string& weights) {
    if (weights.empty()) return;
    std::lock_guard<std::mutex> lock(g_detr_cache_mutex);
    if (g_detr_cache_ready && g_detr_cache_key.find(weights) != std::string::npos) {
        g_detr_cache_ready = false;
        g_detr_cache_key.clear();
        if (g_detr_cache_module) {
            delete g_detr_cache_module;
            g_detr_cache_module = nullptr;
        }
    }
}

bool is_detr_architecture(const std::string& architecture) {
    std::string a;
    a.reserve(architecture.size());
    for (char c : architecture) {
        if (c == '-' || c == '_' || c == ' ') continue;
        a.push_back(static_cast<char>(std::tolower(static_cast<unsigned char>(c))));
    }
    return a.rfind("rtdetr", 0) == 0 ||
           a.rfind("dfine", 0) == 0 ||
           a.rfind("deim", 0) == 0 ||
           a.rfind("rfdetr", 0) == 0 ||
           a.rfind("lwdetr", 0) == 0;
}

EngineResult train_detr(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user) {
    EngineResult result;
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) { result.code = 1; result.error = "DETR 訓練組態 JSON 無效：" + err; return result; }
    Json smpj = Json::parse(samples_json, err);
    if (!err.empty()) { result.code = 1; result.error = "DETR 樣本清單 JSON 無效：" + err; return result; }
    if (smpj.type != Json::Type::Object || !smpj.has("samples") || smpj.get("samples").a.empty()) {
        result.code = 1; result.error = "DETR 訓練樣本清單是空的。"; return result;
    }

    const std::string architecture = cfgj.get_string("architecture");
    const std::string channel_mode = cfgj.get_string("channelMode", "Color");
    const std::string train_mode = cfgj.get_string("trainMode", "Regular");
    const bool resume = cfgj.get_bool("resume", false) || train_mode == "Resume";
    const bool head_only = lower_copy(cfgj.get_string("fineTuneScope", "full")) == "head";
    const bool grad_check = cfgj.get_bool("gradCheck", false);
    const int epochs = std::clamp(cfgj.get_int("epochs", 10), 1, 20000);
    const int batch_size = std::clamp(cfgj.get_int("batchSize", 1), 1, 512);
    const int input_w = std::max(32, cfgj.get_int("inputWidth", 640));
    const int input_h = std::max(32, cfgj.get_int("inputHeight", 640));
    const int num_classes = std::clamp(cfgj.get_int("numClasses", 1), 1, 254);
    const int cpu_threads = cfgj.get_int("cpuThreads", 0);
    const int seed = cfgj.get_int("seed", 0);
    const int timeout_seconds = std::max(0, cfgj.get_int("timeoutSeconds", 7200));
    const std::string device_mode = cfgj.get_string("deviceMode", "auto");
    std::string weights_out = cfgj.get_string("weightsOut");
    std::string detr_weights = cfgj.get_string("detrWeights");
    const double lr = std::max(1e-6, cfgj.get_number("learningRate", head_only ? 2e-4 : 1e-4));
    const bool want_gray = wants_gray_channel(channel_mode);

    std::vector<DetrSample> samples;
    for (const auto& item : smpj.get("samples").a) {
        DetrSample s;
        if (!load_sample(item, s, err)) { result.code = 1; result.error = err; return result; }
        samples.push_back(std::move(s));
    }

    try {
        fs::create_directories(utf8_to_path(output_dir));
        auto choice = resolve_device(device_mode, device_mode != "cpu", false, cpu_threads);
        if (!choice.ok) { result.code = 1; result.error = choice.error; return result; }
        apply_training_seed(static_cast<uint64_t>(seed != 0 ? seed : 20261229), choice.use_cuda);
        if (!choice.use_cuda)
            restore_cpu_ieee_fp_mode();
        else
            prepare_detr_cuda_train();
        CpuTrainAtenGuard aten_guard(!choice.use_cuda, choice.cpu_threads);
        if (gpufix_diag_enabled()) {
            gpufix_diag(std::string("train_detr arch=") + architecture +
                        " channelMode=" + channel_mode +
                        " requested=" + choice.requested +
                        " resolved=" + choice.resolved +
                        " device=" + device_name(choice.device) +
                        " seed=" + std::to_string(seed != 0 ? seed : 20261229) +
                        " epochs=" + std::to_string(epochs) +
                        " batch=" + std::to_string(batch_size) +
                        " lr=" + std::to_string(lr) +
                        " samples=" + std::to_string(samples.size()) +
                        " " + cpu_ieee_fp_mode_text());
        }
        if (weights_out.empty()) weights_out = path_to_utf8(utf8_to_path(output_dir) / "model.vzdet.pt");
        std::string load_path = resume || train_mode == "Incremental" ? weights_out : detr_weights;
        if (load_path.empty() || !fs::exists(utf8_to_path(load_path))) {
            result.code = 1;
            result.error = "找不到 DETR 訓練用 TorchScript。請先把官方權重放到模型目錄並執行 tools/convert_detr_torchscript.py。";
            return result;
        }

        DetrDeadline deadline;
        start_deadline(deadline, timeout_seconds, stop_flag);
        if (deadline.stopped() && stop_flag && *stop_flag) {
            result.code = 1;
            result.error = "DETR 微調已取消。";
            return result;
        }
        auto module = load_module(load_path, choice.device);
        const bool already_adapted = resume || train_mode == "Incremental";
        const int stem_channels = first_conv_in_channels(module);
        // 新灰階訓練保留 3 通道首層，把灰階複製成 R=G=B。只有舊的 1 通道檢查點才改首層。
        const bool legacy_gray_1ch = want_gray && already_adapted && stem_channels == 1;
        const int channels = legacy_gray_1ch ? 1 : 3;
        for (auto& s : samples) {
            if (!want_gray) continue;
            to_gray(s);
            if (!legacy_gray_1ch) gray_to_rgb(s);
        }
        adapt_loaded_module(module, channels, num_classes, !already_adapted || score_head_classes(module) != num_classes);
        move_script_module_to_device(module, choice.device);
        module.train();
        // train() 會把子模組設回 training；官方 DETR 微調要讓 BN 維持 eval，推論才用 running stats。
        freeze_batch_norm_modules(module);
        set_train_scope(module, head_only);
        {
            // D-FINE 訓練用 TorchScript 在載入後第一次前向若啟用梯度，下一輪反向會尺寸不符。
            // 先做一次無梯度前向，讓後續微調可以連續反向傳播。
            torch::NoGradGuard warmup_guard;
            auto warm = torch::zeros({1, channels, input_h, input_w}, torch::TensorOptions().dtype(torch::kFloat32).device(choice.device));
            module.forward({warm});
        }
        if (deadline.stopped()) {
            result.code = deadline.timed_out.load() ? 5 : 1;
            result.error = deadline.timed_out.load() ? timeout_message("DETR 微調", timeout_seconds) : "DETR 微調已取消。";
            return result;
        }
        std::vector<torch::Tensor> head_params, backbone_params;
        for (auto p : module.named_parameters()) {
            if (!p.value.requires_grad() || !p.value.is_floating_point()) continue;
            if (!head_only && is_backbone_param(p.name)) backbone_params.push_back(p.value);
            else head_params.push_back(p.value);
        }
        if (head_params.empty() && backbone_params.empty()) {
            result.code = 1; result.error = "DETR 沒有可訓練參數。"; return result;
        }
        std::vector<torch::optim::OptimizerParamGroup> groups;
        if (!head_params.empty()) {
            groups.emplace_back(head_params, std::make_unique<torch::optim::AdamOptions>(lr));
        }
        if (!backbone_params.empty()) {
            // 官方 RT-DETR 骨幹學習率是偵測頭的 0.1 倍，避免 12 步內把預訓練特徵打壞。
            groups.emplace_back(backbone_params, std::make_unique<torch::optim::AdamOptions>(lr * 0.1));
        }
        torch::optim::Adam optimizer(groups);
        std::string optim_out = cfgj.get_string("optimizerOut");
        if (optim_out.empty()) optim_out = path_to_utf8(utf8_to_path(output_dir) / "optim.vzdet.pt");
        if (resume && fs::exists(utf8_to_path(optim_out))) {
            std::ifstream in(utf8_to_path(optim_out), std::ios::binary);
            if (in) {
                try {
                    torch::load(optimizer, in);
                } catch (const std::exception&) {
                    // 舊檢查點只有單一參數群組時，改以目前權重重新開始優化器。
                }
            }
        }

        if (grad_check) {
            optimizer.zero_grad();
            auto input = detr_device_input(samples[0], input_w, input_h, choice.device);
            auto outs = forward_detr(module, input);
            detr_diag_forward("gradCheck", input, outs);
            if (outs.aux.empty()) {
                result.code = 1;
                result.error = "訓練用 TorchScript 沒有輔助輸出，無法把梯度傳到 enc_score_head。請重新轉檔。";
                return result;
            }
            auto loss = detr_total_loss(outs, samples[0], num_classes);
            if (gpufix_diag_enabled())
                gpufix_diag("gradCheck loss=" + std::to_string(loss.item<double>()) +
                            " resolved=" + choice.resolved);
            loss.backward();
            result.json = score_head_grad_json(module);
            result.code = 0;
            return result;
        }

        auto t0 = std::chrono::steady_clock::now();
        std::ostringstream curve;
        curve << "[";
        double last_loss = 0, last_recall = 0, last_prec = 0;
        int finished = 0;
        int start_epoch = 1;
        int target = epochs;
        for (int epoch = start_epoch; epoch <= target; ++epoch) {
            if (deadline.stopped()) break;
            auto e0 = std::chrono::steady_clock::now();
            double loss_sum = 0;
            int steps = 0;
            double recall_sum = 0;
            int recall_n = 0;
            const double warm = epoch <= 2 ? (0.25 + 0.75 * (static_cast<double>(epoch) / 2.0)) : 1.0;
            auto& groups_now = optimizer.param_groups();
            if (!groups_now.empty()) groups_now[0].options().set_lr(lr * warm);
            if (groups_now.size() > 1) groups_now[1].options().set_lr(lr * 0.1 * warm);
            for (size_t begin = 0; begin < samples.size(); begin += static_cast<size_t>(batch_size)) {
                if (deadline.stopped()) break;
                size_t end = std::min(samples.size(), begin + static_cast<size_t>(batch_size));
                optimizer.zero_grad();
                torch::Tensor batch_loss;
                for (size_t i = begin; i < end; ++i) {
                    auto input = detr_device_input(samples[i], input_w, input_h, choice.device);
                    auto outs = forward_detr(module, input);
                    if (epoch == start_epoch && i == begin)
                        detr_diag_forward("trainFirstBatch", input, outs);
                    if (outs.aux.empty()) {
                        throw std::runtime_error("訓練用 TorchScript 沒有輔助輸出，無法把梯度傳到 enc_score_head。請重新轉檔。");
                    }
                    auto loss = detr_total_loss(outs, samples[i], num_classes);
                    if (gpufix_diag_enabled() && epoch == start_epoch && i == begin)
                        gpufix_diag("trainFirstBatch loss=" + std::to_string(loss.item<double>()));
                    batch_loss = batch_loss.defined() ? batch_loss + loss : loss;
                    recall_sum += detr_train_recall(outs.logits, outs.boxes, samples[i], num_classes);
                    ++recall_n;
                }
                batch_loss = batch_loss / static_cast<double>(end - begin);
                batch_loss.backward();
                optimizer.step();
                loss_sum += batch_loss.item<double>();
                ++steps;
            }
            last_loss = steps == 0 ? 0 : loss_sum / steps;
            last_recall = recall_n == 0 ? 0.0 : recall_sum / static_cast<double>(recall_n);
            if (gpufix_diag_enabled()) {
                gpufix_diag("trainEpoch epoch=" + std::to_string(epoch) +
                            " loss=" + std::to_string(last_loss) +
                            " recall=" + std::to_string(last_recall) +
                            " resolved=" + choice.resolved);
            }
            last_prec = last_recall;
            auto e1 = std::chrono::steady_clock::now();
            double ms = std::chrono::duration<double, std::milli>(e1 - e0).count();
            if (steps == 0 && deadline.stopped()) break;
            finished = epoch;
            if (epoch > start_epoch) curve << ",";
            curve << "{\"epoch\":" << epoch << ",\"loss\":" << last_loss << ",\"recall\":" << last_recall
                  << ",\"precision\":" << last_prec << ",\"elapsedMs\":" << ms << "}";
            if (progress) {
                std::ostringstream pj;
                pj << "{\"epoch\":" << epoch << ",\"loss\":" << last_loss << "}";
                auto s = pj.str();
                progress(epoch, target, last_loss, last_recall, last_prec, s.c_str(), user);
            }
        }
        curve << "]";
        bool saved = finished > 0;
        auto t1 = std::chrono::steady_clock::now();
        double total_ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        if (saved) {
            module.eval();
            freeze_batch_norm_modules(module);
            // 檢查點一律存成 CPU 張量，之後不論 CPU 或 CUDA 都靠 load + 搬裝置還原。
            move_script_module_to_device(module, torch::kCPU);
            module.save(weights_out);
            {
                std::ofstream out(utf8_to_path(optim_out), std::ios::binary);
                if (!out) throw std::runtime_error("無法寫入 DETR 優化器狀態。");
                torch::save(optimizer, out);
            }
            std::ostringstream meta;
            meta << "{\"format\":\"vzmodel\",\"architecture\":\"" << json_escape(architecture)
                 << "\",\"numClasses\":" << num_classes
                 << ",\"inputWidth\":" << input_w << ",\"inputHeight\":" << input_h
                 << ",\"weightsFile\":\"model.vzdet.pt\",\"engine\":\"torchscript\"}";
            { std::ofstream mf(utf8_to_path(output_dir) / "model-meta.json"); mf << json_finite(meta.str()); }
            std::ostringstream resume_js;
            resume_js << "{\"format\":\"vzresume\",\"completedEpochs\":" << finished
                      << ",\"targetEpochs\":" << target
                      << ",\"architecture\":\"" << json_escape(architecture)
                      << "\",\"weightsFile\":\"model.vzdet.pt\",\"optimizerFile\":\"optim.vzdet.pt\",\"curves\":" << curve.str() << "}";
            { std::ofstream rf(utf8_to_path(output_dir) / "resume-meta.json"); rf << json_finite(resume_js.str()); }
        }
        if (deadline.timed_out.load() && finished <= 0) {
            result.code = 5;
            result.error = timeout_message("DETR 微調", timeout_seconds);
            return result;
        }
        std::ostringstream os;
        os << "{\"ok\":true,\"stopped\":" << ((deadline.stopped()) ? "true" : "false")
           << ",\"timedOut\":" << (deadline.timed_out.load() ? "true" : "false")
           << ",\"timeoutSeconds\":" << timeout_seconds
           << ",\"savedCheckpoint\":" << (saved ? "true" : "false")
           << ",\"epochsFinished\":" << finished << ",\"targetEpochs\":" << target
           << ",\"lastLoss\":" << last_loss
           << ",\"numClasses\":" << num_classes
           << ",\"inputWidth\":" << input_w << ",\"inputHeight\":" << input_h
           << ",\"totalMs\":" << total_ms
           << ",\"device\":\"" << json_escape(device_name(choice.device))
           << "\",\"resolvedDevice\":\"" << json_escape(choice.resolved)
           << "\",\"fp16\":false,\"engine\":\"torchscript\",\"fineTuneScope\":\"" << (head_only ? "head" : "full")
           << "\",\"curves\":" << curve.str() << "}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("LibTorch DETR 微調失敗：") + ex.what();
        return result;
    }
}

EngineResult infer_detr(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels) {
    EngineResult result;
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) { result.code = 1; result.error = "DETR 推理組態 JSON 無效：" + err; return result; }
    const std::string weights = cfgj.get_string("weights");
    const std::string architecture = cfgj.get_string("architecture");
    const std::string channel_mode = cfgj.get_string("channelMode", "Color");
    const int num_classes = std::clamp(cfgj.get_int("numClasses", 1), 1, 254);
    const int input_w = std::max(32, cfgj.get_int("inputWidth", 640));
    const int input_h = std::max(32, cfgj.get_int("inputHeight", 640));
    const std::string device_mode = cfgj.get_string("deviceMode", "auto");
    const int cpu_threads = cfgj.get_int("cpuThreads", 0);
    const float score_floor = static_cast<float>(cfgj.get_number("scoreFloor", 0.05));
    if (!image || width <= 0 || height <= 0 || (channels != 1 && channels != 3)) {
        result.code = 1; result.error = "DETR 推理影像尺寸或通道無效。"; return result;
    }
    if (weights.empty() || !fs::exists(utf8_to_path(weights))) {
        result.code = 1; result.error = "找不到 DETR 模型權重：" + weights; return result;
    }
    try {
        auto t0 = std::chrono::steady_clock::now();
        auto choice = resolve_device(device_mode, device_mode != "cpu", false, cpu_threads);
        if (!choice.ok) { result.code = 1; result.error = choice.error; return result; }
        auto module = load_module(weights, choice.device);
        const int model_channels = first_conv_in_channels(module);
        if (model_channels <= 0) {
            result.code = 3;
            result.error = "無法判斷 DETR 模型的輸入通道數。";
            return result;
        }
        const bool want_gray = wants_gray_channel(channel_mode) || channels == 1 || model_channels == 1;
        // 舊 1 通道檢查點維持單通道；新灰階模型保留 3 通道首層，輸入複製成 R=G=B。
        const int infer_channels = (model_channels == 1) ? 1 : 3;
        module = cached_infer_module(weights, choice.device, infer_channels);

        DetrSample s;
        s.width = width; s.height = height; s.channels = channels;
        s.image.assign(image, image + width * height * channels);
        s.ignore.assign(width * height, 0);
        if (want_gray) {
            to_gray(s);
            if (infer_channels == 3) gray_to_rgb(s);
        }
        if (s.channels != infer_channels) {
            result.code = 3;
            result.error = "DETR 推理通道與模型不符：模型是 " + std::to_string(infer_channels) +
                           " 通道，影像是 " + std::to_string(channels) + " 通道。";
            return result;
        }

        torch::NoGradGuard no_grad;
        auto input = detr_device_input(s, input_w, input_h, choice.device);
        auto outs = forward_detr(module, input);
        detr_diag_forward("infer", input, outs);
        auto logits = outs.logits.to(torch::kCPU).contiguous();
        auto boxes = outs.boxes.to(torch::kCPU).contiguous();
        if (logits.dim() != 3 || boxes.dim() != 3) {
            result.code = 3; result.error = "DETR 輸出維度不正確。"; return result;
        }
        const int queries = static_cast<int>(logits.size(1));
        const int cls = std::min(num_classes, static_cast<int>(logits.size(2)));
        auto scores = logits.sigmoid();
        auto sa = scores.accessor<float, 3>();
        auto ba = boxes.accessor<float, 3>();
        std::ostringstream box_js;
        box_js << "[";
        bool first = true;
        for (int q = 0; q < queries; ++q) {
            int best_c = 0;
            float best = sa[0][q][0];
            for (int c = 1; c < cls; ++c) {
                if (sa[0][q][c] > best) { best = sa[0][q][c]; best_c = c; }
            }
            if (!std::isfinite(best) || best < score_floor) continue;
            float cx = ba[0][q][0] * width;
            float cy = ba[0][q][1] * height;
            float bw = std::max(1.f, ba[0][q][2] * width);
            float bh = std::max(1.f, ba[0][q][3] * height);
            float x0 = std::clamp(cx - bw * 0.5f, 0.f, std::max(0.f, static_cast<float>(width) - 1.f));
            float y0 = std::clamp(cy - bh * 0.5f, 0.f, std::max(0.f, static_cast<float>(height) - 1.f));
            float x1 = std::clamp(cx + bw * 0.5f, x0 + 1.f, static_cast<float>(width));
            float y1 = std::clamp(cy + bh * 0.5f, y0 + 1.f, static_cast<float>(height));
            if (!first) box_js << ",";
            first = false;
            box_js << "{\"classId\":" << (best_c + 1) << ",\"score\":" << best
                   << ",\"x\":" << x0 << ",\"y\":" << y0
                   << ",\"w\":" << (x1 - x0) << ",\"h\":" << (y1 - y0) << "}";
        }
        box_js << "]";
        auto t1 = std::chrono::steady_clock::now();
        double ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        std::ostringstream os;
        os << "{\"ok\":true,\"elapsedMs\":" << ms
           << ",\"device\":\"" << json_escape(device_name(choice.device))
           << "\",\"architecture\":\"" << json_escape(architecture)
           << "\",\"fp16\":false,\"tensorRt\":false,\"engine\":\"torchscript\",\"boxes\":" << box_js.str()
           << ",\"note\":\"DETR 候選框以低分門檻輸出，閾值變更由呼叫端重算。CPU 使用 float32。\"}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        const std::string detail = ex.what() && ex.what()[0] ? ex.what() : "未知錯誤";
        result.error = std::string("LibTorch DETR 推理失敗：") + detail;
        return result;
    }
}

EngineResult benchmark_detr_speed(const std::string& config_json) {
    EngineResult result;
    try {
        std::string err;
        Json js = Json::parse(config_json, err);
        if (!err.empty()) { result.code = 2; result.error = "DETR 速度預估 JSON 無法解析：" + err; return result; }
        const std::string weights = js.get_string("weights");
        if (weights.empty() || !fs::exists(utf8_to_path(weights))) {
            result.code = 2;
            result.error = "DETR 速度預估需要已轉換的 TorchScript 權重。缺權重時不會假裝量測。";
            return result;
        }
        const int input_w = js.get_int("inputWidth", 640);
        const int input_h = js.get_int("inputHeight", 640);
        const int channels = js.get_int("channels", 3);
        const int warmup = std::clamp(js.get_int("warmupRuns", 1), 1, 10);
        const int runs = std::clamp(js.get_int("runs", 3), 1, 30);
        std::string raw_device = js.has("device")
            ? js.get_string("device", "auto")
            : js.get_string("deviceMode", "auto");
        const bool prefer_cuda = js.get_bool("preferCuda", raw_device != "cpu" && raw_device != "CPU");
        auto dc = resolve_device(raw_device, prefer_cuda, false, js.get_int("cpuThreads", 0));
        if (!dc.ok) { result.code = 2; result.error = dc.error; return result; }
        auto module = load_module(weights, dc.device);
        const int model_channels = first_conv_in_channels(module);
        int run_channels = channels;
        if (channels <= 1 && model_channels == 3) {
            // 新灰階模型首層仍是 3 通道，速度預估也要送 R=G=B。
            run_channels = 3;
        } else if (channels <= 1 || model_channels == 1) {
            convert_first_conv_to_gray(module);
            run_channels = 1;
        }
        freeze_batch_norm_modules(module);
        module.eval();
        torch::NoGradGuard ng;
        auto input = torch::rand({1, run_channels, input_h, input_w}).to(dc.device);
        for (int i = 0; i < warmup; ++i) forward_detr(module, input);
        std::vector<double> times;
        for (int i = 0; i < runs; ++i) {
            auto t0 = std::chrono::steady_clock::now();
            forward_detr(module, input);
            auto t1 = std::chrono::steady_clock::now();
            times.push_back(std::chrono::duration<double, std::milli>(t1 - t0).count());
        }
        std::sort(times.begin(), times.end());
        double median = times[times.size() / 2];
        std::ostringstream os;
        os << "{\"ok\":true,\"module\":\"detection\",\"architecture\":\"" << json_escape(js.get_string("architecture"))
           << "\",\"actualDevice\":\"" << json_escape(dc.resolved)
           << "\",\"medianMs\":" << median << ",\"minMs\":" << times.front()
           << ",\"fps\":" << (median > 1e-9 ? 1000.0 / median : 0.0)
           << ",\"inputWidth\":" << input_w << ",\"inputHeight\":" << input_h
           << ",\"channels\":" << channels << ",\"engine\":\"torchscript\"}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("DETR 速度預估失敗：") + ex.what();
        return result;
    }
}

namespace {

bool write_raw_file(const fs::path& path, const std::vector<uint8_t>& data) {
    std::ofstream out(path, std::ios::binary);
    if (!out) return false;
    out.write(reinterpret_cast<const char*>(data.data()), static_cast<std::streamsize>(data.size()));
    return static_cast<bool>(out);
}

std::vector<uint8_t> make_white_box_rgb(int w, int h, int x0, int y0, int bw, int bh) {
    std::vector<uint8_t> img(static_cast<size_t>(w * h * 3), 0);
    for (int y = y0; y < y0 + bh; ++y) {
        for (int x = x0; x < x0 + bw; ++x) {
            int i = (y * w + x) * 3;
            img[static_cast<size_t>(i)] = img[static_cast<size_t>(i + 1)] = img[static_cast<size_t>(i + 2)] = 255;
        }
    }
    return img;
}

double box_iou(double ax, double ay, double aw, double ah, double bx, double by, double bw, double bh) {
    const double ax2 = ax + aw, ay2 = ay + ah, bx2 = bx + bw, by2 = by + bh;
    const double ix1 = std::max(ax, bx), iy1 = std::max(ay, by);
    const double ix2 = std::min(ax2, bx2), iy2 = std::min(ay2, by2);
    const double inter = std::max(0.0, ix2 - ix1) * std::max(0.0, iy2 - iy1);
    const double uni = aw * ah + bw * bh - inter;
    return uni > 0 ? inter / uni : 0;
}

std::string env_utf8(const char* name) {
#ifdef _WIN32
    wchar_t wname[128] = {};
    MultiByteToWideChar(CP_UTF8, 0, name, -1, wname, 128);
    wchar_t buf[MAX_PATH] = {};
    DWORD n = GetEnvironmentVariableW(wname, buf, MAX_PATH);
    if (n == 0 || n >= MAX_PATH) return {};
    int m = WideCharToMultiByte(CP_UTF8, 0, buf, static_cast<int>(n), nullptr, 0, nullptr, nullptr);
    if (m <= 0) return {};
    std::string out(static_cast<size_t>(m), '\0');
    WideCharToMultiByte(CP_UTF8, 0, buf, static_cast<int>(n), &out[0], m, nullptr, nullptr);
    return out;
#else
    const char* env = std::getenv(name);
    return env ? std::string(env) : std::string();
#endif
}

std::string default_detr_models_dir() {
    const std::string env = env_utf8("VZ_DETR_MODELS_DIR");
    if (!env.empty()) return env;
    const std::string home = env_utf8("VZ_STUDIO_HOME");
    if (!home.empty()) return home + "\\models\\detr";
    return {};
}

}  // namespace

EngineResult run_detr_self_test(const std::string& work_dir_or_json) {
    EngineResult result;
    try {
        std::string work_dir = work_dir_or_json;
        std::string models_dir = default_detr_models_dir();
        std::string device_mode = "cpu";
        std::string only_arch;
        std::string only_channel;
        int timeout_seconds = 900;
        if (!work_dir_or_json.empty() && work_dir_or_json.front() == '{') {
            std::string perr;
            Json js = Json::parse(work_dir_or_json, perr);
            if (!perr.empty()) { result.code = 1; result.error = "DETR 自我測試 JSON 無效：" + perr; return result; }
            work_dir = js.get_string("workDir");
            if (js.has("modelsDir")) models_dir = js.get_string("modelsDir");
            device_mode = js.get_string("device", "cpu");
            timeout_seconds = std::max(1, js.get_int("timeoutSeconds", 900));
            only_arch = js.get_string("onlyArchitecture");
            only_channel = js.get_string("onlyChannelMode");
        }
        DetrDeadline deadline;
        start_deadline(deadline, timeout_seconds, nullptr);
        volatile int self_stop = 0;
        deadline.user_stop = &self_stop;
        std::atomic<int> watchdog_stop{0};
        std::thread watchdog;
        if (timeout_seconds > 0) {
            watchdog = std::thread([&]() {
                const auto end = std::chrono::steady_clock::now() + std::chrono::seconds(timeout_seconds);
                while (!watchdog_stop.load()) {
                    if (std::chrono::steady_clock::now() >= end) {
                        deadline.timed_out.store(1);
                        self_stop = 1;
                        break;
                    }
                    std::this_thread::sleep_for(std::chrono::milliseconds(50));
                }
            });
        }
        struct WatchdogJoin {
            std::atomic<int>* stop;
            std::thread* th;
            ~WatchdogJoin() {
                if (stop) stop->store(1);
                if (th && th->joinable()) th->join();
            }
        } join_guard{&watchdog_stop, &watchdog};
        if (work_dir.empty()) { result.code = 1; result.error = "DETR 自我測試工作目錄不可為空。"; return result; }
        if (models_dir.empty()) {
            result.code = 1;
            result.error = "DETR 自我測試需要 modelsDir 或環境變數 VZ_DETR_MODELS_DIR。";
            return result;
        }
        fs::create_directories(utf8_to_path(work_dir));

        const int W = 640, H = 640;
        struct Case { const char* arch; const char* channel_mode; int channels; int x0; int y0; int bw; int bh; };
        const Case cases[] = {
            {"RtDetrR18", "Color", 3, 220, 180, 160, 140},
            {"RtDetrR18", "Gray", 1, 220, 180, 160, 140},
            {"DFineN", "Color", 3, 200, 210, 150, 130},
            {"DFineN", "Gray", 1, 200, 210, 150, 130},
        };
        std::ostringstream report;
        report << "{\"ok\":true,\"cases\":[";
        bool first_case = true;

        for (const auto& cs : cases) {
            if (!only_arch.empty() && only_arch != cs.arch) continue;
            if (!only_channel.empty() && only_channel != cs.channel_mode) continue;
            if (deadline.stopped()) {
                result.code = 5;
                result.error = timeout_message("DETR 自我測試", timeout_seconds);
                return result;
            }
            if (gpufix_diag_enabled())
                gpufix_diag(std::string("selfTest case=") + cs.arch + "_" + cs.channel_mode +
                            " device=" + device_mode);
            const std::string train_pt = path_to_utf8(utf8_to_path(models_dir) / (std::string(cs.arch) + ".train.torchscript.pt"));
            if (!fs::exists(utf8_to_path(train_pt))) {
                result.code = 1;
                result.error = std::string("找不到 ") + cs.arch + " 訓練用 TorchScript：" + train_pt;
                return result;
            }
            auto img = make_white_box_rgb(W, H, cs.x0, cs.y0, cs.bw, cs.bh);
            auto img2 = make_white_box_rgb(W, H, cs.x0 + 12, cs.y0 + 8, cs.bw, cs.bh);
            const std::string tag = std::string(cs.arch) + "_" + cs.channel_mode;
            auto p1 = utf8_to_path(work_dir) / (tag + "_a.rgb");
            auto p2 = utf8_to_path(work_dir) / (tag + "_b.rgb");
            if (!write_raw_file(p1, img) || !write_raw_file(p2, img2)) {
                result.code = 1; result.error = "無法寫入 DETR 合成影像。"; return result;
            }
            std::ostringstream samples;
            samples << "{\"samples\":["
                    << "{\"width\":640,\"height\":640,\"channels\":3,\"imagePath\":\"" << json_escape(path_to_utf8(p1))
                    << "\",\"boxes\":[{\"classId\":1,\"x\":" << cs.x0 << ",\"y\":" << cs.y0 << ",\"w\":" << cs.bw << ",\"h\":" << cs.bh << "}]},"
                    << "{\"width\":640,\"height\":640,\"channels\":3,\"imagePath\":\"" << json_escape(path_to_utf8(p2))
                    << "\",\"boxes\":[{\"classId\":1,\"x\":" << (cs.x0 + 12) << ",\"y\":" << (cs.y0 + 8) << ",\"w\":" << cs.bw << ",\"h\":" << cs.bh << "}]}]}";

            auto case_dir = path_to_utf8(utf8_to_path(work_dir) / tag);
            fs::create_directories(utf8_to_path(case_dir));
            std::ostringstream gcfg;
            gcfg << "{\"architecture\":\"" << cs.arch << "\",\"channelMode\":\"" << cs.channel_mode << "\",\"epochs\":1,\"batchSize\":1,"
                 << "\"inputWidth\":640,\"inputHeight\":640,\"numClasses\":1,\"seed\":20261229,\"deviceMode\":\"" << json_escape(device_mode)
                 << "\",\"fineTuneScope\":\"full\",\"gradCheck\":true,\"timeoutSeconds\":" << timeout_seconds
                 << ",\"detrWeights\":\"" << json_escape(train_pt) << "\"}";
            auto graded = train_detr(gcfg.str(), samples.str(), case_dir, &self_stop, nullptr, nullptr);
            if (graded.code != 0) return graded;
            Json gj = Json::parse(graded.json, result.error);
            if (!result.error.empty() || !gj.get_bool("allNonzero", false)) {
                result.code = 4;
                result.error = tag + " 梯度檢查失敗：enc_score_head 或 decoder 分類頭梯度為零。";
                return result;
            }

            auto weights = path_to_utf8(utf8_to_path(case_dir) / "model.vzdet.pt");
            auto optim = path_to_utf8(utf8_to_path(case_dir) / "optim.vzdet.pt");
            std::ostringstream tcfg;
            tcfg << "{\"architecture\":\"" << cs.arch << "\",\"channelMode\":\"" << cs.channel_mode << "\",\"epochs\":20,\"batchSize\":4,"
                 << "\"inputWidth\":640,\"inputHeight\":640,\"numClasses\":1,\"seed\":20261229,\"deviceMode\":\"" << json_escape(device_mode)
                 << "\",\"fineTuneScope\":\"full\",\"learningRate\":0.0001,\"timeoutSeconds\":" << timeout_seconds
                 << ",\"detrWeights\":\"" << json_escape(train_pt)
                 << "\",\"weightsOut\":\"" << json_escape(weights) << "\",\"optimizerOut\":\"" << json_escape(optim) << "\"}";
            auto trained = train_detr(tcfg.str(), samples.str(), case_dir, &self_stop, nullptr, nullptr);
            if (trained.code != 0) return trained;
            Json tj = Json::parse(trained.json, result.error);
            if (!result.error.empty() || !tj.has("curves") || tj.get("curves").a.empty()) {
                result.code = 4; result.error = tag + " 訓練結果缺少曲線。"; return result;
            }
            const double first_loss = tj.get("curves").a.front().get_number("loss", 1e9);
            const double last_loss = tj.get_number("lastLoss", 1e9);
            if (!(last_loss < first_loss)) {
                result.code = 4;
                result.error = tag + " 產品訓練路徑在合成資料上 loss 沒有下降。";
                return result;
            }

            std::ostringstream icfg;
            icfg << "{\"weights\":\"" << json_escape(weights) << "\",\"architecture\":\"" << cs.arch
                 << "\",\"channelMode\":\"" << cs.channel_mode << "\",\"numClasses\":1,\"inputWidth\":640,\"inputHeight\":640,"
                 << "\"deviceMode\":\"" << json_escape(device_mode) << "\",\"scoreFloor\":0.05}";
            // 灰階檢查點故意送 3 通道影像，確認會自動轉灰階而不是回傳碼 3 且沒有訊息。
            auto inferred = infer_detr(icfg.str(), img.data(), W, H, 3);
            if (inferred.code != 0) return inferred;
            Json ij = Json::parse(inferred.json, result.error);
            double best_iou = 0;
            if (ij.has("boxes")) {
                for (const auto& b : ij.get("boxes").a) {
                    best_iou = std::max(best_iou, box_iou(cs.x0, cs.y0, cs.bw, cs.bh,
                                                          b.get_number("x"), b.get_number("y"), b.get_number("w"), b.get_number("h")));
                }
            }
            if (gpufix_diag_enabled()) {
                gpufix_diag(tag + " firstLoss=" + std::to_string(first_loss) +
                            " lastLoss=" + std::to_string(last_loss) +
                            " bestIoU=" + std::to_string(best_iou) +
                            " inferJson=" + inferred.json);
            }
            if (best_iou < 0.3) {
                result.code = 4;
                result.error = tag + " 合成資料訓練後找不到框。bestIoU=" + std::to_string(best_iou) +
                               "，門檻 0.3。";
                return result;
            }

            auto module = load_module(weights, torch::kCPU);
            const int stem_channels = first_conv_in_channels(module);
            if (cs.channels == 1 && stem_channels == 1) convert_first_conv_to_gray(module);
            module.eval();
            freeze_batch_norm_modules(module);
            auto before = snapshot_running_mean(module);
            torch::NoGradGuard ng;
            const int bn_channels = (stem_channels == 1) ? 1 : 3;
            auto one = torch::zeros({1, bn_channels, 640, 640});
            auto two = torch::zeros({2, bn_channels, 640, 640});
            auto sample = torch::from_blob(img.data(), {H, W, 3}, torch::kUInt8).clone()
                              .permute({2, 0, 1}).to(torch::kFloat32).div(255.0).contiguous();
            if (cs.channels == 1) {
                auto gray = sample.mean(0, true);
                sample = (bn_channels == 1) ? gray : gray.repeat({3, 1, 1});
            }
            one[0].copy_(sample);
            two[0].copy_(sample);
            two[1].copy_(sample);
            auto o1 = parse_outputs(module.forward({one}));
            auto o2 = parse_outputs(module.forward({two}));
            const double logit_diff = (o1.logits - o2.logits.narrow(0, 0, 1)).abs().max().item<double>();
            const bool rm_ok = running_mean_unchanged(before, module);
            if (!(logit_diff < 1e-3) || !rm_ok) {
                result.code = 4;
                result.error = tag + " 訓練後檢查點的 BatchNorm 仍在用當批統計。logitDiff=" +
                               std::to_string(logit_diff);
                return result;
            }

            if (!first_case) report << ",";
            first_case = false;
            report << "{\"architecture\":\"" << cs.arch << "\",\"channelMode\":\"" << cs.channel_mode
                   << "\",\"gradOk\":true,\"firstLoss\":" << first_loss
                   << ",\"lastLoss\":" << last_loss << ",\"bestIoU\":" << best_iou
                   << ",\"logitDiff\":" << logit_diff << ",\"runningMeanUnchanged\":true}";
        }
        if (first_case) {
            result.code = 1;
            result.error = "DETR 自我測試沒有符合 onlyArchitecture／onlyChannelMode 的案例。";
            return result;
        }
        report << "],\"timeoutSeconds\":" << timeout_seconds << "}";
        result.json = report.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        const std::string detail = ex.what() && ex.what()[0] ? ex.what() : "未知錯誤";
        result.error = std::string("DETR 自我測試失敗：") + detail;
        return result;
    }
}

EngineResult run_jit_device_graph_self_test_engine(const std::string& json) {
    EngineResult result;
    try {
        result.json = run_jit_device_graph_self_test(json);
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("TorchScript 圖裝置自我測試失敗：") + ex.what();
        return result;
    }
}

}  // namespace vz
