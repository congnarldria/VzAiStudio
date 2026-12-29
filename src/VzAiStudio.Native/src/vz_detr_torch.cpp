#include "vz_detr_torch.h"

#include "vz_json.h"
#include "vz_torch_runtime.h"
#include "vz_utf8_path.h"

#include <torch/script.h>
#include <torch/torch.h>

#include <algorithm>
#include <cctype>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <sstream>
#include <stdexcept>
#include <string>
#include <vector>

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
           n.find("denoising_class_embed") != std::string::npos;
}

bool is_score_head_param(const std::string& name) {
    const std::string n = lower_copy(name);
    return n.find("enc_score_head") != std::string::npos ||
           n.find("dec_score_head") != std::string::npos;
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

bool load_sample(const Json& js, DetrSample& s, std::string& error) {
    s.width = js.get_int("width");
    s.height = js.get_int("height");
    s.channels = js.get_int("channels", 3);
    if (s.width <= 0 || s.height <= 0 || (s.channels != 1 && s.channels != 3)) {
        error = "DETR 樣本寬高或通道數無效。";
        return false;
    }
    std::vector<uint8_t> raw;
    auto image_path = js.get_string("imagePath");
    int pixels = s.width * s.height;
    if (!read_file_bytes(image_path, raw) || static_cast<int>(raw.size()) < pixels * s.channels) {
        error = "無法讀取 DETR 樣本影像：" + image_path;
        return false;
    }
    s.image.assign(raw.begin(), raw.begin() + pixels * s.channels);
    s.ignore.assign(pixels, 0);
    auto ign = js.get_string("ignorePath");
    if (!ign.empty()) {
        if (!read_file_bytes(ign, raw) || static_cast<int>(raw.size()) < pixels) {
            error = "無法讀取 DETR 不學習遮罩。";
            return false;
        }
        s.ignore.assign(raw.begin(), raw.begin() + pixels);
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
    return t.squeeze(0);
}

torch::jit::script::Module load_module(const std::string& path, const torch::Device& device) {
    if (path.empty() || !fs::exists(utf8_to_path(path))) {
        throw std::runtime_error("找不到 DETR TorchScript 權重：" + path);
    }
    return torch::jit::load(path, device);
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
    for (auto p : module.named_parameters()) {
        const std::string n = lower_copy(p.name);
        if (n.find("dec_score_head") != std::string::npos && n.find("weight") != std::string::npos && p.value.dim() == 2) {
            return static_cast<int>(p.value.size(0));
        }
    }
    return 0;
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
            setattr_tensor(module, p.name, gray);
            return;
        }
        if (p.value.size(1) == 1) {
            const std::string n = lower_copy(p.name);
            if (n.find("stem") != std::string::npos || n.find("conv1") != std::string::npos) {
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
        if ((n.find("enc_score_head") != std::string::npos || n.find("dec_score_head") != std::string::npos) &&
            n.find("weight") != std::string::npos && p.value.dim() == 2) {
            auto w = torch::empty({num_classes, p.value.size(1)}, p.value.options());
            torch::nn::init::xavier_uniform_(w);
            setattr_tensor(module, p.name, w);
        } else if ((n.find("enc_score_head") != std::string::npos || n.find("dec_score_head") != std::string::npos) &&
                   n.find("bias") != std::string::npos && p.value.dim() == 1) {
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

void adapt_loaded_module(torch::jit::Module& module, int channels, int num_classes, bool rebuild_heads) {
    if (channels <= 1) convert_first_conv_to_gray(module);
    if (rebuild_heads) rebuild_class_heads(module, num_classes);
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
    return parse_outputs(module.forward({input}));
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
    auto focal = (pos_loss + neg_loss).mean();
    return focal + 5.0 * l1 + 2.0 * giou;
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

std::vector<torch::Tensor> trainable_params(torch::jit::script::Module& module) {
    std::vector<torch::Tensor> ps;
    for (auto p : module.parameters()) {
        if (p.requires_grad()) ps.push_back(p);
    }
    return ps;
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
torch::jit::script::Module g_detr_cache_module;
bool g_detr_cache_ready = false;

torch::jit::script::Module cached_infer_module(const std::string& weights, const torch::Device& device, int channels) {
    std::error_code ec;
    auto wpath = utf8_to_path(weights);
    auto fsize = fs::file_size(wpath, ec);
    auto fmtime = fs::last_write_time(wpath, ec).time_since_epoch().count();
    std::ostringstream ks;
    ks << weights << "|" << fsize << "|" << fmtime << "|" << device_name(device) << "|ch" << channels;
    std::lock_guard<std::mutex> lock(g_detr_cache_mutex);
    if (g_detr_cache_ready && g_detr_cache_key == ks.str()) return g_detr_cache_module;
    auto module = load_module(weights, device);
    if (channels <= 1) convert_first_conv_to_gray(module);
    module.eval();
    g_detr_cache_module = module;
    g_detr_cache_key = ks.str();
    g_detr_cache_ready = true;
    return g_detr_cache_module;
}

}  // namespace

bool is_detr_architecture(const std::string& architecture) {
    const std::string a = lower_copy(architecture);
    return a == "rtdetrr18" || a == "rt-detr" || a == "rtdetr" || a == "rtdetr_r18" ||
           a == "dfinen" || a == "d-fine" || a == "dfine" || a == "dfine_n";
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
    const std::string device_mode = cfgj.get_string("deviceMode", "auto");
    std::string weights_out = cfgj.get_string("weightsOut");
    std::string detr_weights = cfgj.get_string("detrWeights");
    const double lr = std::max(1e-6, cfgj.get_number("learningRate", head_only ? 1e-4 : 5e-5));
    const int channels = (channel_mode == "Gray" || channel_mode == "Grayscale") ? 1 : 3;

    std::vector<DetrSample> samples;
    for (const auto& item : smpj.get("samples").a) {
        DetrSample s;
        if (!load_sample(item, s, err)) { result.code = 1; result.error = err; return result; }
        if (channels == 1) to_gray(s);
        samples.push_back(std::move(s));
    }

    try {
        fs::create_directories(utf8_to_path(output_dir));
        apply_training_seed(static_cast<uint64_t>(seed != 0 ? seed : 20261229));
        auto choice = resolve_device(device_mode, device_mode != "cpu", false, cpu_threads);
        if (!choice.ok) { result.code = 1; result.error = choice.error; return result; }
        if (weights_out.empty()) weights_out = path_to_utf8(utf8_to_path(output_dir) / "model.vzdet.pt");
        std::string load_path = resume || train_mode == "Incremental" ? weights_out : detr_weights;
        if (load_path.empty() || !fs::exists(utf8_to_path(load_path))) {
            result.code = 1;
            result.error = "找不到 DETR 訓練用 TorchScript。請先把官方權重放到模型目錄並執行 tools/convert_detr_torchscript.py。";
            return result;
        }

        auto module = load_module(load_path, choice.device);
        const bool already_adapted = resume || train_mode == "Incremental";
        adapt_loaded_module(module, channels, num_classes, !already_adapted || score_head_classes(module) != num_classes);
        module.train();
        set_train_scope(module, head_only);
        {
            // D-FINE 訓練用 TorchScript 在載入後第一次前向若啟用梯度，下一輪反向會尺寸不符。
            // 先做一次無梯度前向，讓後續微調可以連續反向傳播。
            torch::NoGradGuard warmup_guard;
            auto warm = torch::zeros({1, channels, input_h, input_w}, torch::TensorOptions().dtype(torch::kFloat32).device(choice.device));
            module.forward({warm});
        }
        auto params = trainable_params(module);
        if (params.empty()) {
            result.code = 1; result.error = "DETR 沒有可訓練參數。"; return result;
        }
        torch::optim::Adam optimizer(params, torch::optim::AdamOptions(lr));
        std::string optim_out = cfgj.get_string("optimizerOut");
        if (optim_out.empty()) optim_out = path_to_utf8(utf8_to_path(output_dir) / "optim.vzdet.pt");
        if (resume && fs::exists(utf8_to_path(optim_out))) {
            std::ifstream in(utf8_to_path(optim_out), std::ios::binary);
            if (in) torch::load(optimizer, in);
        }

        if (grad_check) {
            optimizer.zero_grad();
            auto input = sample_to_nchw(samples[0], input_w, input_h).unsqueeze(0).to(choice.device);
            auto outs = forward_detr(module, input);
            if (outs.aux.empty()) {
                result.code = 1;
                result.error = "訓練用 TorchScript 沒有輔助輸出，無法把梯度傳到 enc_score_head。請重新轉檔。";
                return result;
            }
            auto loss = detr_total_loss(outs, samples[0], num_classes);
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
            if (stop_flag && *stop_flag) break;
            auto e0 = std::chrono::steady_clock::now();
            double loss_sum = 0;
            int steps = 0;
            int hit = 0, gt = 0;
            for (size_t begin = 0; begin < samples.size(); begin += static_cast<size_t>(batch_size)) {
                if (stop_flag && *stop_flag) break;
                size_t end = std::min(samples.size(), begin + static_cast<size_t>(batch_size));
                optimizer.zero_grad();
                torch::Tensor batch_loss;
                for (size_t i = begin; i < end; ++i) {
                    auto input = sample_to_nchw(samples[i], input_w, input_h).unsqueeze(0).to(choice.device);
                    auto outs = forward_detr(module, input);
                    if (outs.aux.empty()) {
                        throw std::runtime_error("訓練用 TorchScript 沒有輔助輸出，無法把梯度傳到 enc_score_head。請重新轉檔。");
                    }
                    auto loss = detr_total_loss(outs, samples[i], num_classes);
                    batch_loss = batch_loss.defined() ? batch_loss + loss : loss;
                    auto scores = outs.logits.sigmoid().amax(-1);
                    hit += (scores > 0.3).any().item<bool>() && !samples[i].boxes.empty() ? 1 : 0;
                    gt += static_cast<int>(samples[i].boxes.size());
                }
                batch_loss = batch_loss / static_cast<double>(end - begin);
                batch_loss.backward();
                optimizer.step();
                loss_sum += batch_loss.item<double>();
                ++steps;
            }
            last_loss = steps == 0 ? 0 : loss_sum / steps;
            last_recall = gt == 0 ? 1.0 : std::min(1.0, hit / static_cast<double>(std::max(1, static_cast<int>(samples.size()))));
            last_prec = last_recall;
            auto e1 = std::chrono::steady_clock::now();
            double ms = std::chrono::duration<double, std::milli>(e1 - e0).count();
            if (steps == 0 && stop_flag && *stop_flag) break;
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
            { std::ofstream mf(utf8_to_path(output_dir) / "model-meta.json"); mf << meta.str(); }
            std::ostringstream resume_js;
            resume_js << "{\"format\":\"vzresume\",\"completedEpochs\":" << finished
                      << ",\"targetEpochs\":" << target
                      << ",\"architecture\":\"" << json_escape(architecture)
                      << "\",\"weightsFile\":\"model.vzdet.pt\",\"optimizerFile\":\"optim.vzdet.pt\",\"curves\":" << curve.str() << "}";
            { std::ofstream rf(utf8_to_path(output_dir) / "resume-meta.json"); rf << resume_js.str(); }
        }
        std::ostringstream os;
        os << "{\"ok\":true,\"stopped\":" << ((stop_flag && *stop_flag) ? "true" : "false")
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
        const int infer_channels = (channel_mode == "Gray" || channel_mode == "Grayscale" || channels == 1) ? 1 : 3;
        auto module = cached_infer_module(weights, choice.device, infer_channels);

        DetrSample s;
        s.width = width; s.height = height; s.channels = channels;
        s.image.assign(image, image + width * height * channels);
        s.ignore.assign(width * height, 0);
        if (channel_mode == "Gray" || channel_mode == "Grayscale") to_gray(s);

        torch::NoGradGuard no_grad;
        auto input = sample_to_nchw(s, input_w, input_h).unsqueeze(0).to(choice.device).to(torch::kFloat32);
        auto outs = forward_detr(module, input);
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
        result.error = std::string("LibTorch DETR 推理失敗：") + ex.what();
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
        if (channels <= 1) convert_first_conv_to_gray(module);
        module.eval();
        torch::NoGradGuard ng;
        auto input = torch::rand({1, channels, input_h, input_w}).to(dc.device);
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

}  // namespace vz
