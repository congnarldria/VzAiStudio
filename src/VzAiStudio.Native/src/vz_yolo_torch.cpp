#include "vz_yolo_torch.h"

#include "vz_json.h"
#include "vz_torch_runtime.h"
#include "vz_utf8_path.h"

#include <torch/script.h>
#include <torch/torch.h>

#ifndef VZ_LIBTORCH_HAS_CUDA
#define VZ_LIBTORCH_HAS_CUDA 0
#endif

#include <algorithm>
#include <cctype>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdlib>
#include <filesystem>
#include <fstream>
#include <map>
#include <numeric>
#include <queue>
#include <random>
#include <sstream>
#include <stdexcept>
#include <string>
#include <vector>

namespace vz {
namespace fs = std::filesystem;

namespace {

constexpr int kRegMax = 16;
constexpr int kNm = 32;
constexpr int kImgsz = 640;
constexpr float kPad = 114.f / 255.f;
constexpr double kClsBias = -4.5;

struct LetterboxInfo {
    float scale = 1.f;
    int pad_x = 0;
    int pad_y = 0;
    int new_w = 0;
    int new_h = 0;
};

struct YoloBox {
    int class_id = 1;
    float x = 0, y = 0, w = 0, h = 0;
    std::vector<uint8_t> mask;
};

struct YoloSample {
    int width = 0, height = 0, channels = 3;
    std::vector<uint8_t> image;
    std::vector<uint8_t> ignore;
    std::vector<YoloBox> boxes;
};

struct Pred {
    int class_id = 1;
    float score = 0;
    float x1 = 0, y1 = 0, x2 = 0, y2 = 0;
    std::vector<uint8_t> mask;
    int mask_w = 0, mask_h = 0;
};

struct RawOut {
    torch::Tensor boxes;
    torch::Tensor scores;
    torch::Tensor coeff;
    torch::Tensor proto;
    bool has_mask = false;
};

std::string default_yolo_dir();
int cls_head_classes(torch::jit::Module& module);
void convert_first_conv_to_gray(torch::jit::Module& module);
void rebuild_class_heads(torch::jit::Module& module, int num_classes);

std::string lower_copy(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}

std::string compact_arch(std::string s) {
    std::string o;
    for (unsigned char ch : s) {
        if (ch == '-' || ch == '_' || ch == ' ') continue;
        o.push_back(static_cast<char>(std::tolower(ch)));
    }
    return o;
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
    if (parts.empty()) throw std::runtime_error("YOLO 參數名稱是空的。");
    torch::jit::Module cur = root;
    for (size_t i = 0; i + 1 < parts.size(); ++i) {
        cur = cur.attr(parts[i]).toModule();
    }
    cur.setattr(parts.back(), value);
}

torch::jit::script::Module load_module(const std::string& path, const torch::Device& device) {
    if (path.empty() || !fs::exists(utf8_to_path(path))) {
        throw std::runtime_error("找不到 YOLO TorchScript 權重：" + path);
    }
    std::ifstream in(utf8_to_path(path), std::ios::binary);
    if (!in) throw std::runtime_error("無法開啟 YOLO TorchScript 權重：" + path);
    return torch::jit::load(in, device);
}

void save_module(torch::jit::script::Module& module, const std::string& path) {
    std::ofstream out(utf8_to_path(path), std::ios::binary);
    if (!out) throw std::runtime_error("無法寫入 YOLO 權重：" + path);
    module.save(out);
}

int first_conv_in_channels(torch::jit::Module& module) {
    for (auto p : module.named_parameters()) {
        if (p.value.dim() == 4) return static_cast<int>(p.value.size(1));
    }
    return 3;
}

std::string resolve_infer_torchscript(const std::string& architecture, const std::string& hint_path) {
    if (!architecture.empty()) {
        auto p = utf8_to_path(default_yolo_dir()) / (architecture + ".infer.torchscript.pt");
        if (fs::exists(p)) return path_to_utf8(p);
    }
    if (!hint_path.empty()) {
        std::string swapped = hint_path;
        auto pos = swapped.find(".train.torchscript.");
        if (pos != std::string::npos) {
            swapped.replace(pos, 18, ".infer.torchscript.");
            if (fs::exists(utf8_to_path(swapped))) return swapped;
        }
        if (hint_path.find(".infer.torchscript.") != std::string::npos && fs::exists(utf8_to_path(hint_path))) {
            return hint_path;
        }
        auto sibling = utf8_to_path(hint_path).parent_path() / (architecture + ".infer.torchscript.pt");
        if (!architecture.empty() && fs::exists(sibling)) return path_to_utf8(sibling);
    }
    return {};
}

void copy_module_state(torch::jit::Module& dst, torch::jit::Module& src) {
    std::map<std::string, torch::Tensor> params;
    std::map<std::string, torch::Tensor> buffers;
    for (auto p : src.named_parameters()) params[p.name] = p.value;
    for (auto b : src.named_buffers()) buffers[b.name] = b.value;
    int copied = 0;
    for (auto p : dst.named_parameters()) {
        auto it = params.find(p.name);
        if (it == params.end()) {
            throw std::runtime_error("推論用 YOLO 圖缺少參數：" + p.name);
        }
        if (it->second.sizes() != p.value.sizes()) {
            throw std::runtime_error("YOLO 參數形狀不符，無法載回推論圖：" + p.name);
        }
        setattr_tensor(dst, p.name, it->second.detach().to(p.value.device()).to(p.value.scalar_type()).contiguous().clone());
        ++copied;
    }
    for (auto b : dst.named_buffers()) {
        auto it = buffers.find(b.name);
        if (it == buffers.end()) continue;
        if (it->second.sizes() != b.value.sizes()) {
            throw std::runtime_error("YOLO buffer 形狀不符，無法載回推論圖：" + b.name);
        }
        setattr_tensor(dst, b.name, it->second.detach().to(b.value.device()).to(b.value.scalar_type()).contiguous().clone());
        ++copied;
    }
    if (copied <= 0) throw std::runtime_error("沒有可複製的 YOLO 權重。");
}

void adapt_module_layout(torch::jit::Module& module, int channels, int num_classes) {
    if (channels <= 1) convert_first_conv_to_gray(module);
    if (num_classes > 0 && cls_head_classes(module) != num_classes) rebuild_class_heads(module, num_classes);
}

/// 訓練用 TorchScript 在 train 模式描跡，BatchNorm 的 training 旗標會被寫死。
/// 推論必須改載 eval 模式描跡的 infer 產物，再把訓練後的參數與 running_mean 複製過去。
torch::jit::script::Module load_infer_graph_with_weights(
    const std::string& weights,
    const std::string& architecture,
    const torch::Device& device) {
    auto ckpt = load_module(weights, device);
    const int channels = first_conv_in_channels(ckpt);
    const int classes = cls_head_classes(ckpt);
    const std::string infer_path = resolve_infer_torchscript(architecture, weights);
    if (infer_path.empty()) {
        throw std::runtime_error(
            "找不到 YOLO 推論用 TorchScript。請先執行 tools/convert_yolo_torchscript.py，"
            "否則訓練用描跡在 eval() 後仍會用當批統計並改寫 running_mean。");
    }
    auto infer = load_module(infer_path, device);
    adapt_module_layout(infer, channels, classes);
    copy_module_state(infer, ckpt);
    infer.eval();
    return infer;
}

std::vector<std::pair<std::string, torch::Tensor>> snapshot_running_mean(torch::jit::Module& module) {
    std::vector<std::pair<std::string, torch::Tensor>> out;
    for (auto b : module.named_buffers()) {
        if (b.name.size() >= 12 && b.name.compare(b.name.size() - 12, 12, "running_mean") == 0) {
            out.emplace_back(b.name, b.value.detach().cpu().contiguous().clone());
        }
    }
    return out;
}

double max_running_mean_delta(
    const std::vector<std::pair<std::string, torch::Tensor>>& before,
    torch::jit::Module& module) {
    auto after = snapshot_running_mean(module);
    if (before.size() != after.size() || before.empty()) {
        throw std::runtime_error("YOLO running_mean 數量不符，無法檢查推論是否改寫統計。");
    }
    double worst = 0;
    for (size_t i = 0; i < before.size(); ++i) {
        worst = std::max(worst, (before[i].second - after[i].second).abs().max().item<double>());
    }
    return worst;
}

bool is_cls_last_weight(const std::string& name, const torch::Tensor& t) {
    const std::string n = lower_copy(name);
    return t.dim() == 4 && t.size(2) == 1 && t.size(3) == 1 &&
           n.find(".cv3.") != std::string::npos && n.size() >= 8 &&
           n.compare(n.size() - 8, 8, "2.weight") == 0;
}

bool is_cls_last_bias(const std::string& name, const torch::Tensor& t) {
    const std::string n = lower_copy(name);
    return t.dim() == 1 && n.find(".cv3.") != std::string::npos && n.size() >= 6 &&
           n.compare(n.size() - 6, 6, "2.bias") == 0;
}

int cls_head_classes(torch::jit::Module& module) {
    for (auto p : module.named_parameters()) {
        if (is_cls_last_weight(p.name, p.value)) return static_cast<int>(p.value.size(0));
    }
    return 0;
}

void convert_first_conv_to_gray(torch::jit::Module& module) {
    for (auto p : module.named_parameters()) {
        if (p.value.dim() != 4) continue;
        if (p.value.size(1) == 3) {
            auto gray = p.value.detach().mean(1, true).contiguous();
            gray.set_requires_grad(p.value.requires_grad());
            setattr_tensor(module, p.name, gray);
            return;
        }
        if (p.value.size(1) == 1) return;
    }
    throw std::runtime_error("找不到可改成灰階的第一層 3 通道卷積。");
}

void rebuild_class_heads(torch::jit::Module& module, int num_classes) {
    const int current = cls_head_classes(module);
    if (current == num_classes) return;
    if (current <= 0) throw std::runtime_error("找不到 YOLO 分類頭，無法依節點類別數重建。");
    if (num_classes < 1) throw std::runtime_error("YOLO 類別數無效。");

    std::vector<std::pair<std::string, torch::Tensor>> pending;
    for (auto p : module.named_parameters()) {
        if (is_cls_last_weight(p.name, p.value) && p.value.size(0) == current) {
            auto w = torch::empty({num_classes, p.value.size(1), 1, 1}, p.value.options());
            torch::nn::init::kaiming_uniform_(w, std::sqrt(5.0));
            w.set_requires_grad(true);
            pending.emplace_back(p.name, w);
        } else if (is_cls_last_bias(p.name, p.value) && p.value.size(0) == current) {
            auto b = torch::full({num_classes}, kClsBias, p.value.options());
            b.set_requires_grad(true);
            pending.emplace_back(p.name, b);
        }
    }
    for (auto& kv : pending) setattr_tensor(module, kv.first, kv.second);
    if (cls_head_classes(module) != num_classes) {
        throw std::runtime_error("重建 YOLO 分類頭後類別數仍不符。");
    }
}

void enable_grads(torch::jit::script::Module& module) {
    for (auto p : module.parameters()) {
        if (p.is_floating_point()) p.set_requires_grad(true);
    }
}

std::vector<torch::Tensor> trainable_params(torch::jit::script::Module& module) {
    std::vector<torch::Tensor> ps;
    for (auto p : module.parameters()) {
        if (p.requires_grad()) ps.push_back(p);
    }
    return ps;
}

void to_gray(YoloSample& s) {
    if (s.channels == 1) return;
    std::vector<uint8_t> g(static_cast<size_t>(s.width * s.height));
    for (int i = 0; i < s.width * s.height; ++i) {
        int r = s.image[i * 3], gv = s.image[i * 3 + 1], b = s.image[i * 3 + 2];
        g[i] = static_cast<uint8_t>((r * 77 + gv * 150 + b * 29) >> 8);
    }
    s.image.swap(g);
    s.channels = 1;
}

bool read_image_bytes(const std::string& path, int pixels, int channels, std::vector<uint8_t>& dest, std::string& error) {
    std::vector<uint8_t> raw;
    if (!read_file_bytes(path, raw) || static_cast<int>(raw.size()) < pixels * channels) {
        error = "無法讀取 YOLO 樣本影像：" + path;
        return false;
    }
    dest.assign(raw.begin(), raw.begin() + pixels * channels);
    return true;
}

bool load_detect_sample(const Json& js, YoloSample& s, std::string& error) {
    s.width = js.get_int("width");
    s.height = js.get_int("height");
    s.channels = js.get_int("channels", 3);
    if (s.width <= 0 || s.height <= 0 || (s.channels != 1 && s.channels != 3)) {
        error = "YOLO 樣本寬高或通道數無效。";
        return false;
    }
    const int pixels = s.width * s.height;
    if (!read_image_bytes(js.get_string("imagePath"), pixels, s.channels, s.image, error)) return false;
    s.ignore.assign(pixels, 0);
    auto ign = js.get_string("ignorePath");
    if (!ign.empty()) {
        std::vector<uint8_t> raw;
        if (!read_file_bytes(ign, raw) || static_cast<int>(raw.size()) < pixels) {
            error = "無法讀取 YOLO 不學習遮罩。";
            return false;
        }
        s.ignore.assign(raw.begin(), raw.begin() + pixels);
    }
    if (js.has("boxes") && js.get("boxes").type == Json::Type::Array) {
        for (const auto& b : js.get("boxes").a) {
            YoloBox box;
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

void extract_instances_from_label(YoloSample& s, const std::vector<uint16_t>& label) {
    const int w = s.width, h = s.height, pixels = w * h;
    std::vector<char> seen(pixels, 0);
    const int dx[4] = {1, -1, 0, 0};
    const int dy[4] = {0, 0, 1, -1};
    for (int i = 0; i < pixels; ++i) {
        int cls = static_cast<int>(label[i]);
        if (cls <= 0 || seen[i]) continue;
        if (!s.ignore.empty() && s.ignore[i]) continue;
        std::queue<int> q;
        q.push(i);
        seen[i] = 1;
        int minx = w, miny = h, maxx = 0, maxy = 0;
        std::vector<int> pix;
        while (!q.empty()) {
            int p = q.front();
            q.pop();
            pix.push_back(p);
            int x = p % w, y = p / w;
            minx = std::min(minx, x);
            miny = std::min(miny, y);
            maxx = std::max(maxx, x);
            maxy = std::max(maxy, y);
            for (int k = 0; k < 4; ++k) {
                int nx = x + dx[k], ny = y + dy[k];
                if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                int ni = ny * w + nx;
                if (seen[ni] || static_cast<int>(label[ni]) != cls) continue;
                if (!s.ignore.empty() && s.ignore[ni]) continue;
                seen[ni] = 1;
                q.push(ni);
            }
        }
        if (pix.size() < 4) continue;
        YoloBox box;
        box.class_id = cls;
        box.x = static_cast<float>(minx);
        box.y = static_cast<float>(miny);
        box.w = static_cast<float>(maxx - minx + 1);
        box.h = static_cast<float>(maxy - miny + 1);
        box.mask.assign(pixels, 0);
        for (int p : pix) box.mask[p] = 255;
        s.boxes.push_back(std::move(box));
    }
}

bool load_seg_sample(const Json& js, YoloSample& s, std::string& error) {
    s.width = js.get_int("width");
    s.height = js.get_int("height");
    s.channels = js.get_int("channels", 3);
    if (s.width <= 0 || s.height <= 0 || (s.channels != 1 && s.channels != 3)) {
        error = "YOLO 分割樣本寬高或通道數無效。";
        return false;
    }
    const int pixels = s.width * s.height;
    if (!read_image_bytes(js.get_string("imagePath"), pixels, s.channels, s.image, error)) return false;
    s.ignore.assign(pixels, 0);
    auto ign = js.get_string("ignorePath");
    if (!ign.empty()) {
        std::vector<uint8_t> raw;
        if (read_file_bytes(ign, raw) && static_cast<int>(raw.size()) >= pixels) {
            s.ignore.assign(raw.begin(), raw.begin() + pixels);
        }
    }
    auto label_path = js.get_string("labelPath");
    std::vector<uint16_t> label(pixels, 0);
    if (!label_path.empty()) {
        std::vector<uint8_t> raw;
        if (!read_file_bytes(label_path, raw) || raw.size() < static_cast<size_t>(pixels) * 2) {
            error = "無法讀取 YOLO 分割標注遮罩：" + label_path;
            return false;
        }
        for (int i = 0; i < pixels; ++i)
            label[i] = static_cast<uint16_t>(raw[i * 2] | (raw[i * 2 + 1] << 8));
    }
    extract_instances_from_label(s, label);
    return true;
}

LetterboxInfo letterbox_nchw(const YoloSample& s, int dw, int dh, torch::Tensor& out) {
    LetterboxInfo info;
    info.scale = std::min(dw / static_cast<float>(std::max(1, s.width)), dh / static_cast<float>(std::max(1, s.height)));
    info.new_w = std::max(1, static_cast<int>(std::round(s.width * info.scale)));
    info.new_h = std::max(1, static_cast<int>(std::round(s.height * info.scale)));
    info.pad_x = (dw - info.new_w) / 2;
    info.pad_y = (dh - info.new_h) / 2;
    auto t = torch::from_blob(const_cast<uint8_t*>(s.image.data()), {s.height, s.width, s.channels}, torch::kUInt8).clone();
    t = t.permute({2, 0, 1}).to(torch::kFloat32).div(255.0).unsqueeze(0);
    if (info.new_h != s.height || info.new_w != s.width) {
        t = torch::nn::functional::interpolate(
            t,
            torch::nn::functional::InterpolateFuncOptions()
                .size(std::vector<int64_t>{info.new_h, info.new_w})
                .mode(torch::kBilinear)
                .align_corners(false));
    }
    out = torch::full({1, s.channels, dh, dw}, kPad, t.options());
    out.narrow(2, info.pad_y, info.new_h).narrow(3, info.pad_x, info.new_w).copy_(t);
    out = out.squeeze(0);
    return info;
}

void map_box_to_letterbox(YoloBox& b, const LetterboxInfo& lb) {
    b.x = b.x * lb.scale + lb.pad_x;
    b.y = b.y * lb.scale + lb.pad_y;
    b.w *= lb.scale;
    b.h *= lb.scale;
}

void map_pred_from_letterbox(Pred& p, const LetterboxInfo& lb, int width, int height) {
    p.x1 = (p.x1 - lb.pad_x) / std::max(1e-6f, lb.scale);
    p.y1 = (p.y1 - lb.pad_y) / std::max(1e-6f, lb.scale);
    p.x2 = (p.x2 - lb.pad_x) / std::max(1e-6f, lb.scale);
    p.y2 = (p.y2 - lb.pad_y) / std::max(1e-6f, lb.scale);
    p.x1 = std::clamp(p.x1, 0.f, std::max(0.f, static_cast<float>(width) - 1.f));
    p.y1 = std::clamp(p.y1, 0.f, std::max(0.f, static_cast<float>(height) - 1.f));
    p.x2 = std::clamp(p.x2, p.x1 + 1.f, static_cast<float>(width));
    p.y2 = std::clamp(p.y2, p.y1 + 1.f, static_cast<float>(height));
}

RawOut parse_outputs(const torch::jit::IValue& out) {
    if (!out.isTuple()) throw std::runtime_error("YOLO TorchScript 輸出不是張量元組。");
    auto tup = out.toTuple();
    const auto n = tup->elements().size();
    if (n < 2) throw std::runtime_error("YOLO TorchScript 輸出個數不足。");
    RawOut r;
    r.boxes = tup->elements()[0].toTensor();
    r.scores = tup->elements()[1].toTensor();
    if (n >= 4) {
        r.coeff = tup->elements()[2].toTensor();
        r.proto = tup->elements()[3].toTensor();
        r.has_mask = true;
    }
    return r;
}

RawOut forward_yolo(torch::jit::script::Module& module, const torch::Tensor& input) {
    return parse_outputs(module.forward({input}));
}

torch::Tensor make_anchors(int imgsz, const torch::Device& device) {
    std::vector<torch::Tensor> pts;
    const int strides[3] = {8, 16, 32};
    for (int s : strides) {
        int h = imgsz / s, w = imgsz / s;
        auto sy = torch::arange(h, torch::TensorOptions().dtype(torch::kFloat32).device(device)) + 0.5f;
        auto sx = torch::arange(w, torch::TensorOptions().dtype(torch::kFloat32).device(device)) + 0.5f;
        auto grid = torch::meshgrid({sy, sx}, "ij");
        auto stacked = torch::stack({grid[1], grid[0]}, -1).reshape({-1, 2});
        pts.push_back(stacked);
    }
    return torch::cat(pts, 0);
}

torch::Tensor make_strides(int imgsz, const torch::Device& device) {
    std::vector<torch::Tensor> ts;
    const int strides[3] = {8, 16, 32};
    for (int s : strides) {
        int n = (imgsz / s) * (imgsz / s);
        ts.push_back(torch::full({n, 1}, static_cast<float>(s), torch::TensorOptions().dtype(torch::kFloat32).device(device)));
    }
    return torch::cat(ts, 0);
}

torch::Tensor dfl_decode(const torch::Tensor& boxes) {
    auto b = boxes.size(0);
    auto a = boxes.size(2);
    auto x = boxes.view({b, 4, kRegMax, a}).softmax(2);
    auto proj = torch::arange(kRegMax, x.options()).view({1, 1, kRegMax, 1});
    return (x * proj).sum(2);
}

torch::Tensor dist2bbox_xyxy(const torch::Tensor& dist, const torch::Tensor& anchors, const torch::Tensor& strides) {
    auto lt = dist.narrow(1, 0, 2);
    auto rb = dist.narrow(1, 2, 2);
    auto anc = anchors.transpose(0, 1).unsqueeze(0);
    auto xy1 = anc - lt;
    auto xy2 = anc + rb;
    auto xyxy = torch::cat({xy1, xy2}, 1);
    return xyxy * strides.transpose(0, 1).unsqueeze(0);
}

float iou_xyxy(float ax1, float ay1, float ax2, float ay2, float bx1, float by1, float bx2, float by2) {
    float ix1 = std::max(ax1, bx1), iy1 = std::max(ay1, by1);
    float ix2 = std::min(ax2, bx2), iy2 = std::min(ay2, by2);
    float iw = std::max(0.f, ix2 - ix1), ih = std::max(0.f, iy2 - iy1);
    float inter = iw * ih;
    float area_a = std::max(0.f, ax2 - ax1) * std::max(0.f, ay2 - ay1);
    float area_b = std::max(0.f, bx2 - bx1) * std::max(0.f, by2 - by1);
    return inter / std::max(1e-6f, area_a + area_b - inter);
}

std::vector<int> nms(const std::vector<Pred>& preds, float iou_thr) {
    std::vector<int> order(preds.size());
    std::iota(order.begin(), order.end(), 0);
    std::sort(order.begin(), order.end(), [&](int a, int b) { return preds[a].score > preds[b].score; });
    std::vector<int> keep;
    std::vector<char> removed(preds.size(), 0);
    for (int i : order) {
        if (removed[i]) continue;
        keep.push_back(i);
        for (int j : order) {
            if (j == i || removed[j]) continue;
            if (preds[i].class_id != preds[j].class_id) continue;
            if (iou_xyxy(preds[i].x1, preds[i].y1, preds[i].x2, preds[i].y2,
                         preds[j].x1, preds[j].y1, preds[j].x2, preds[j].y2) > iou_thr) {
                removed[j] = 1;
            }
        }
    }
    return keep;
}

torch::Tensor ciou_loss(const torch::Tensor& pred, const torch::Tensor& tgt) {
    auto px1 = pred.select(1, 0), py1 = pred.select(1, 1), px2 = pred.select(1, 2), py2 = pred.select(1, 3);
    auto tx1 = tgt.select(1, 0), ty1 = tgt.select(1, 1), tx2 = tgt.select(1, 2), ty2 = tgt.select(1, 3);
    auto ix1 = torch::max(px1, tx1), iy1 = torch::max(py1, ty1);
    auto ix2 = torch::min(px2, tx2), iy2 = torch::min(py2, ty2);
    auto inter = (ix2 - ix1).clamp_min(0) * (iy2 - iy1).clamp_min(0);
    auto area_p = (px2 - px1).clamp_min(0) * (py2 - py1).clamp_min(0);
    auto area_t = (tx2 - tx1).clamp_min(0) * (ty2 - ty1).clamp_min(0);
    auto uni = area_p + area_t - inter;
    auto iou = inter / uni.clamp_min(1e-6);
    auto cw = torch::max(px2, tx2) - torch::min(px1, tx1);
    auto ch = torch::max(py2, ty2) - torch::min(py1, ty1);
    auto c2 = cw * cw + ch * ch + 1e-6;
    auto pcx = (px1 + px2) * 0.5, pcy = (py1 + py2) * 0.5;
    auto tcx = (tx1 + tx2) * 0.5, tcy = (ty1 + ty2) * 0.5;
    auto rho2 = (pcx - tcx) * (pcx - tcx) + (pcy - tcy) * (pcy - tcy);
    auto pw = (px2 - px1).clamp_min(1e-6), ph = (py2 - py1).clamp_min(1e-6);
    auto tw = (tx2 - tx1).clamp_min(1e-6), th = (ty2 - ty1).clamp_min(1e-6);
    auto v = (4.0 / (3.141592653589793 * 3.141592653589793)) *
             torch::pow(torch::atan(tw / th) - torch::atan(pw / ph), 2);
    auto alpha = v / (1.0 - iou + v + 1e-6);
    auto ciou = iou - rho2 / c2 - alpha * v;
    return (1.0 - ciou).mean();
}

torch::Tensor dfl_loss(const torch::Tensor& pred_dist, const torch::Tensor& target_ltrb) {
    auto t = target_ltrb.clamp(0, kRegMax - 1 - 0.01);
    auto left = t.floor();
    auto right = left + 1;
    auto wl = right - t;
    auto wr = t - left;
    auto logp = torch::log_softmax(pred_dist, 2);
    auto loss_l = -logp.gather(2, left.to(torch::kLong)) * wl;
    auto loss_r = -logp.gather(2, right.to(torch::kLong).clamp_max(kRegMax - 1)) * wr;
    return (loss_l + loss_r).mean();
}

struct AssignOut {
    torch::Tensor target_scores;
    torch::Tensor target_boxes;
    torch::Tensor fg_mask;
    torch::Tensor target_gt_idx;
    int fg = 0;
};

AssignOut task_aligned_assign(
    const torch::Tensor& pred_scores,
    const torch::Tensor& pred_boxes,
    const torch::Tensor& anchors,
    const torch::Tensor& strides,
    const std::vector<YoloBox>& gts,
    int num_classes) {
    const int anchors_n = static_cast<int>(pred_scores.size(0));
    AssignOut out;
    out.target_scores = torch::zeros({anchors_n, num_classes}, pred_scores.options());
    out.target_boxes = torch::zeros({anchors_n, 4}, pred_boxes.options());
    out.fg_mask = torch::zeros({anchors_n}, pred_scores.options().dtype(torch::kBool));
    out.target_gt_idx = torch::full({anchors_n}, -1, torch::TensorOptions().dtype(torch::kLong).device(pred_scores.device()));
    if (gts.empty()) return out;

    auto scores = pred_scores.detach().to(torch::kCPU).contiguous();
    auto boxes = pred_boxes.detach().to(torch::kCPU).contiguous();
    auto anc = (anchors * strides).to(torch::kCPU).contiguous();
    auto sa = scores.accessor<float, 2>();
    auto ba = boxes.accessor<float, 2>();
    auto aa = anc.accessor<float, 2>();
    const int G = static_cast<int>(gts.size());
    std::vector<float> align(static_cast<size_t>(G * anchors_n), 0.f);
    std::vector<float> ious(static_cast<size_t>(G * anchors_n), 0.f);
    for (int g = 0; g < G; ++g) {
        float gx1 = gts[g].x, gy1 = gts[g].y, gx2 = gts[g].x + gts[g].w, gy2 = gts[g].y + gts[g].h;
        int cid = std::clamp(gts[g].class_id, 1, num_classes) - 1;
        for (int a = 0; a < anchors_n; ++a) {
            float cx = aa[a][0], cy = aa[a][1];
            bool inside = cx >= gx1 && cx <= gx2 && cy >= gy1 && cy <= gy2;
            float iou = iou_xyxy(ba[a][0], ba[a][1], ba[a][2], ba[a][3], gx1, gy1, gx2, gy2);
            ious[g * anchors_n + a] = iou;
            if (!inside) continue;
            float sc = std::clamp(sa[a][cid], 1e-6f, 1.f);
            align[g * anchors_n + a] = std::pow(sc, 0.5f) * std::pow(std::max(iou, 0.f), 6.0f);
        }
        std::vector<int> idx(anchors_n);
        std::iota(idx.begin(), idx.end(), 0);
        std::partial_sort(idx.begin(), idx.begin() + std::min(10, anchors_n), idx.end(),
                          [&](int i, int j) { return align[g * anchors_n + i] > align[g * anchors_n + j]; });
        for (int k = 10; k < anchors_n; ++k) align[g * anchors_n + idx[k]] = 0.f;
    }
    std::vector<int> assigned(anchors_n, -1);
    std::vector<float> best_iou(anchors_n, -1.f);
    for (int a = 0; a < anchors_n; ++a) {
        for (int g = 0; g < G; ++g) {
            if (align[g * anchors_n + a] <= 0) continue;
            if (ious[g * anchors_n + a] > best_iou[a]) {
                best_iou[a] = ious[g * anchors_n + a];
                assigned[a] = g;
            }
        }
    }
    auto ts = out.target_scores.accessor<float, 2>();
    auto tb = out.target_boxes.accessor<float, 2>();
    auto fg = out.fg_mask.accessor<bool, 1>();
    auto gi = out.target_gt_idx.accessor<int64_t, 1>();
    auto ts_cpu = out.target_scores.to(torch::kCPU);
    auto tb_cpu = out.target_boxes.to(torch::kCPU);
    auto fg_cpu = out.fg_mask.to(torch::kCPU);
    auto gi_cpu = out.target_gt_idx.to(torch::kCPU);
    ts = ts_cpu.accessor<float, 2>();
    tb = tb_cpu.accessor<float, 2>();
    fg = fg_cpu.accessor<bool, 1>();
    gi = gi_cpu.accessor<int64_t, 1>();
    for (int a = 0; a < anchors_n; ++a) {
        int g = assigned[a];
        if (g < 0) continue;
        int cid = std::clamp(gts[g].class_id, 1, num_classes) - 1;
        float max_align = 0.f;
        for (int aa_i = 0; aa_i < anchors_n; ++aa_i) max_align = std::max(max_align, align[g * anchors_n + aa_i]);
        float norm = max_align > 0 ? align[g * anchors_n + a] / max_align : 1.f;
        ts[a][cid] = std::max(0.f, ious[g * anchors_n + a]) * std::max(norm, 0.01f);
        tb[a][0] = gts[g].x;
        tb[a][1] = gts[g].y;
        tb[a][2] = gts[g].x + gts[g].w;
        tb[a][3] = gts[g].y + gts[g].h;
        fg[a] = true;
        gi[a] = g;
        ++out.fg;
    }
    out.target_scores = ts_cpu.to(pred_scores.device());
    out.target_boxes = tb_cpu.to(pred_boxes.device());
    out.fg_mask = fg_cpu.to(pred_scores.device());
    out.target_gt_idx = gi_cpu.to(pred_scores.device());
    return out;
}

torch::Tensor yolo_detect_loss(
    const RawOut& raw,
    const std::vector<YoloBox>& gts,
    int num_classes,
    int imgsz) {
    auto scores = raw.scores.squeeze(0).transpose(0, 1).sigmoid();
    if (scores.size(1) != num_classes) {
        throw std::runtime_error(
            "YOLO 分類輸出通道與節點類別數不符：scores=" + std::to_string(scores.size(1)) +
            " numClasses=" + std::to_string(num_classes) +
            " rawScores=" + std::to_string(raw.scores.size(1)));
    }
    auto dist = dfl_decode(raw.boxes);
    auto anchors = make_anchors(imgsz, raw.boxes.device());
    auto strides = make_strides(imgsz, raw.boxes.device());
    auto decoded = dist2bbox_xyxy(dist, anchors, strides).squeeze(0).transpose(0, 1);
    auto assign = task_aligned_assign(scores, decoded, anchors, strides, gts, num_classes);
    auto cls_loss = torch::binary_cross_entropy(scores.clamp(1e-6, 1 - 1e-6), assign.target_scores, {}, torch::Reduction::None);
    cls_loss = cls_loss.sum() / std::max(1, assign.fg);
    torch::Tensor box_loss = torch::zeros({}, scores.options());
    torch::Tensor df_loss = torch::zeros({}, scores.options());
    if (assign.fg > 0) {
        auto fg = assign.fg_mask;
        auto pred_pos = decoded.index({fg});
        auto tgt_pos = assign.target_boxes.index({fg});
        box_loss = ciou_loss(pred_pos, tgt_pos);
        auto dist_all = raw.boxes.squeeze(0).transpose(0, 1).view({-1, 4, kRegMax});
        auto dist_pos = dist_all.index({fg});
        auto anc = (anchors * strides).index({fg});
        auto stride_pos = strides.index({fg});
        auto l = (anc.select(1, 0) - tgt_pos.select(1, 0)) / stride_pos.squeeze(1);
        auto t = (anc.select(1, 1) - tgt_pos.select(1, 1)) / stride_pos.squeeze(1);
        auto r = (tgt_pos.select(1, 2) - anc.select(1, 0)) / stride_pos.squeeze(1);
        auto b = (tgt_pos.select(1, 3) - anc.select(1, 1)) / stride_pos.squeeze(1);
        auto target_ltrb = torch::stack({l, t, r, b}, 1).unsqueeze(2);
        df_loss = dfl_loss(dist_pos, target_ltrb);
    }
    return 0.5 * cls_loss + 7.5 * box_loss + 1.5 * df_loss;
}

torch::Tensor yolo_mask_loss(
    const RawOut& raw,
    const AssignOut& assign,
    const std::vector<YoloBox>& gts,
    const YoloSample& sample,
    const LetterboxInfo& lb,
    int imgsz) {
    if (!raw.has_mask || assign.fg <= 0) return torch::zeros({}, raw.boxes.options());
    auto proto = raw.proto.squeeze(0);
    auto coeff = raw.coeff.squeeze(0).transpose(0, 1);
    auto fg_idx = torch::nonzero(assign.fg_mask).squeeze(1);
    auto coeff_pos = coeff.index({fg_idx});
    auto gt_idx = assign.target_gt_idx.index({fg_idx}).to(torch::kCPU);
    auto masks = torch::sigmoid(torch::matmul(coeff_pos, proto.view({kNm, -1}))).view({-1, proto.size(1), proto.size(2)});
    torch::Tensor loss = torch::zeros({}, raw.boxes.options());
    int used = 0;
    auto gi = gt_idx.accessor<int64_t, 1>();
    for (int i = 0; i < static_cast<int>(fg_idx.size(0)); ++i) {
        int g = static_cast<int>(gi[i]);
        if (g < 0 || g >= static_cast<int>(gts.size()) || gts[g].mask.empty()) continue;
        auto gt = torch::from_blob(const_cast<uint8_t*>(gts[g].mask.data()), {sample.height, sample.width}, torch::kUInt8)
                      .to(torch::kFloat32)
                      .div(255.0)
                      .unsqueeze(0)
                      .unsqueeze(0);
        gt = torch::nn::functional::interpolate(
            gt,
            torch::nn::functional::InterpolateFuncOptions()
                .size(std::vector<int64_t>{imgsz, imgsz})
                .mode(torch::kNearest));
        auto gt_s = torch::nn::functional::interpolate(
            gt,
            torch::nn::functional::InterpolateFuncOptions()
                .size(std::vector<int64_t>{proto.size(1), proto.size(2)})
                .mode(torch::kNearest))
                        .squeeze(0)
                        .squeeze(0)
                        .to(masks.device());
        auto pred = masks[i];
        auto bce = torch::binary_cross_entropy(pred.clamp(1e-6, 1 - 1e-6), gt_s);
        auto inter = (pred * gt_s).sum();
        auto dice = 1.0 - (2.0 * inter + 1.0) / (pred.sum() + gt_s.sum() + 1.0);
        loss = loss + bce + dice;
        ++used;
        (void)lb;
    }
    if (used == 0) return torch::zeros({}, raw.boxes.options());
    return loss / used;
}

void flip_sample(YoloSample& s, bool horizontal, bool vertical) {
    if (!horizontal && !vertical) return;
    std::vector<uint8_t> img(s.image.size());
    for (int y = 0; y < s.height; ++y) {
        for (int x = 0; x < s.width; ++x) {
            int sx = horizontal ? (s.width - 1 - x) : x;
            int sy = vertical ? (s.height - 1 - y) : y;
            for (int c = 0; c < s.channels; ++c)
                img[(y * s.width + x) * s.channels + c] = s.image[(sy * s.width + sx) * s.channels + c];
        }
    }
    s.image.swap(img);
    if (!s.ignore.empty()) {
        std::vector<uint8_t> ig(s.ignore.size());
        for (int y = 0; y < s.height; ++y)
            for (int x = 0; x < s.width; ++x) {
                int sx = horizontal ? (s.width - 1 - x) : x;
                int sy = vertical ? (s.height - 1 - y) : y;
                ig[y * s.width + x] = s.ignore[sy * s.width + sx];
            }
        s.ignore.swap(ig);
    }
    for (auto& b : s.boxes) {
        if (horizontal) b.x = s.width - (b.x + b.w);
        if (vertical) b.y = s.height - (b.y + b.h);
        if (!b.mask.empty()) {
            std::vector<uint8_t> m(b.mask.size());
            for (int y = 0; y < s.height; ++y)
                for (int x = 0; x < s.width; ++x) {
                    int sx = horizontal ? (s.width - 1 - x) : x;
                    int sy = vertical ? (s.height - 1 - y) : y;
                    m[y * s.width + x] = b.mask[sy * s.width + sx];
                }
            b.mask.swap(m);
        }
    }
}

void hsv_or_brightness(YoloSample& s, std::mt19937& rng) {
    std::uniform_real_distribution<float> uni(-1.f, 1.f);
    float gain = 1.f + 0.2f * uni(rng);
    float bias = 12.f * uni(rng);
    if (s.channels == 1) {
        for (auto& v : s.image) {
            int x = static_cast<int>(std::round(v * gain + bias));
            v = static_cast<uint8_t>(std::clamp(x, 0, 255));
        }
        return;
    }
    float hgain = 0.015f * uni(rng);
    float sgain = 1.f + 0.4f * uni(rng);
    for (int i = 0; i < s.width * s.height; ++i) {
        float r = s.image[i * 3] / 255.f, g = s.image[i * 3 + 1] / 255.f, b = s.image[i * 3 + 2] / 255.f;
        float mx = std::max(r, std::max(g, b)), mn = std::min(r, std::min(g, b));
        float df = mx - mn;
        float h = 0, sat = mx <= 1e-6f ? 0 : df / mx, val = mx;
        if (df > 1e-6f) {
            if (mx == r) h = std::fmod((g - b) / df, 6.f);
            else if (mx == g) h = (b - r) / df + 2.f;
            else h = (r - g) / df + 4.f;
            h /= 6.f;
        }
        h = std::fmod(h + hgain + 1.f, 1.f);
        sat = std::clamp(sat * sgain, 0.f, 1.f);
        val = std::clamp(val * gain + bias / 255.f, 0.f, 1.f);
        float c = val * sat;
        float x = c * (1 - std::fabs(std::fmod(h * 6.f, 2.f) - 1));
        float m = val - c;
        float rr = 0, gg = 0, bb = 0;
        int hi = static_cast<int>(h * 6.f);
        if (hi == 0) { rr = c; gg = x; }
        else if (hi == 1) { rr = x; gg = c; }
        else if (hi == 2) { gg = c; bb = x; }
        else if (hi == 3) { gg = x; bb = c; }
        else if (hi == 4) { rr = x; bb = c; }
        else { rr = c; bb = x; }
        s.image[i * 3] = static_cast<uint8_t>(std::clamp((rr + m) * 255.f, 0.f, 255.f));
        s.image[i * 3 + 1] = static_cast<uint8_t>(std::clamp((gg + m) * 255.f, 0.f, 255.f));
        s.image[i * 3 + 2] = static_cast<uint8_t>(std::clamp((bb + m) * 255.f, 0.f, 255.f));
    }
}

YoloSample scale_translate(const YoloSample& src, std::mt19937& rng) {
    std::uniform_real_distribution<float> uni(0.f, 1.f);
    float scale = 0.8f + 0.4f * uni(rng);
    int nw = std::max(8, static_cast<int>(std::round(src.width * scale)));
    int nh = std::max(8, static_cast<int>(std::round(src.height * scale)));
    int max_dx = std::max(0, src.width / 10);
    int max_dy = std::max(0, src.height / 10);
    std::uniform_int_distribution<int> jx(-max_dx, max_dx);
    std::uniform_int_distribution<int> jy(-max_dy, max_dy);
    int ox = (src.width - nw) / 2 + jx(rng);
    int oy = (src.height - nh) / 2 + jy(rng);
    YoloSample dst = src;
    dst.image.assign(src.image.size(), src.channels == 1 ? 114 : 114);
    dst.ignore.assign(src.width * src.height, 0);
    auto sample_nn = [&](int x, int y, int c) -> uint8_t {
        int sx = std::clamp(static_cast<int>((x - ox) * (src.width / static_cast<float>(nw))), 0, src.width - 1);
        int sy = std::clamp(static_cast<int>((y - oy) * (src.height / static_cast<float>(nh))), 0, src.height - 1);
        if (x < ox || y < oy || x >= ox + nw || y >= oy + nh) return 114;
        return src.image[(sy * src.width + sx) * src.channels + c];
    };
    for (int y = 0; y < src.height; ++y)
        for (int x = 0; x < src.width; ++x)
            for (int c = 0; c < src.channels; ++c)
                dst.image[(y * src.width + x) * src.channels + c] = sample_nn(x, y, c);
    dst.boxes.clear();
    float sx = nw / static_cast<float>(src.width);
    float sy = nh / static_cast<float>(src.height);
    for (auto b : src.boxes) {
        b.x = b.x * sx + ox;
        b.y = b.y * sy + oy;
        b.w *= sx;
        b.h *= sy;
        if (b.w < 1 || b.h < 1) continue;
        if (!b.mask.empty()) {
            std::vector<uint8_t> m(src.width * src.height, 0);
            for (int y = 0; y < src.height; ++y)
                for (int x = 0; x < src.width; ++x) {
                    if (x < ox || y < oy || x >= ox + nw || y >= oy + nh) continue;
                    int px = std::clamp(static_cast<int>((x - ox) / sx), 0, src.width - 1);
                    int py = std::clamp(static_cast<int>((y - oy) / sy), 0, src.height - 1);
                    m[y * src.width + x] = b.mask[py * src.width + px];
                }
            b.mask.swap(m);
        }
        dst.boxes.push_back(std::move(b));
    }
    return dst;
}

YoloSample mosaic_four(const std::vector<YoloSample>& samples, std::mt19937& rng) {
    std::uniform_int_distribution<int> pick(0, static_cast<int>(samples.size()) - 1);
    const YoloSample& base = samples[pick(rng)];
    YoloSample out;
    out.width = base.width;
    out.height = base.height;
    out.channels = base.channels;
    out.image.assign(static_cast<size_t>(out.width * out.height * out.channels), 114);
    out.ignore.assign(out.width * out.height, 0);
    int cx = out.width / 2, cy = out.height / 2;
    const int ox[4] = {0, cx, 0, cx};
    const int oy[4] = {0, 0, cy, cy};
    const int qw[4] = {cx, out.width - cx, cx, out.width - cx};
    const int qh[4] = {cy, cy, out.height - cy, out.height - cy};
    for (int q = 0; q < 4; ++q) {
        const YoloSample& s = samples[pick(rng)];
        for (int y = 0; y < qh[q]; ++y) {
            int sy = std::clamp(y * s.height / std::max(1, qh[q]), 0, s.height - 1);
            for (int x = 0; x < qw[q]; ++x) {
                int sx = std::clamp(x * s.width / std::max(1, qw[q]), 0, s.width - 1);
                int dx = ox[q] + x, dy = oy[q] + y;
                for (int c = 0; c < out.channels; ++c)
                    out.image[(dy * out.width + dx) * out.channels + c] = s.image[(sy * s.width + sx) * s.channels + c];
            }
        }
        float sx = qw[q] / static_cast<float>(s.width);
        float sy = qh[q] / static_cast<float>(s.height);
        for (auto b : s.boxes) {
            b.x = b.x * sx + ox[q];
            b.y = b.y * sy + oy[q];
            b.w *= sx;
            b.h *= sy;
            if (b.x + b.w < ox[q] || b.y + b.h < oy[q] || b.x > ox[q] + qw[q] || b.y > oy[q] + qh[q]) continue;
            if (!b.mask.empty()) {
                std::vector<uint8_t> m(out.width * out.height, 0);
                for (int y = 0; y < qh[q]; ++y) {
                    int py = std::clamp(y * s.height / std::max(1, qh[q]), 0, s.height - 1);
                    for (int x = 0; x < qw[q]; ++x) {
                        int px = std::clamp(x * s.width / std::max(1, qw[q]), 0, s.width - 1);
                        m[(oy[q] + y) * out.width + (ox[q] + x)] = b.mask[py * s.width + px];
                    }
                }
                b.mask.swap(m);
            }
            out.boxes.push_back(std::move(b));
        }
    }
    return out;
}

YoloSample augment_sample(const YoloSample& src, const Json& cfgj, std::mt19937& rng, const std::vector<YoloSample>& pool, bool mosaic) {
    YoloSample s = src;
    std::bernoulli_distribution coin(0.5);
    if (mosaic && pool.size() >= 4 && coin(rng)) s = mosaic_four(pool, rng);
    bool flip_h = false, flip_v = false, do_scale = false;
    if (cfgj.has("geometry")) {
        const auto& g = cfgj.get("geometry");
        flip_h = g.get_bool("flipHorizontal", false);
        flip_v = g.get_bool("flipVertical", false);
        do_scale = g.get_bool("scale", false) || g.get_bool("shiftHorizontal", false) || g.get_bool("shiftVertical", false);
    }
    if (flip_h && coin(rng)) flip_sample(s, true, false);
    if (flip_v && coin(rng)) flip_sample(s, false, true);
    if (do_scale) s = scale_translate(s, rng);
    hsv_or_brightness(s, rng);
    return s;
}

std::string default_yolo_dir() {
    if (const char* env = std::getenv("VZ_YOLO_MODELS_DIR")) {
        if (env[0]) return env;
    }
#ifdef _WIN32
    if (const char* local = std::getenv("LOCALAPPDATA")) {
        return std::string(local) + "\\VzAiStudio\\models\\yolo";
    }
#endif
    if (const char* home = std::getenv("HOME")) {
        return std::string(home) + "/.local/share/VzAiStudio/models/yolo";
    }
    return "models/yolo";
}

std::vector<Pred> decode_predictions(
    const RawOut& raw,
    int num_classes,
    int imgsz,
    float score_floor,
    const YoloSample* image_for_mask) {
    auto scores = raw.scores.squeeze(0).transpose(0, 1).sigmoid().to(torch::kCPU).contiguous();
    auto dist = dfl_decode(raw.boxes);
    auto anchors = make_anchors(imgsz, raw.boxes.device());
    auto strides = make_strides(imgsz, raw.boxes.device());
    auto decoded = dist2bbox_xyxy(dist, anchors, strides).squeeze(0).transpose(0, 1).to(torch::kCPU).contiguous();
    auto sa = scores.accessor<float, 2>();
    auto ba = decoded.accessor<float, 2>();
    const int A = static_cast<int>(scores.size(0));
    const int C = std::min(num_classes, static_cast<int>(scores.size(1)));
    std::vector<Pred> preds;
    torch::Tensor proto, coeff;
    if (raw.has_mask) {
        proto = raw.proto.squeeze(0).to(torch::kCPU).contiguous();
        coeff = raw.coeff.squeeze(0).transpose(0, 1).to(torch::kCPU).contiguous();
    }
    for (int a = 0; a < A; ++a) {
        int best_c = 0;
        float best = sa[a][0];
        for (int c = 1; c < C; ++c) {
            if (sa[a][c] > best) {
                best = sa[a][c];
                best_c = c;
            }
        }
        if (!std::isfinite(best) || best < score_floor) continue;
        Pred p;
        p.class_id = best_c + 1;
        p.score = best;
        p.x1 = ba[a][0];
        p.y1 = ba[a][1];
        p.x2 = ba[a][2];
        p.y2 = ba[a][3];
        preds.push_back(std::move(p));
        if (raw.has_mask && image_for_mask && !preds.back().mask.empty()) {
            auto m = torch::sigmoid(torch::matmul(coeff[a], proto.view({kNm, -1}))).view({proto.size(1), proto.size(2)});
            m = torch::nn::functional::interpolate(
                    m.unsqueeze(0).unsqueeze(0),
                    torch::nn::functional::InterpolateFuncOptions()
                        .size(std::vector<int64_t>{imgsz, imgsz})
                        .mode(torch::kBilinear)
                        .align_corners(false))
                    .squeeze()
                    .contiguous();
            preds.back().mask.assign(static_cast<size_t>(imgsz * imgsz), 0);
            auto ma = m.accessor<float, 2>();
            int x1 = std::clamp(static_cast<int>(std::floor(preds.back().x1)), 0, imgsz - 1);
            int y1 = std::clamp(static_cast<int>(std::floor(preds.back().y1)), 0, imgsz - 1);
            int x2 = std::clamp(static_cast<int>(std::ceil(preds.back().x2)), 0, imgsz);
            int y2 = std::clamp(static_cast<int>(std::ceil(preds.back().y2)), 0, imgsz);
            for (int y = y1; y < y2; ++y)
                for (int x = x1; x < x2; ++x)
                    if (ma[y][x] >= 0.5f) preds.back().mask[y * imgsz + x] = 255;
            preds.back().mask_w = imgsz;
            preds.back().mask_h = imgsz;
        }
    }
    auto keep = nms(preds, 0.45f);
    std::vector<Pred> kept;
    for (int i : keep) kept.push_back(std::move(preds[i]));
    return kept;
}

void raster_mask_to_image(Pred& p, const LetterboxInfo& lb, int width, int height) {
    if (p.mask.empty() || p.mask_w != kImgsz) return;
    std::vector<uint8_t> out(static_cast<size_t>(width * height), 0);
    for (int y = 0; y < height; ++y) {
        int ly = std::clamp(static_cast<int>(std::round(y * lb.scale + lb.pad_y)), 0, kImgsz - 1);
        for (int x = 0; x < width; ++x) {
            int lx = std::clamp(static_cast<int>(std::round(x * lb.scale + lb.pad_x)), 0, kImgsz - 1);
            out[y * width + x] = p.mask[ly * kImgsz + lx];
        }
    }
    p.mask.swap(out);
    p.mask_w = width;
    p.mask_h = height;
}

std::string cls_head_grad_json(torch::jit::script::Module& module) {
    std::ostringstream os;
    os << "[";
    bool first = true;
    bool all_nonzero = true;
    int count = 0;
    for (auto p : module.named_parameters()) {
        if (!is_cls_last_weight(p.name, p.value) && !is_cls_last_bias(p.name, p.value)) continue;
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

EngineResult train_yolo_common(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user,
    bool segment) {
    EngineResult result;
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) { result.code = 1; result.error = "YOLO 訓練組態 JSON 無效：" + err; return result; }
    Json smpj = Json::parse(samples_json, err);
    if (!err.empty()) { result.code = 1; result.error = "YOLO 樣本清單 JSON 無效：" + err; return result; }
    if (smpj.type != Json::Type::Object || !smpj.has("samples") || smpj.get("samples").a.empty()) {
        result.code = 1; result.error = "YOLO 訓練樣本清單是空的。"; return result;
    }

    const std::string architecture = cfgj.get_string("architecture");
    const std::string channel_mode = cfgj.get_string("channelMode", "Color");
    const std::string train_mode = cfgj.get_string("trainMode", "Regular");
    const bool resume = cfgj.get_bool("resume", false) || train_mode == "Resume";
    const bool grad_check = cfgj.get_bool("gradCheck", false);
    const bool mosaic = cfgj.get_bool("mosaic", true);
    const int epochs = std::clamp(cfgj.get_int("epochs", 10), 1, 20000);
    const int batch_size = std::clamp(cfgj.get_int("batchSize", 1), 1, 512);
    const int input_w = kImgsz;
    const int input_h = kImgsz;
    int num_classes = std::clamp(cfgj.get_int("numClasses", 1), 1, 254);
    if (segment) num_classes = std::max(1, num_classes - 1);
    const int cpu_threads = cfgj.get_int("cpuThreads", 0);
    const int seed = cfgj.get_int("seed", 0);
    const std::string device_mode = cfgj.get_string("deviceMode", "auto");
    std::string weights_out = cfgj.get_string("weightsOut");
    const double lr = std::max(1e-6, cfgj.get_number("learningRate", 1e-3));
    const int channels = (channel_mode == "Gray" || channel_mode == "Grayscale") ? 1 : 3;

    std::vector<YoloSample> samples;
    for (const auto& item : smpj.get("samples").a) {
        YoloSample s;
        bool ok = segment ? load_seg_sample(item, s, err) : load_detect_sample(item, s, err);
        if (!ok) { result.code = 1; result.error = err; return result; }
        if (channels == 1) to_gray(s);
        samples.push_back(std::move(s));
    }

    try {
        fs::create_directories(utf8_to_path(output_dir));
        apply_training_seed(static_cast<uint64_t>(seed != 0 ? seed : 20261229));
        auto choice = resolve_device(device_mode, device_mode != "cpu", false, cpu_threads);
        if (!choice.ok) { result.code = 1; result.error = choice.error; return result; }
        if (weights_out.empty()) {
            weights_out = path_to_utf8(utf8_to_path(output_dir) / (segment ? "model.vzseg.pt" : "model.vzdet.pt"));
        }
        const bool resume_or_incremental = resume || train_mode == "Incremental";
        std::string train_path = cfgj.get_string("yoloWeights");
        if (train_path.empty()) {
            train_path = path_to_utf8(utf8_to_path(default_yolo_dir()) / (architecture + ".train.torchscript.pt"));
        }
        if (train_path.empty() || !fs::exists(utf8_to_path(train_path))) {
            result.code = 1;
            result.error = "找不到 YOLO 訓練用 TorchScript。請先把官方權重放到 %LOCALAPPDATA%\\VzAiStudio\\models\\yolo\\ 並執行 tools/convert_yolo_torchscript.py。";
            return result;
        }

        // 續訓也從訓練用描跡重新載入，再複製檢查點權重。推論用圖的 BatchNorm 被寫死在 eval。
        auto module = load_module(train_path, choice.device);
        if (channels <= 1) convert_first_conv_to_gray(module);
        if (cls_head_classes(module) != num_classes) rebuild_class_heads(module, num_classes);
        if (cls_head_classes(module) != num_classes) {
            throw std::runtime_error("YOLO 分類頭重建失敗，目前類別數=" + std::to_string(cls_head_classes(module)));
        }
        if (resume_or_incremental && fs::exists(utf8_to_path(weights_out))) {
            auto ckpt = load_module(weights_out, choice.device);
            adapt_module_layout(module, first_conv_in_channels(ckpt), cls_head_classes(ckpt));
            copy_module_state(module, ckpt);
        }
        module.train();
        enable_grads(module);
        auto params = trainable_params(module);
        if (params.empty()) { result.code = 1; result.error = "YOLO 沒有可訓練參數。"; return result; }
        torch::optim::Adam optimizer(params, torch::optim::AdamOptions(lr));
        std::string optim_out = cfgj.get_string("optimizerOut");
        if (optim_out.empty()) {
            optim_out = path_to_utf8(utf8_to_path(output_dir) / (segment ? "optim.vzseg.pt" : "optim.vzdet.pt"));
        }
        if (resume && fs::exists(utf8_to_path(optim_out))) {
            std::ifstream in(utf8_to_path(optim_out), std::ios::binary);
            if (in) torch::load(optimizer, in);
        }

        std::mt19937 rng(static_cast<uint32_t>(seed != 0 ? seed : 20261229));
        if (grad_check) {
            optimizer.zero_grad();
            YoloSample s = samples[0];
            torch::Tensor input_chw;
            auto lb = letterbox_nchw(s, input_w, input_h, input_chw);
            for (auto& b : s.boxes) map_box_to_letterbox(b, lb);
            auto input = input_chw.unsqueeze(0).to(choice.device);
            auto raw = forward_yolo(module, input);
            auto loss = yolo_detect_loss(raw, s.boxes, num_classes, input_w);
            if (segment) {
                auto scores = raw.scores.squeeze(0).transpose(0, 1).sigmoid();
                auto dist = dfl_decode(raw.boxes);
                auto anchors = make_anchors(input_w, raw.boxes.device());
                auto strides = make_strides(input_w, raw.boxes.device());
                auto decoded = dist2bbox_xyxy(dist, anchors, strides).squeeze(0).transpose(0, 1);
                auto assign = task_aligned_assign(scores, decoded, anchors, strides, s.boxes, num_classes);
                loss = loss + yolo_mask_loss(raw, assign, s.boxes, s, lb, input_w);
            }
            loss.backward();
            result.json = cls_head_grad_json(module);
            result.code = 0;
            return result;
        }

        auto t0 = std::chrono::steady_clock::now();
        std::ostringstream curve;
        curve << "[";
        double last_loss = 0, last_recall = 0, last_prec = 0;
        int finished = 0;
        for (int epoch = 1; epoch <= epochs; ++epoch) {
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
                    YoloSample s = augment_sample(samples[i], cfgj, rng, samples, mosaic);
                    torch::Tensor input_chw;
                    auto lb = letterbox_nchw(s, input_w, input_h, input_chw);
                    for (auto& b : s.boxes) map_box_to_letterbox(b, lb);
                    auto input = input_chw.unsqueeze(0).to(choice.device);
                    auto raw = forward_yolo(module, input);
                    auto loss = yolo_detect_loss(raw, s.boxes, num_classes, input_w);
                    if (segment) {
                        auto scores = raw.scores.squeeze(0).transpose(0, 1).sigmoid();
                        auto dist = dfl_decode(raw.boxes);
                        auto anchors = make_anchors(input_w, raw.boxes.device());
                        auto strides = make_strides(input_w, raw.boxes.device());
                        auto decoded = dist2bbox_xyxy(dist, anchors, strides).squeeze(0).transpose(0, 1);
                        auto assign = task_aligned_assign(scores, decoded, anchors, strides, s.boxes, num_classes);
                        loss = loss + yolo_mask_loss(raw, assign, s.boxes, s, lb, input_w);
                    }
                    batch_loss = batch_loss.defined() ? batch_loss + loss : loss;
                    gt += static_cast<int>(s.boxes.size());
                    hit += s.boxes.empty() ? 0 : 1;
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
            if (epoch > 1) curve << ",";
            curve << "{\"epoch\":" << epoch << ",\"loss\":" << last_loss << ",\"recall\":" << last_recall
                  << ",\"precision\":" << last_prec << ",\"elapsedMs\":" << ms << "}";
            if (progress) {
                std::ostringstream pj;
                pj << "{\"epoch\":" << epoch << ",\"loss\":" << last_loss << "}";
                auto str = pj.str();
                progress(epoch, epochs, last_loss, last_recall, last_prec, str.c_str(), user);
            }
        }
        curve << "]";
        bool saved = finished > 0;
        auto t1 = std::chrono::steady_clock::now();
        double total_ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        if (saved) {
            module.eval();
            // 訓練圖的 BatchNorm training 旗標在描跡時被寫死，eval() 改不回來。
            // 把訓練後權重載回推論用 TorchScript 再存，推論才會用 running_mean。
            const std::string infer_path = resolve_infer_torchscript(architecture, train_path);
            if (infer_path.empty()) {
                throw std::runtime_error(
                    "找不到 YOLO 推論用 TorchScript，無法在訓練後寫入可 eval 的檢查點。請先執行 tools/convert_yolo_torchscript.py。");
            }
            auto infer = load_module(infer_path, choice.device);
            adapt_module_layout(infer, first_conv_in_channels(module), cls_head_classes(module));
            copy_module_state(infer, module);
            infer.eval();
            save_module(infer, weights_out);
            {
                std::ofstream out(utf8_to_path(optim_out), std::ios::binary);
                if (!out) throw std::runtime_error("無法寫入 YOLO 優化器狀態。");
                torch::save(optimizer, out);
            }
            std::ostringstream meta;
            meta << "{\"format\":\"vzmodel\",\"architecture\":\"" << json_escape(architecture)
                 << "\",\"numClasses\":" << (segment ? num_classes + 1 : num_classes)
                 << ",\"inputWidth\":" << input_w << ",\"inputHeight\":" << input_h
                 << ",\"weightsFile\":\"" << (segment ? "model.vzseg.pt" : "model.vzdet.pt")
                 << "\",\"engine\":\"torchscript\"}";
            { std::ofstream mf(utf8_to_path(output_dir) / "model-meta.json"); mf << json_finite(meta.str()); }
            std::ostringstream resume_js;
            resume_js << "{\"format\":\"vzresume\",\"completedEpochs\":" << finished
                      << ",\"targetEpochs\":" << epochs
                      << ",\"architecture\":\"" << json_escape(architecture)
                      << "\",\"weightsFile\":\"" << (segment ? "model.vzseg.pt" : "model.vzdet.pt")
                      << "\",\"optimizerFile\":\"" << (segment ? "optim.vzseg.pt" : "optim.vzdet.pt")
                      << "\",\"curves\":" << curve.str() << "}";
            { std::ofstream rf(utf8_to_path(output_dir) / "resume-meta.json"); rf << json_finite(resume_js.str()); }
        }
        std::ostringstream os;
        os << "{\"ok\":true,\"stopped\":" << ((stop_flag && *stop_flag) ? "true" : "false")
           << ",\"savedCheckpoint\":" << (saved ? "true" : "false")
           << ",\"epochsFinished\":" << finished << ",\"targetEpochs\":" << epochs
           << ",\"lastLoss\":" << last_loss
           << ",\"numClasses\":" << (segment ? num_classes + 1 : num_classes)
           << ",\"inputWidth\":" << input_w << ",\"inputHeight\":" << input_h
           << ",\"totalMs\":" << total_ms
           << ",\"device\":\"" << json_escape(device_name(choice.device))
           << "\",\"resolvedDevice\":\"" << json_escape(choice.resolved)
           << "\",\"fp16\":false,\"engine\":\"torchscript\",\"mosaic\":" << (mosaic ? "true" : "false")
           << ",\"curves\":" << curve.str() << "}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("LibTorch YOLO 微調失敗：") + ex.what();
        return result;
    }
}

}  // namespace

bool is_yolo_architecture(const std::string& architecture) {
    const std::string a = compact_arch(architecture);
    return a == "yolo11n" || a == "yolo11s" || a == "yolo11nseg" || a == "yolo11sseg" ||
           a == "yolo11" || a == "yolov11n" || a == "yolov11s";
}

bool is_yolo_seg_architecture(const std::string& architecture) {
    const std::string a = compact_arch(architecture);
    return a == "yolo11nseg" || a == "yolo11sseg";
}

EngineResult train_yolo_detect(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user) {
    return train_yolo_common(config_json, samples_json, output_dir, stop_flag, progress, user, false);
}

EngineResult train_yolo_seg(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user) {
    return train_yolo_common(config_json, samples_json, output_dir, stop_flag, progress, user, true);
}

EngineResult infer_yolo_detect(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels) {
    EngineResult result;
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) { result.code = 1; result.error = "YOLO 推理組態 JSON 無效：" + err; return result; }
    const std::string weights = cfgj.get_string("weights");
    const std::string architecture = cfgj.get_string("architecture");
    const std::string channel_mode = cfgj.get_string("channelMode", "Color");
    const int num_classes = std::clamp(cfgj.get_int("numClasses", 1), 1, 254);
    const std::string device_mode = cfgj.get_string("deviceMode", "auto");
    const int cpu_threads = cfgj.get_int("cpuThreads", 0);
    const float score_floor = static_cast<float>(cfgj.get_number("scoreFloor", 0.05));
    if (!image || width <= 0 || height <= 0 || (channels != 1 && channels != 3)) {
        result.code = 1; result.error = "YOLO 推理影像尺寸或通道無效。"; return result;
    }
    if (weights.empty() || !fs::exists(utf8_to_path(weights))) {
        result.code = 1; result.error = "找不到 YOLO 模型權重：" + weights; return result;
    }
    try {
        auto t0 = std::chrono::steady_clock::now();
        auto choice = resolve_device(device_mode, device_mode != "cpu", false, cpu_threads);
        if (!choice.ok) { result.code = 1; result.error = choice.error; return result; }
        const int infer_channels = (channel_mode == "Gray" || channel_mode == "Grayscale" || channels == 1) ? 1 : 3;
        auto module = load_infer_graph_with_weights(weights, architecture, choice.device);
        if (infer_channels <= 1 && first_conv_in_channels(module) > 1) {
            convert_first_conv_to_gray(module);
        }
        module.eval();
        YoloSample s;
        s.width = width; s.height = height; s.channels = channels;
        s.image.assign(image, image + width * height * channels);
        if (channel_mode == "Gray" || channel_mode == "Grayscale") to_gray(s);
        torch::NoGradGuard no_grad;
        torch::Tensor chw;
        auto lb = letterbox_nchw(s, kImgsz, kImgsz, chw);
        auto raw = forward_yolo(module, chw.unsqueeze(0).to(choice.device).to(torch::kFloat32));
        auto preds = decode_predictions(raw, num_classes, kImgsz, score_floor, nullptr);
        std::ostringstream box_js;
        box_js << "[";
        bool first = true;
        for (auto& p : preds) {
            map_pred_from_letterbox(p, lb, width, height);
            if (!first) box_js << ",";
            first = false;
            box_js << "{\"classId\":" << p.class_id << ",\"score\":" << p.score
                   << ",\"x\":" << p.x1 << ",\"y\":" << p.y1
                   << ",\"w\":" << (p.x2 - p.x1) << ",\"h\":" << (p.y2 - p.y1) << "}";
        }
        box_js << "]";
        auto t1 = std::chrono::steady_clock::now();
        double ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        std::ostringstream os;
        os << "{\"ok\":true,\"elapsedMs\":" << ms
           << ",\"device\":\"" << json_escape(device_name(choice.device))
           << "\",\"architecture\":\"" << json_escape(architecture)
           << "\",\"fp16\":false,\"tensorRt\":false,\"engine\":\"torchscript\",\"boxes\":" << box_js.str()
           << ",\"note\":\"YOLO11 候選框經 letterbox、DFL 解碼與 NMS。CPU 使用 float32。\"}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("LibTorch YOLO 推理失敗：") + ex.what();
        return result;
    }
}

EngineResult infer_yolo_seg_batch(
    const std::string& config_json,
    const unsigned char* images,
    int batch_count,
    int width,
    int height,
    int channels,
    float* out_probs,
    int out_probs_len) {
    EngineResult result;
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) { result.code = 1; result.error = "YOLO 分割推理組態 JSON 無效：" + err; return result; }
    const std::string weights = cfgj.get_string("weights");
    const std::string architecture = cfgj.get_string("architecture");
    const std::string channel_mode = cfgj.get_string("channelMode", "Color");
    int num_classes = std::clamp(cfgj.get_int("numClasses", 2), 2, 254);
    const int fg_classes = std::max(1, num_classes - 1);
    const std::string device_mode = cfgj.get_string("deviceMode", "auto");
    const int cpu_threads = cfgj.get_int("cpuThreads", 0);
    const float score_floor = static_cast<float>(cfgj.get_number("scoreFloor", cfgj.get_number("pixelThreshold", 0.25)));
    if (!images || batch_count <= 0 || width <= 0 || height <= 0 || (channels != 1 && channels != 3)) {
        result.code = 1; result.error = "YOLO 分割推理影像尺寸或通道無效。"; return result;
    }
    const bool fast_only = out_probs == nullptr;
    const int64_t one_need = static_cast<int64_t>(num_classes) * width * height;
    if (!fast_only && (!out_probs || static_cast<int64_t>(out_probs_len) < one_need * batch_count)) {
        result.code = 1; result.error = "YOLO 分割機率圖輸出緩衝不足。"; return result;
    }
    if (weights.empty() || !fs::exists(utf8_to_path(weights))) {
        result.code = 1; result.error = "找不到 YOLO 分割模型權重：" + weights; return result;
    }
    try {
        auto t0 = std::chrono::steady_clock::now();
        auto choice = resolve_device(device_mode, device_mode != "cpu", false, cpu_threads);
        if (!choice.ok) { result.code = 1; result.error = choice.error; return result; }
        const int infer_channels = (channel_mode == "Gray" || channel_mode == "Grayscale" || channels == 1) ? 1 : 3;
        auto module = load_infer_graph_with_weights(weights, architecture, choice.device);
        if (infer_channels <= 1 && first_conv_in_channels(module) > 1) {
            convert_first_conv_to_gray(module);
        }
        module.eval();
        torch::NoGradGuard no_grad;
        std::ostringstream inst_all;
        inst_all << "[";
        for (int b = 0; b < batch_count; ++b) {
            YoloSample s;
            s.width = width; s.height = height; s.channels = channels;
            s.image.assign(images + static_cast<size_t>(b) * width * height * channels,
                           images + static_cast<size_t>(b + 1) * width * height * channels);
            if (channel_mode == "Gray" || channel_mode == "Grayscale") to_gray(s);
            torch::Tensor chw;
            auto lb = letterbox_nchw(s, kImgsz, kImgsz, chw);
            auto raw = forward_yolo(module, chw.unsqueeze(0).to(choice.device).to(torch::kFloat32));
            if (!raw.has_mask) throw std::runtime_error("YOLO 分割 TorchScript 沒有 mask 原型輸出。");
            auto preds = decode_predictions(raw, fg_classes, kImgsz, score_floor, &s);
            if (!fast_only) {
                float* dst = out_probs + static_cast<size_t>(b) * one_need;
                std::fill(dst, dst + one_need, 0.f);
                for (int i = 0; i < width * height; ++i) dst[i] = 1.f;
            }
            if (b) inst_all << ",";
            inst_all << "[";
            bool first = true;
            for (auto& p : preds) {
                raster_mask_to_image(p, lb, width, height);
                map_pred_from_letterbox(p, lb, width, height);
                int cid = std::clamp(p.class_id, 1, fg_classes);
                if (!fast_only) {
                    float* dst = out_probs + static_cast<size_t>(b) * one_need;
                    for (int y = 0; y < height; ++y) {
                        for (int x = 0; x < width; ++x) {
                            if (!p.mask.empty() && p.mask[y * width + x]) {
                                dst[cid * width * height + y * width + x] =
                                    std::max(dst[cid * width * height + y * width + x], p.score);
                                dst[y * width + x] = std::min(dst[y * width + x], 1.f - p.score);
                            }
                        }
                    }
                }
                if (!first) inst_all << ",";
                first = false;
                inst_all << "{\"classId\":" << cid << ",\"score\":" << p.score
                         << ",\"x\":" << p.x1 << ",\"y\":" << p.y1
                         << ",\"w\":" << (p.x2 - p.x1) << ",\"h\":" << (p.y2 - p.y1) << "}";
            }
            inst_all << "]";
        }
        inst_all << "]";
        auto t1 = std::chrono::steady_clock::now();
        double ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        std::ostringstream os;
        os << "{\"ok\":true,\"elapsedMs\":" << ms
           << ",\"device\":\"" << json_escape(device_name(choice.device))
           << "\",\"architecture\":\"" << json_escape(architecture)
           << "\",\"numClasses\":" << num_classes
           << ",\"fp16\":false,\"engine\":\"torchscript\",\"instances\":" << inst_all.str()
           << ",\"note\":\"YOLO11-seg 已把個體 mask 寫入既有分割機率圖，後續連通元件可產出個體 rect 與缺陷 rect。CPU 使用 float32。\"}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("LibTorch YOLO 分割推理失敗：") + ex.what();
        return result;
    }
}

EngineResult benchmark_yolo_speed(const std::string& config_json) {
    EngineResult result;
    try {
        std::string err;
        Json js = Json::parse(config_json, err);
        if (!err.empty()) { result.code = 2; result.error = "YOLO 速度預估 JSON 無法解析：" + err; return result; }
        std::string weights = js.get_string("weights");
        const std::string architecture = js.get_string("architecture");
        if (weights.empty()) {
            weights = path_to_utf8(utf8_to_path(default_yolo_dir()) / (architecture + ".infer.torchscript.pt"));
        }
        if (weights.empty() || !fs::exists(utf8_to_path(weights))) {
            result.code = 2;
            result.error = "YOLO 速度預估需要已轉換的 TorchScript 權重。缺權重時不會假裝量測。";
            return result;
        }
        const int channels = js.get_int("channels", 3);
        const int warmup = std::clamp(js.get_int("warmupRuns", 1), 1, 10);
        const int runs = std::clamp(js.get_int("runs", 3), 1, 30);
        std::string raw_device = js.has("device") ? js.get_string("device", "auto") : js.get_string("deviceMode", "auto");
        auto dc = resolve_device(raw_device, raw_device != "cpu" && raw_device != "CPU", false, js.get_int("cpuThreads", 0));
        if (!dc.ok) { result.code = 2; result.error = dc.error; return result; }
        auto module = load_infer_graph_with_weights(weights, architecture, dc.device);
        if (channels <= 1 && first_conv_in_channels(module) > 1) convert_first_conv_to_gray(module);
        module.eval();
        torch::NoGradGuard ng;
        auto input = torch::rand({1, channels, kImgsz, kImgsz}).to(dc.device);
        for (int i = 0; i < warmup; ++i) forward_yolo(module, input);
        std::vector<double> times;
        for (int i = 0; i < runs; ++i) {
            auto t0 = std::chrono::steady_clock::now();
            forward_yolo(module, input);
            auto t1 = std::chrono::steady_clock::now();
            times.push_back(std::chrono::duration<double, std::milli>(t1 - t0).count());
        }
        std::sort(times.begin(), times.end());
        double median = times[times.size() / 2];
        std::ostringstream os;
        os << "{\"ok\":true,\"module\":\"" << json_escape(js.get_string("module", "detection"))
           << "\",\"architecture\":\"" << json_escape(architecture)
           << "\",\"actualDevice\":\"" << json_escape(dc.resolved)
           << "\",\"medianMs\":" << median << ",\"minMs\":" << times.front()
           << ",\"fps\":" << (median > 1e-9 ? 1000.0 / median : 0.0)
           << ",\"inputWidth\":" << kImgsz << ",\"inputHeight\":" << kImgsz
           << ",\"channels\":" << channels << ",\"engine\":\"torchscript\"}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("YOLO 速度預估失敗：") + ex.what();
        return result;
    }
}

void prepare_yolo_bn_eval_device(const torch::Device& device) {
    // BN 檢查要比的是「推論是否仍用當批統計」，不是 cuDNN 為不同 batch 挑不同核心造成的浮點差。
    // 關閉 benchmark／TF32，並要求決定性演算法，避免把核心差異誤判成 BN 沒凍結。
    if (!device.is_cuda()) return;
#if VZ_LIBTORCH_HAS_CUDA
    try { at::globalContext().setBenchmarkCuDNN(false); } catch (...) {}
    try { at::globalContext().setDeterministicCuDNN(true); } catch (...) {}
    try { at::globalContext().setAllowTF32CuBLAS(false); } catch (...) {}
    try { at::globalContext().setAllowTF32CuDNN(false); } catch (...) {}
    try { at::globalContext().setDeterministicAlgorithms(true, false); } catch (...) {}
#endif
}

EngineResult run_yolo_bn_eval_test(const std::string& dir, const std::string& device) {
    EngineResult result;
    fs::create_directories(utf8_to_path(dir));
    const std::string models = default_yolo_dir();
    const std::string train_ts = path_to_utf8(utf8_to_path(models) / "Yolo11n.train.torchscript.pt");
    const std::string infer_ts = path_to_utf8(utf8_to_path(models) / "Yolo11n.infer.torchscript.pt");
    if (!fs::exists(utf8_to_path(train_ts)) || !fs::exists(utf8_to_path(infer_ts))) {
        result.code = 2;
        result.error = "YOLO BatchNorm 測試需要已轉換的 Yolo11n TorchScript。請先執行 tools/convert_yolo_torchscript.py --variant n。";
        return result;
    }

    const int W = 96, H = 96;
    std::vector<uint8_t> img(W * H * 3, 0);
    for (int y = 24; y < 72; ++y)
        for (int x = 24; x < 72; ++x) {
            img[(y * W + x) * 3 + 0] = 255;
            img[(y * W + x) * 3 + 1] = 255;
            img[(y * W + x) * 3 + 2] = 255;
        }
    auto img_path = path_to_utf8(utf8_to_path(dir) / "yolo-bn.rgb");
    { std::ofstream f(utf8_to_path(img_path), std::ios::binary); f.write(reinterpret_cast<char*>(img.data()), static_cast<std::streamsize>(img.size())); }
    std::ostringstream samples;
    samples << "{\"samples\":[{\"width\":" << W << ",\"height\":" << H
            << ",\"channels\":3,\"imagePath\":\"" << json_escape(img_path)
            << "\",\"boxes\":[{\"classId\":1,\"x\":24,\"y\":24,\"w\":48,\"h\":48}]}]}";
    auto weights = path_to_utf8(utf8_to_path(dir) / "model.vzdet.pt");
    std::ostringstream cfg;
    cfg << "{\"architecture\":\"Yolo11n\",\"channelMode\":\"Color\",\"epochs\":3,\"batchSize\":1,"
        << "\"numClasses\":1,\"inputWidth\":640,\"inputHeight\":640,\"deviceMode\":\"" << json_escape(device)
        << "\",\"cpuThreads\":0,\"learningRate\":0.002,\"yoloWeights\":\"" << json_escape(train_ts)
        << "\",\"weightsOut\":\"" << json_escape(weights)
        << "\",\"optimizerOut\":\"" << json_escape(path_to_utf8(utf8_to_path(dir) / "optim.vzdet.pt"))
        << "\",\"mosaic\":false,\"geometry\":{\"flipHorizontal\":false,\"scale\":false}}";
    auto trained = train_yolo_detect(cfg.str(), samples.str(), dir, nullptr, nullptr, nullptr);
    if (trained.code != 0) return trained;

    auto choice = resolve_device(device, device != "cpu", false, 0);
    if (!choice.ok) { result.code = 1; result.error = choice.error; return result; }
    prepare_yolo_bn_eval_device(choice.device);
    auto module = load_infer_graph_with_weights(weights, "Yolo11n", choice.device);
    module.eval();
    YoloSample s;
    s.width = W; s.height = H; s.channels = 3; s.image = img;
    torch::Tensor chw;
    letterbox_nchw(s, kImgsz, kImgsz, chw);
    auto input1 = chw.unsqueeze(0).to(choice.device).to(torch::kFloat32);
    auto input2 = torch::cat({input1, input1}, 0);
    // 另做一張內容不同的圖。若 BN 仍用當批統計，同一張圖放進「兩張不同圖」的 batch 後輸出會明顯改變；
    // 只複製同一張圖做成 batch=2 時，當批平均幾乎不變，抓不到真正的 BN 問題。
    std::vector<uint8_t> img_b = img;
    for (int y = 8; y < 40; ++y)
        for (int x = 8; x < 40; ++x) {
            img_b[(y * W + x) * 3 + 0] = 30;
            img_b[(y * W + x) * 3 + 1] = 180;
            img_b[(y * W + x) * 3 + 2] = 40;
        }
    YoloSample sb;
    sb.width = W; sb.height = H; sb.channels = 3; sb.image = img_b;
    torch::Tensor chw_b;
    letterbox_nchw(sb, kImgsz, kImgsz, chw_b);
    auto input_b = chw_b.unsqueeze(0).to(choice.device).to(torch::kFloat32);
    auto input_mix = torch::cat({input1, input_b}, 0);
    torch::NoGradGuard ng;
    auto before = snapshot_running_mean(module);
    auto y1 = forward_yolo(module, input1);
    auto y1b = forward_yolo(module, input1);
    auto y2 = forward_yolo(module, input2);
    auto ymix = forward_yolo(module, input_mix);
    const double rm_delta = max_running_mean_delta(before, module);
    const double score_diff = (y1.scores - y2.scores.narrow(0, 0, 1)).abs().max().item<double>();
    const double box_diff = (y1.boxes - y2.boxes.narrow(0, 0, 1)).abs().max().item<double>();
    const double repeat_diff = (y1.scores - y1b.scores).abs().max().item<double>();
    const double mix_score = (y1.scores - ymix.scores.narrow(0, 0, 1)).abs().max().item<double>();
    const double mix_box = (y1.boxes - ymix.boxes.narrow(0, 0, 1)).abs().max().item<double>();
    const double logit_diff = std::max(score_diff, box_diff);
    const double mix_diff = std::max(mix_score, mix_box);
    // running_mean 被改寫就是 BN 仍在 training，CPU／GPU 都直接失敗，不靠放寬門檻掩蓋。
    if (!(rm_delta <= 0.0)) {
        result.code = 4;
        result.error = "YOLO 推論後 running_mean 被改寫，BatchNorm 仍停留在 training 行為。";
        return result;
    }
    // CPU 維持 1e-3。CUDA 上即使 BN 已凍結，batch=1 與 batch=2 仍可能因 cuDNN 為不同 N 選擇不同 FP32 核心，
    // 累積到略高於 1e-3。RTX 2080 Ti 是 Turing，沒有 TF32。這裡用 5e-3：仍遠小於 BN 用當批統計時
    // 「不同內容混 batch」會出現的差距（通常遠大於 1e-2），又不會把合理的核心差異誤判成 BN 失敗。
    const double tol = choice.device.is_cuda() ? 5e-3 : 1e-3;
    if (!(repeat_diff < tol)) {
        result.code = 4;
        result.error = "YOLO 同一輸入重跑的 logits 差超過容許值，推論不穩定。repeatDiff=" + std::to_string(repeat_diff);
        return result;
    }
    if (!(logit_diff < tol) || !(mix_diff < tol)) {
        result.code = 4;
        result.error = "YOLO batch 1 與 batch 2 的 logits 差超過容許值，BatchNorm 仍在用當批統計。logitDiff=" +
                       std::to_string(logit_diff) + " mixDiff=" + std::to_string(mix_diff);
        return result;
    }
    std::ostringstream os;
    os << "{\"ok\":true,\"epochs\":3,\"batch1vsBatch2LogitDiff\":" << logit_diff
       << ",\"scoreDiff\":" << score_diff << ",\"boxDiff\":" << box_diff
       << ",\"repeatDiff\":" << repeat_diff
       << ",\"mixedBatchLogitDiff\":" << mix_diff
       << ",\"logitTolerance\":" << tol
       << ",\"runningMeanDelta\":" << rm_delta
       << ",\"runningMeanCount\":" << before.size()
       << ",\"device\":\"" << json_escape(device_name(choice.device)) << "\"}";
    result.json = os.str();
    result.code = 0;
    return result;
}

EngineResult run_yolo_self_test(const std::string& work_dir) {
    EngineResult result;
    try {
        std::string dir = work_dir;
        std::string device = "cpu";
        bool bn_only = false;
        if (!work_dir.empty() && work_dir.front() == '{') {
            std::string err;
            Json js = Json::parse(work_dir, err);
            dir = js.get_string("workDir", work_dir);
            device = js.get_string("device", "cpu");
            bn_only = js.get_bool("bnEval", false);
        }
        fs::create_directories(utf8_to_path(dir));
        if (bn_only) return run_yolo_bn_eval_test(dir, device);
        const std::string models = default_yolo_dir();
        const std::string train_ts = path_to_utf8(utf8_to_path(models) / "Yolo11n.train.torchscript.pt");
        const std::string infer_ts = path_to_utf8(utf8_to_path(models) / "Yolo11n.infer.torchscript.pt");
        const std::string seg_train = path_to_utf8(utf8_to_path(models) / "Yolo11nSeg.train.torchscript.pt");
        if (!fs::exists(utf8_to_path(train_ts)) || !fs::exists(utf8_to_path(infer_ts))) {
            result.code = 2;
            result.error = "YOLO 自我測試需要已轉換的 Yolo11n TorchScript。請先執行 tools/convert_yolo_torchscript.py --variant n。";
            return result;
        }

        const int W = 96, H = 96;
        std::vector<uint8_t> img(W * H * 3, 0);
        for (int y = 24; y < 72; ++y)
            for (int x = 24; x < 72; ++x) {
                img[(y * W + x) * 3 + 0] = 255;
                img[(y * W + x) * 3 + 1] = 255;
                img[(y * W + x) * 3 + 2] = 255;
            }
        auto img_path = path_to_utf8(utf8_to_path(dir) / "yolo-syn.rgb");
        { std::ofstream f(utf8_to_path(img_path), std::ios::binary); f.write(reinterpret_cast<char*>(img.data()), static_cast<std::streamsize>(img.size())); }
        std::ostringstream samples;
        samples << "{\"samples\":[{\"width\":" << W << ",\"height\":" << H
                << ",\"channels\":3,\"imagePath\":\"" << json_escape(img_path)
                << "\",\"boxes\":[{\"classId\":1,\"x\":24,\"y\":24,\"w\":48,\"h\":48}]}]}";
        std::ostringstream cfg;
        cfg << "{\"architecture\":\"Yolo11n\",\"channelMode\":\"Color\",\"epochs\":24,\"batchSize\":1,"
            << "\"numClasses\":1,\"inputWidth\":640,\"inputHeight\":640,\"deviceMode\":\"" << json_escape(device)
            << "\",\"cpuThreads\":0,\"learningRate\":0.002,\"yoloWeights\":\"" << json_escape(train_ts)
            << "\",\"weightsOut\":\"" << json_escape(path_to_utf8(utf8_to_path(dir) / "model.vzdet.pt"))
            << "\",\"optimizerOut\":\"" << json_escape(path_to_utf8(utf8_to_path(dir) / "optim.vzdet.pt"))
            << "\",\"mosaic\":false,\"geometry\":{\"flipHorizontal\":true,\"flipVertical\":true,\"scale\":true},"
            << "\"gradCheck\":true}";
        auto grad = train_yolo_detect(cfg.str(), samples.str(), dir, nullptr, nullptr, nullptr);
        if (grad.code != 0) return grad;
        if (grad.json.find("\"allNonzero\":true") == std::string::npos) {
            result.code = 4;
            result.error = "YOLO 梯度檢查失敗：分類頭梯度為零。";
            result.json = grad.json;
            return result;
        }

        std::string train_cfg = cfg.str();
        auto pos = train_cfg.find("\"gradCheck\":true");
        if (pos != std::string::npos) train_cfg.replace(pos, 16, "\"gradCheck\":false");
        auto trained = train_yolo_detect(train_cfg, samples.str(), dir, nullptr, nullptr, nullptr);
        if (trained.code != 0) return trained;
        double first_loss = 0, last_loss = 0;
        {
            std::string err;
            Json js = Json::parse(trained.json, err);
            last_loss = js.get_number("lastLoss", 0);
            if (js.has("curves") && js.get("curves").type == Json::Type::Array && !js.get("curves").a.empty()) {
                first_loss = js.get("curves").a.front().get_number("loss", 0);
                last_loss = js.get("curves").a.back().get_number("loss", last_loss);
            }
        }
        if (!(last_loss < first_loss)) {
            result.code = 4;
            result.error = "YOLO 合成資料訓練 loss 沒有下降。";
            result.json = trained.json;
            return result;
        }

        auto weights = path_to_utf8(utf8_to_path(dir) / "model.vzdet.pt");
        std::ostringstream icfg;
        icfg << "{\"weights\":\"" << json_escape(weights)
             << "\",\"architecture\":\"Yolo11n\",\"channelMode\":\"Color\",\"numClasses\":1,"
             << "\"deviceMode\":\"cpu\",\"scoreFloor\":0.01}";
        auto inf3 = infer_yolo_detect(icfg.str(), img.data(), W, H, 3);
        if (inf3.code != 0) return inf3;
        std::vector<uint8_t> gray(W * H, 0);
        for (int i = 0; i < W * H; ++i) gray[i] = img[i * 3];
        std::ostringstream icfg1;
        icfg1 << "{\"weights\":\"" << json_escape(weights)
              << "\",\"architecture\":\"Yolo11n\",\"channelMode\":\"Gray\",\"numClasses\":1,"
              << "\"deviceMode\":\"cpu\",\"scoreFloor\":0.01}";
        auto inf1 = infer_yolo_detect(icfg1.str(), gray.data(), W, H, 1);
        if (inf1.code != 0) return inf1;

        auto bn = run_yolo_bn_eval_test(path_to_utf8(utf8_to_path(dir) / "bn-eval"), device);
        if (bn.code != 0) return bn;

        std::ostringstream bcfg;
        bcfg << "{\"architecture\":\"Yolo11n\",\"weights\":\"" << json_escape(infer_ts)
             << "\",\"channels\":3,\"device\":\"cpu\",\"warmupRuns\":1,\"runs\":3,\"module\":\"detection\"}";
        auto bench = benchmark_yolo_speed(bcfg.str());
        if (bench.code != 0) return bench;

        std::string seg_note = "未跑分割自我測試（缺少 Yolo11nSeg TorchScript）。";
        double seg_first = 0, seg_last = 0;
        if (fs::exists(utf8_to_path(seg_train))) {
            std::vector<uint16_t> label(W * H, 0);
            for (int y = 28; y < 68; ++y)
                for (int x = 28; x < 68; ++x)
                    if ((x - 48) * (x - 48) + (y - 48) * (y - 48) <= 18 * 18) label[y * W + x] = 1;
            auto lbl_path = path_to_utf8(utf8_to_path(dir) / "yolo-syn.lbl");
            {
                std::ofstream f(utf8_to_path(lbl_path), std::ios::binary);
                for (auto v : label) {
                    char b0 = static_cast<char>(v & 0xFF), b1 = static_cast<char>(v >> 8);
                    f.write(&b0, 1);
                    f.write(&b1, 1);
                }
            }
            std::ostringstream ss;
            ss << "{\"samples\":[{\"width\":" << W << ",\"height\":" << H
               << ",\"channels\":3,\"imagePath\":\"" << json_escape(img_path)
               << "\",\"labelPath\":\"" << json_escape(lbl_path) << "\"}]}";
            std::ostringstream scfg;
            scfg << "{\"architecture\":\"Yolo11nSeg\",\"channelMode\":\"Color\",\"epochs\":16,\"batchSize\":1,"
                 << "\"numClasses\":2,\"deviceMode\":\"cpu\",\"learningRate\":0.002,\"mosaic\":false,"
                 << "\"yoloWeights\":\"" << json_escape(seg_train)
                 << "\",\"weightsOut\":\"" << json_escape(path_to_utf8(utf8_to_path(dir) / "model.vzseg.pt"))
                 << "\",\"geometry\":{\"flipHorizontal\":true,\"scale\":true}}";
            auto seg_trained = train_yolo_seg(scfg.str(), ss.str(), dir, nullptr, nullptr, nullptr);
            if (seg_trained.code != 0) return seg_trained;
            std::string err;
            Json js = Json::parse(seg_trained.json, err);
            if (js.has("curves") && js.get("curves").type == Json::Type::Array && !js.get("curves").a.empty()) {
                seg_first = js.get("curves").a.front().get_number("loss", 0);
                seg_last = js.get("curves").a.back().get_number("loss", 0);
            }
            std::vector<float> prob(2 * W * H, 0.f);
            std::ostringstream sicfg;
            sicfg << "{\"weights\":\"" << json_escape(path_to_utf8(utf8_to_path(dir) / "model.vzseg.pt"))
                  << "\",\"architecture\":\"Yolo11nSeg\",\"channelMode\":\"Color\",\"numClasses\":2,"
                  << "\"deviceMode\":\"cpu\",\"pixelThreshold\":0.05}";
            auto sinf = infer_yolo_seg_batch(sicfg.str(), img.data(), 1, W, H, 3, prob.data(), static_cast<int>(prob.size()));
            if (sinf.code != 0) return sinf;
            std::ostringstream s1;
            s1 << "{\"weights\":\"" << json_escape(path_to_utf8(utf8_to_path(dir) / "model.vzseg.pt"))
               << "\",\"architecture\":\"Yolo11nSeg\",\"channelMode\":\"Gray\",\"numClasses\":2,"
               << "\"deviceMode\":\"cpu\",\"pixelThreshold\":0.05}";
            auto sinf1 = infer_yolo_seg_batch(s1.str(), gray.data(), 1, W, H, 1, prob.data(), static_cast<int>(prob.size()));
            if (sinf1.code != 0) return sinf1;
            seg_note = "分割合成訓練與 1／3 通道推論完成。";
        }

        std::ostringstream os;
        os << "{\"ok\":true,\"grad\":" << grad.json
           << ",\"firstLoss\":" << first_loss << ",\"lastLoss\":" << last_loss
           << ",\"infer3\":" << inf3.json << ",\"infer1\":" << inf1.json
           << ",\"cpuTiming\":" << bench.json
           << ",\"bnEval\":" << bn.json
           << ",\"segFirstLoss\":" << seg_first << ",\"segLastLoss\":" << seg_last
           << ",\"note\":\"" << json_escape(seg_note) << "\"}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("YOLO 自我測試失敗：") + ex.what();
        return result;
    }
}

}  // namespace vz
