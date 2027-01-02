#include "vz_detr_seg_torch.h"

#include "vz_jit_device.h"
#include "vz_json.h"
#include "vz_torch_runtime.h"
#include "vz_utf8_path.h"

#include <torch/script.h>
#include <torch/torch.h>
#include <torch/csrc/jit/frontend/tracer.h>
#if VZ_LIBTORCH_HAS_CUDA
#include <torch/cuda.h>
#endif

#ifndef VZ_LIBTORCH_HAS_CUDA
#define VZ_LIBTORCH_HAS_CUDA 0
#endif

#include <algorithm>
#include <cctype>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <sstream>
#include <stdexcept>
#include <string>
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

struct SegInstance {
    int class_id = 1;
    float score = 0;
    float x = 0, y = 0, w = 0, h = 0;
    int mask_w = 0, mask_h = 0;
    std::vector<uint8_t> mask;
};

struct SegOutputs {
    torch::Tensor logits;
    torch::Tensor boxes;
    torch::Tensor masks;
};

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

int default_input_size_for(const std::string& architecture) {
    const std::string a = compact_arch(architecture);
    if (a.find("2xlarge") != std::string::npos || a.find("xxlarge") != std::string::npos) return 768;
    if (a.find("xlarge") != std::string::npos) return 624;
    if (a.find("large") != std::string::npos) return 504;
    if (a.find("medium") != std::string::npos) return 432;
    if (a.find("small") != std::string::npos) return 384;
    return 312;
}

std::string default_detr_dir() {
    // 測試可用 VZ_RFDETR_SEG_MODELS_DIR 指向真正的權重目錄，不受隔離暫存目錄影響。
    if (const char* env = std::getenv("VZ_RFDETR_SEG_MODELS_DIR")) {
        if (env[0]) return env;
    }
    if (const char* env = std::getenv("VZ_DETR_MODELS_DIR")) {
        if (env[0]) return env;
    }
#ifdef _WIN32
    if (const char* local = std::getenv("LOCALAPPDATA")) {
        if (local[0]) return std::string(local) + "\\VzAiStudio\\models\\detr";
    }
#endif
    if (const char* home = std::getenv("HOME")) {
        if (home[0]) return std::string(home) + "/.local/share/VzAiStudio/models/detr";
    }
    return "models/detr";
}

torch::jit::script::Module load_module(const std::string& path, const torch::Device& device) {
    if (path.empty() || !fs::exists(utf8_to_path(path))) {
        throw std::runtime_error("找不到 RF-DETR-Seg TorchScript 權重：" + path);
    }
    std::ifstream in(utf8_to_path(path), std::ios::binary);
    if (!in) throw std::runtime_error("無法開啟 RF-DETR-Seg TorchScript 權重：" + path);
    auto module = torch::jit::load(in, device);
    // 沿用既有裝置常數改寫，不改 vz_jit_device.cpp。
    move_script_module_to_device(module, device);
    module.eval();
    return module;
}

void save_module(torch::jit::script::Module& module, const std::string& path) {
    std::ofstream out(utf8_to_path(path), std::ios::binary);
    if (!out) throw std::runtime_error("無法寫入 RF-DETR-Seg 權重：" + path);
    module.save(out);
}

std::mutex g_rfseg_cache_mutex;

struct RfSegCacheEntry {
    std::string key;
    // 行程生命期常駐，避免 Windows 結束時靜態解構 CUDA Module。
    torch::jit::script::Module* module = nullptr;
    int hardcoded_after = -1;
};

std::vector<RfSegCacheEntry>& rfseg_cache_storage() {
    static auto* cache = new std::vector<RfSegCacheEntry>();
    return *cache;
}

std::string rfseg_cache_key(const std::string& weights, const torch::Device& device) {
    std::error_code ec;
    auto wpath = utf8_to_path(weights);
    auto fsize = fs::file_size(wpath, ec);
    auto fmtime = fs::last_write_time(wpath, ec).time_since_epoch().count();
    std::ostringstream ks;
    ks << weights << "|" << fsize << "|" << fmtime << "|" << device_name(device);
    return ks.str();
}

struct CachedSegModule {
    torch::jit::script::Module module;
    bool cache_hit = false;
    double load_ms = 0;
    double warmup_ms = 0;
    int hardcoded_after = -1;
};

void warmup_module(torch::jit::script::Module& module, const torch::Device& device, int input_w, int input_h) {
    c10::InferenceMode guard;
    auto dummy = torch::zeros({1, 3, std::max(32, input_h), std::max(32, input_w)},
                              torch::TensorOptions().dtype(torch::kFloat32).device(device));
    module.forward({dummy});
#if VZ_LIBTORCH_HAS_CUDA
    if (device.is_cuda()) torch::cuda::synchronize();
#endif
}

CachedSegModule acquire_cached_module(
    const std::string& weights,
    const torch::Device& device,
    int input_w,
    int input_h) {
    CachedSegModule out;
    const auto t0 = std::chrono::steady_clock::now();
    const std::string key = rfseg_cache_key(weights, device);
    std::lock_guard<std::mutex> lock(g_rfseg_cache_mutex);
    auto& cache = rfseg_cache_storage();
    for (auto& entry : cache) {
        if (entry.module && entry.key == key) {
            // 快取命中時模型已在目標裝置，不再重跑整圖裝置改寫。
            out.module = *entry.module;
            out.cache_hit = true;
            out.hardcoded_after = entry.hardcoded_after;
            out.load_ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
            return out;
        }
    }
    const auto t_load0 = std::chrono::steady_clock::now();
    auto module = load_module(weights, device);
    const int leftover = count_hardcoded_device_constants(module);
    if (leftover != 0) {
        throw std::runtime_error("RF-DETR-Seg 載入後仍有 " + std::to_string(leftover) +
                                 " 處寫死的 device 常數，已拒絕推論。");
    }
    // RF-DETR-Seg 的 Joiner 等子模組在 optimize_for_inference 後會找不到 forward，
    // 而且該呼叫不一定丟例外。這裡保留原始推論圖，不做 freeze／optimize。
    module.eval();
    out.load_ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t_load0).count();
    const auto t_warm0 = std::chrono::steady_clock::now();
    warmup_module(module, device, input_w, input_h);
    out.warmup_ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t_warm0).count();

    RfSegCacheEntry entry;
    entry.key = key;
    entry.module = new torch::jit::script::Module(std::move(module));
    entry.hardcoded_after = leftover;
    cache.push_back(entry);
    // 同時保留 CPU 與 CUDA；超過 4 份時淘汰最舊的一份，但不在這裡解構 CUDA 模組。
    if (cache.size() > 4) cache.erase(cache.begin());
    out.module = *entry.module;
    out.cache_hit = false;
    out.hardcoded_after = leftover;
    return out;
}

void invalidate_rfseg_cache() {
    std::lock_guard<std::mutex> lock(g_rfseg_cache_mutex);
    rfseg_cache_storage().clear();
}

std::string resolve_infer_weights(const Json& cfgj, const std::string& architecture) {
    const std::string weights = cfgj.get_string("weights");
    if (!weights.empty() && fs::exists(utf8_to_path(weights))) return weights;
    const std::string hint = cfgj.get_string("detrWeights", cfgj.get_string("yoloWeights"));
    if (!hint.empty() && fs::exists(utf8_to_path(hint))) {
        if (hint.find(".train.torchscript.") != std::string::npos) {
            std::string swapped = hint;
            auto pos = swapped.find(".train.torchscript.");
            swapped.replace(pos, 18, ".infer.torchscript.");
            if (fs::exists(utf8_to_path(swapped))) return swapped;
        }
        return hint;
    }
    if (!architecture.empty()) {
        auto p = utf8_to_path(default_detr_dir()) / (architecture + ".infer.torchscript.pt");
        if (fs::exists(p)) return path_to_utf8(p);
    }
    return weights;
}

std::string read_text_file(const fs::path& path) {
    std::ifstream in(path, std::ios::binary);
    if (!in) return {};
    return std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
}

int read_cpu_speed_input_size(const fs::path& weights_path) {
    auto json_path = weights_path;
    json_path.replace_extension(".json");
    if (!fs::exists(json_path)) return 0;
    std::string err;
    Json js = Json::parse(read_text_file(json_path), err);
    if (!err.empty()) return 0;
    const int size = js.get_int("inputSize", 0);
    return size >= 32 ? size : 0;
}

fs::path cpu_speed_weights_beside(const fs::path& weights_path, const std::string& architecture) {
    const auto dir = weights_path.parent_path();
    auto beside = dir / (weights_path.stem().string() + ".cpu.pt");
    if (fs::exists(beside)) return beside;
    if (!architecture.empty()) {
        auto named = dir / (architecture + ".cpu.infer.torchscript.pt");
        if (fs::exists(named)) return named;
    }
    return {};
}

struct ResolvedSegWeights {
    std::string path;
    int input_w = 0;
    int input_h = 0;
    bool cpu_speed = false;
};

ResolvedSegWeights resolve_runtime_weights(
    const std::string& base_weights,
    const std::string& architecture,
    int input_w,
    int input_h,
    bool cpu) {
    ResolvedSegWeights out;
    out.path = base_weights;
    out.input_w = input_w;
    out.input_h = input_h;
    if (!cpu || base_weights.empty()) return out;
    // 只採用與這份權重放在一起的 CPU 加速檔，避免自我測試的合成權重誤用官方加速模型。
    fs::path cpu_path = cpu_speed_weights_beside(utf8_to_path(base_weights), architecture);
    if (cpu_path.empty()) return out;
    const int cpu_size = read_cpu_speed_input_size(cpu_path);
    if (cpu_size < 32) return out;
    out.path = path_to_utf8(cpu_path);
    out.input_w = cpu_size;
    out.input_h = cpu_size;
    out.cpu_speed = true;
    return out;
}

void copy_cpu_speed_weights(const std::string& source_infer, const std::string& architecture, const std::string& output_dir) {
    fs::path src = cpu_speed_weights_beside(utf8_to_path(source_infer), architecture);
    if (src.empty() && !architecture.empty()) {
        auto source_dir = utf8_to_path(source_infer).parent_path();
        auto models_dir = utf8_to_path(default_detr_dir());
        if (source_dir == models_dir) {
            auto fallback = models_dir / (architecture + ".cpu.infer.torchscript.pt");
            if (fs::exists(fallback)) src = fallback;
        }
    }
    if (src.empty()) return;
    auto src_json = src;
    src_json.replace_extension(".json");
    if (!fs::exists(src_json) || read_cpu_speed_input_size(src) < 32) return;
    const auto dest = utf8_to_path(output_dir) / "model.vzseg.cpu.pt";
    auto dest_json = dest;
    dest_json.replace_extension(".json");
    fs::copy_file(src, dest, fs::copy_options::overwrite_existing);
    fs::copy_file(src_json, dest_json, fs::copy_options::overwrite_existing);
}

/// 1 通道灰階複製成 3 通道；彩色維持 3 通道。RF-DETR-Seg 預訓練骨幹吃 3 通道 [0,1] 影像。
void prepare_rgb(
    const unsigned char* image,
    int width,
    int height,
    int channels,
    const std::string& channel_mode,
    std::vector<uint8_t>& rgb) {
    rgb.assign(static_cast<size_t>(width) * height * 3, 0);
    const bool want_gray = channel_mode == "Gray" || channel_mode == "Grayscale" || channels == 1;
    if (channels == 1) {
        for (int i = 0; i < width * height; ++i) {
            const uint8_t v = image[i];
            rgb[i * 3 + 0] = v;
            rgb[i * 3 + 1] = v;
            rgb[i * 3 + 2] = v;
        }
        return;
    }
    if (want_gray) {
        for (int i = 0; i < width * height; ++i) {
            const int r = image[i * 3 + 0];
            const int g = image[i * 3 + 1];
            const int b = image[i * 3 + 2];
            const uint8_t v = static_cast<uint8_t>((r * 77 + g * 150 + b * 29) >> 8);
            rgb[i * 3 + 0] = v;
            rgb[i * 3 + 1] = v;
            rgb[i * 3 + 2] = v;
        }
        return;
    }
    std::memcpy(rgb.data(), image, static_cast<size_t>(width) * height * 3);
}

torch::Tensor rgb_to_nchw(const std::vector<uint8_t>& rgb, int width, int height, int dw, int dh) {
    auto t = torch::from_blob(
                 const_cast<uint8_t*>(rgb.data()),
                 {height, width, 3},
                 torch::kUInt8)
                 .clone();
    t = t.permute({2, 0, 1}).to(torch::kFloat32).div(255.0).unsqueeze(0);
    if (height != dh || width != dw) {
        t = torch::nn::functional::interpolate(
            t,
            torch::nn::functional::InterpolateFuncOptions()
                .size(std::vector<int64_t>{dh, dw})
                .mode(torch::kBilinear)
                .align_corners(false));
    }
    return t;
}

SegOutputs parse_seg_outputs(const torch::jit::IValue& out) {
    if (!out.isTuple()) throw std::runtime_error("RF-DETR-Seg TorchScript 輸出不是張量元組。");
    auto tup = out.toTuple();
    const auto n = tup->elements().size();
    if (n < 3) throw std::runtime_error("RF-DETR-Seg TorchScript 輸出缺少 logits、boxes 或 masks。");
    SegOutputs parsed;
    parsed.logits = tup->elements()[0].toTensor();
    parsed.boxes = tup->elements()[1].toTensor();
    parsed.masks = tup->elements()[2].toTensor();
    return parsed;
}

SegOutputs forward_seg(torch::jit::script::Module& module, const torch::Tensor& input) {
    return parse_seg_outputs(module.forward({input}));
}

torch::Tensor normalize_masks(torch::Tensor masks) {
    if (masks.dim() == 5 && masks.size(2) == 1) masks = masks.squeeze(2);
    if (masks.dim() != 4) throw std::runtime_error("RF-DETR-Seg masks 維度必須是 [B,Q,H,W]。");
    return masks;
}

/// 把模型解析度上的遮罩 logits 還原成原圖尺寸二值遮罩。
void decode_mask_to_image(
    const torch::Tensor& mask_logits_hw,
    int orig_w,
    int orig_h,
    float x0,
    float y0,
    float x1,
    float y1,
    std::vector<uint8_t>& mask) {
    auto m = mask_logits_hw.to(torch::kCPU).to(torch::kFloat32).contiguous();
    if (m.dim() != 2) throw std::runtime_error("單一實例遮罩必須是 [H,W]。");
    auto nchw = m.unsqueeze(0).unsqueeze(0);
    if (m.size(0) != orig_h || m.size(1) != orig_w) {
        nchw = torch::nn::functional::interpolate(
            nchw,
            torch::nn::functional::InterpolateFuncOptions()
                .size(std::vector<int64_t>{orig_h, orig_w})
                .mode(torch::kBilinear)
                .align_corners(false));
    }
    auto prob = nchw.sigmoid().squeeze(0).squeeze(0).contiguous();
    auto acc = prob.accessor<float, 2>();
    mask.assign(static_cast<size_t>(orig_w) * orig_h, 0);
    const int ix0 = std::clamp(static_cast<int>(std::floor(x0)), 0, orig_w - 1);
    const int iy0 = std::clamp(static_cast<int>(std::floor(y0)), 0, orig_h - 1);
    const int ix1 = std::clamp(static_cast<int>(std::ceil(x1)), ix0 + 1, orig_w);
    const int iy1 = std::clamp(static_cast<int>(std::ceil(y1)), iy0 + 1, orig_h);
    for (int y = iy0; y < iy1; ++y) {
        for (int x = ix0; x < ix1; ++x) {
            if (acc[y][x] >= 0.5f) mask[static_cast<size_t>(y) * orig_w + x] = 1;
        }
    }
}

void map_box_to_image(
    float cx, float cy, float bw, float bh,
    int width, int height,
    float& x0, float& y0, float& x1, float& y1) {
    // RF-DETR 以正方形拉伸對齊原圖，正規化 cxcywh 直接乘回原圖寬高。
    cx *= static_cast<float>(width);
    cy *= static_cast<float>(height);
    bw = std::max(1.f, bw * static_cast<float>(width));
    bh = std::max(1.f, bh * static_cast<float>(height));
    x0 = std::clamp(cx - bw * 0.5f, 0.f, std::max(0.f, static_cast<float>(width) - 1.f));
    y0 = std::clamp(cy - bh * 0.5f, 0.f, std::max(0.f, static_cast<float>(height) - 1.f));
    x1 = std::clamp(cx + bw * 0.5f, x0 + 1.f, static_cast<float>(width));
    y1 = std::clamp(cy + bh * 0.5f, y0 + 1.f, static_cast<float>(height));
}

/// 決定解碼要用幾個 logit 通道。
/// 微調後分類頭通道數應等於產品前景類別數；預訓練 COCO 權重通道數較多，必須掃完全部通道，不可默默截成前 N 個。
int resolve_decode_classes(int logit_channels, int fg_classes) {
    if (logit_channels <= 0) {
        throw std::runtime_error("RF-DETR-Seg logits 沒有類別通道。");
    }
    if (fg_classes <= 0) fg_classes = 1;
    if (logit_channels == fg_classes) return fg_classes;
    if (logit_channels > fg_classes) return logit_channels;
    throw std::runtime_error(
        "RF-DETR-Seg logits 通道數 " + std::to_string(logit_channels) +
        " 少於產品前景類別數 " + std::to_string(fg_classes) +
        "，已拒絕默默截斷。請確認權重是否已依節點類別數重建分類頭。");
}

std::vector<SegInstance> decode_instances(
    const SegOutputs& outs,
    int fg_classes,
    int width,
    int height,
    float score_floor) {
    auto logits = outs.logits.to(torch::kCPU).contiguous();
    auto boxes = outs.boxes.to(torch::kCPU).contiguous();
    auto masks = normalize_masks(outs.masks.to(torch::kCPU).contiguous());
    if (logits.dim() != 3 || boxes.dim() != 3) {
        throw std::runtime_error("RF-DETR-Seg logits／boxes 維度不正確。");
    }
    const int queries = static_cast<int>(logits.size(1));
    const int cls = resolve_decode_classes(static_cast<int>(logits.size(2)), fg_classes);
    auto scores = logits.sigmoid();
    auto sa = scores.accessor<float, 3>();
    auto ba = boxes.accessor<float, 3>();
    struct Selected {
        int q = 0;
        int class_id = 1;
        float score = 0;
        float x0 = 0, y0 = 0, x1 = 0, y1 = 0;
    };
    std::vector<Selected> selected;
    for (int q = 0; q < queries; ++q) {
        int best_c = 0;
        float best = sa[0][q][0];
        for (int c = 1; c < cls; ++c) {
            if (sa[0][q][c] > best) {
                best = sa[0][q][c];
                best_c = c;
            }
        }
        if (!std::isfinite(best) || best < score_floor) continue;
        Selected s;
        s.q = q;
        s.class_id = best_c + 1;
        s.score = best;
        map_box_to_image(ba[0][q][0], ba[0][q][1], ba[0][q][2], ba[0][q][3], width, height, s.x0, s.y0, s.x1, s.y1);
        selected.push_back(s);
    }
    std::vector<SegInstance> preds;
    if (selected.empty()) return preds;

    // 先篩選實例，再一次把少數遮罩放大回原圖，避免每個 query 各自 interpolate。
    std::vector<torch::Tensor> picked;
    picked.reserve(selected.size());
    for (const auto& s : selected) picked.push_back(masks[0][s.q]);
    auto stacked = torch::stack(picked).unsqueeze(1).to(torch::kFloat32);
    if (stacked.size(2) != height || stacked.size(3) != width) {
        stacked = torch::nn::functional::interpolate(
            stacked,
            torch::nn::functional::InterpolateFuncOptions()
                .size(std::vector<int64_t>{height, width})
                .mode(torch::kBilinear)
                .align_corners(false));
    }
    auto prob = stacked.sigmoid().contiguous();
    auto acc = prob.accessor<float, 4>();
    for (size_t i = 0; i < selected.size(); ++i) {
        const auto& s = selected[i];
        SegInstance inst;
        inst.class_id = s.class_id;
        inst.score = s.score;
        inst.x = s.x0;
        inst.y = s.y0;
        inst.w = s.x1 - s.x0;
        inst.h = s.y1 - s.y0;
        inst.mask_w = width;
        inst.mask_h = height;
        inst.mask.assign(static_cast<size_t>(width) * height, 0);
        const int ix0 = std::clamp(static_cast<int>(std::floor(s.x0)), 0, width - 1);
        const int iy0 = std::clamp(static_cast<int>(std::floor(s.y0)), 0, height - 1);
        const int ix1 = std::clamp(static_cast<int>(std::ceil(s.x1)), ix0 + 1, width);
        const int iy1 = std::clamp(static_cast<int>(std::ceil(s.y1)), iy0 + 1, height);
        for (int y = iy0; y < iy1; ++y) {
            for (int x = ix0; x < ix1; ++x) {
                if (acc[static_cast<int64_t>(i)][0][y][x] >= 0.5f)
                    inst.mask[static_cast<size_t>(y) * width + x] = 1;
            }
        }
        preds.push_back(std::move(inst));
    }
    return preds;
}

std::string encode_rle(const std::vector<uint8_t>& mask) {
    std::ostringstream os;
    os << "[";
    if (mask.empty()) {
        os << "]";
        return os.str();
    }
    uint8_t cur = 0;
    int run = 0;
    bool first = true;
    auto flush = [&](int n) {
        if (!first) os << ",";
        first = false;
        os << n;
    };
    for (uint8_t v : mask) {
        const uint8_t bit = v ? 1 : 0;
        if (run == 0) {
            if (bit != 0) flush(0);
            cur = bit;
            run = 1;
            continue;
        }
        if (bit == cur) {
            ++run;
        } else {
            flush(run);
            cur = bit;
            run = 1;
        }
    }
    flush(run);
    os << "]";
    return os.str();
}

void fuse_instances_to_probs(
    const std::vector<SegInstance>& preds,
    int num_classes,
    int width,
    int height,
    float* dst) {
    const int pixels = width * height;
    std::fill(dst, dst + static_cast<size_t>(num_classes) * pixels, 0.f);
    for (int i = 0; i < pixels; ++i) dst[i] = 1.f;
    for (const auto& p : preds) {
        const int cid = std::clamp(p.class_id, 1, std::max(1, num_classes - 1));
        for (int y = 0; y < height; ++y) {
            for (int x = 0; x < width; ++x) {
                if (!p.mask.empty() && p.mask[static_cast<size_t>(y) * width + x]) {
                    dst[cid * pixels + y * width + x] = std::max(dst[cid * pixels + y * width + x], p.score);
                    dst[y * width + x] = std::min(dst[y * width + x], 1.f - p.score);
                }
            }
        }
    }
}

std::string instances_json(const std::vector<SegInstance>& preds) {
    std::ostringstream os;
    os << "[";
    bool first = true;
    for (const auto& p : preds) {
        if (!first) os << ",";
        first = false;
        int area = 0;
        for (uint8_t v : p.mask) area += v ? 1 : 0;
        os << "{\"classId\":" << p.class_id << ",\"score\":" << p.score
           << ",\"x\":" << p.x << ",\"y\":" << p.y << ",\"w\":" << p.w << ",\"h\":" << p.h
           << ",\"maskWidth\":" << p.mask_w << ",\"maskHeight\":" << p.mask_h
           << ",\"maskArea\":" << area
           << ",\"maskRle\":" << encode_rle(p.mask) << "}";
    }
    os << "]";
    return os.str();
}

std::string fast_items_from_instances(
    const std::vector<std::vector<SegInstance>>& batch,
    int num_classes,
    int width,
    int height,
    float pixel_threshold,
    int min_defect_area) {
    std::ostringstream os;
    os << "[";
    for (size_t i = 0; i < batch.size(); ++i) {
        if (i) os << ",";
        std::vector<int> area(num_classes, 0);
        std::vector<float> max_score(num_classes, 0.f);
        std::vector<int> minx(num_classes, width), miny(num_classes, height), maxx(num_classes, -1), maxy(num_classes, -1);
        int total = 0;
        float img_max = 0.f;
        std::vector<uint8_t> occupied(static_cast<size_t>(width) * height, 0);
        for (const auto& p : batch[i]) {
            if (p.score < pixel_threshold) continue;
            const int cid = std::clamp(p.class_id, 1, std::max(1, num_classes - 1));
            img_max = std::max(img_max, p.score);
            max_score[cid] = std::max(max_score[cid], p.score);
            for (int y = 0; y < height; ++y) {
                for (int x = 0; x < width; ++x) {
                    if (p.mask.empty() || !p.mask[static_cast<size_t>(y) * width + x]) continue;
                    ++area[cid];
                    minx[cid] = std::min(minx[cid], x);
                    miny[cid] = std::min(miny[cid], y);
                    maxx[cid] = std::max(maxx[cid], x);
                    maxy[cid] = std::max(maxy[cid], y);
                    auto& slot = occupied[static_cast<size_t>(y) * width + x];
                    if (!slot) {
                        slot = 1;
                        ++total;
                    }
                }
            }
        }
        const bool is_ng = total >= min_defect_area;
        os << "{\"index\":" << i << ",\"isNg\":" << (is_ng ? "true" : "false")
           << ",\"totalDefectPixels\":" << total << ",\"maxScore\":" << img_max << ",\"classes\":[";
        bool first = true;
        for (int c = 1; c < num_classes; ++c) {
            if (area[c] <= 0) continue;
            if (!first) os << ",";
            first = false;
            os << "{\"classId\":" << c << ",\"area\":" << area[c] << ",\"maxScore\":" << max_score[c]
               << ",\"bbox\":[" << minx[c] << "," << miny[c] << ","
               << (maxx[c] - minx[c] + 1) << "," << (maxy[c] - miny[c] + 1) << "]}";
        }
        os << "]}";
    }
    os << "]";
    return os.str();
}

torch::jit::script::Module make_dummy_module() {
    // 合成 RF-DETR-Seg 圖：固定兩個高分查詢，遮罩解析度為輸入的 1/4，供無官方權重時驗證前向與解碼。
    auto cu = std::make_shared<torch::jit::CompilationUnit>();
    torch::jit::script::Module module(c10::QualifiedName("__torch__.DummyRfDetrSeg"), cu, false);
    module.register_parameter("scale", torch::ones({1}), false);

    auto example = torch::zeros({1, 3, 32, 32});
    torch::jit::Stack inputs;
    inputs.emplace_back(example);
    auto traced = torch::jit::tracer::trace(
        inputs,
        [](torch::jit::Stack stack) {
            auto images = stack.back().toTensor();
            const auto b = images.size(0);
            const auto h = images.size(2);
            const auto w = images.size(3);
            auto logits = torch::zeros({b, 4, 2}, images.options());
            logits.select(1, 0).select(1, 0).fill_(4.0);
            logits.select(1, 1).select(1, 1).fill_(3.5);
            auto boxes = torch::zeros({b, 4, 4}, images.options());
            boxes.select(1, 0).select(1, 0).fill_(0.50);
            boxes.select(1, 0).select(1, 1).fill_(0.50);
            boxes.select(1, 0).select(1, 2).fill_(0.40);
            boxes.select(1, 0).select(1, 3).fill_(0.40);
            boxes.select(1, 1).select(1, 0).fill_(0.25);
            boxes.select(1, 1).select(1, 1).fill_(0.25);
            boxes.select(1, 1).select(1, 2).fill_(0.20);
            boxes.select(1, 1).select(1, 3).fill_(0.20);
            const auto mh = std::max<int64_t>(1, h / 4);
            const auto mw = std::max<int64_t>(1, w / 4);
            auto masks = torch::full({b, 4, mh, mw}, -8.0, images.options());
            masks.select(1, 0).fill_(8.0);
            masks.select(1, 1)
                .slice(1, 0, std::max<int64_t>(1, mh / 2))
                .slice(2, 0, std::max<int64_t>(1, mw / 2))
                .fill_(8.0);
            logits = logits + images.mean() * 0.0;
            torch::jit::Stack out;
            out.emplace_back(c10::ivalue::Tuple::create({logits, boxes, masks}));
            return out;
        },
        [](const torch::autograd::Variable&) { return std::string(); },
        false,
        false,
        nullptr,
        {"images"});
    auto graph = traced.first->graph;
    auto self = graph->insertInput(0, "self");
    self->setType(module.type());
    auto* fn = cu->create_function(c10::QualifiedName("__torch__.DummyRfDetrSeg.forward"), graph, false);
    module.type()->addMethod(fn);
    module.eval();
    return module;
}

}  // namespace

bool is_rfdetr_seg_architecture(const std::string& architecture) {
    const std::string a = compact_arch(architecture);
    return a.rfind("rfdetrseg", 0) == 0;
}

EngineResult train_rfdetr_seg(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user) {
    EngineResult result;
    (void)samples_json;
    (void)stop_flag;
    (void)progress;
    (void)user;
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) {
        result.code = 1;
        result.error = "RF-DETR-Seg 訓練組態 JSON 無效：" + err;
        return result;
    }
    const std::string architecture = cfgj.get_string("architecture");
    std::string weights_out = cfgj.get_string("weightsOut");
    if (weights_out.empty()) {
        weights_out = path_to_utf8(utf8_to_path(output_dir) / "model.vzseg.pt");
    }
    const std::string infer_ts = resolve_infer_weights(cfgj, architecture);
    const std::string train_ts = cfgj.get_string("detrTrainWeights");
    if (!train_ts.empty() && fs::exists(utf8_to_path(train_ts))) {
        result.code = 2;
        result.error =
            "已找到 RF-DETR-Seg 訓練用 TorchScript，但目前尚未實作遮罩 BCE＋Dice 微調迴圈。"
            "請先用推論權重做分割推論；微調仍缺：訓練圖匯出、分類頭依節點類別數重建、"
            "語意遮罩轉實例後的 Hungarian 匹配與 mask 損失。";
        return result;
    }
    if (infer_ts.empty() || !fs::exists(utf8_to_path(infer_ts))) {
        result.code = 1;
        result.error = "找不到 RF-DETR-Seg 推論 TorchScript。請先執行 tools/convert_detr_torchscript.py --family rfdetr-seg。";
        return result;
    }
    try {
        fs::create_directories(utf8_to_path(output_dir));
        auto module = load_module(infer_ts, torch::kCPU);
        save_module(module, weights_out);
        copy_cpu_speed_weights(infer_ts, architecture, output_dir);
        invalidate_rfseg_cache();
        std::ostringstream os;
        os << "{\"ok\":true,\"stopped\":false,\"savedCheckpoint\":true,\"pretrainedInferOnly\":true,"
           << "\"fineTune\":false,\"architecture\":\"" << json_escape(architecture)
           << "\",\"weightsFile\":\"model.vzseg.pt\",\"epochsFinished\":0,\"targetEpochs\":0,"
           << "\"curves\":[],\"note\":\"已安裝 RF-DETR-Seg 預訓練推論權重，可供分割推論使用。"
           << "尚未用分割標註做微調：轉檔腳本目前不產出 train TorchScript，"
           << "且原生端還沒有實例遮罩損失與分類頭重建。\"}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("安裝 RF-DETR-Seg 推論權重失敗：") + ex.what();
        return result;
    }
}

EngineResult infer_rfdetr_seg_batch(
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
    if (!err.empty()) {
        result.code = 1;
        result.error = "RF-DETR-Seg 推理組態 JSON 無效：" + err;
        return result;
    }
    const std::string architecture = cfgj.get_string("architecture");
    const std::string channel_mode = cfgj.get_string("channelMode", "Color");
    int num_classes = std::clamp(cfgj.get_int("numClasses", 2), 2, 254);
    const int fg_classes = std::max(1, num_classes - 1);
    const int input_w = std::max(32, cfgj.get_int("inputWidth", default_input_size_for(architecture)));
    const int input_h = std::max(32, cfgj.get_int("inputHeight", input_w));
    const std::string device_mode = cfgj.get_string("deviceMode", "auto");
    const int cpu_threads = cfgj.get_int("cpuThreads", 0);
    const float score_floor = static_cast<float>(cfgj.get_number("scoreFloor", cfgj.get_number("pixelThreshold", 0.25)));
    const float pixel_threshold = static_cast<float>(cfgj.get_number("pixelThreshold", 0.5));
    const int min_defect_area = std::max(1, cfgj.get_int("minDefectArea", 1));
    const bool fast_decision = cfgj.get_bool("fastDecision", false);
    if (!images || batch_count <= 0 || width <= 0 || height <= 0 || (channels != 1 && channels != 3)) {
        result.code = 1;
        result.error = "RF-DETR-Seg 推理影像尺寸或通道無效。";
        return result;
    }
    const bool fast_only = fast_decision || out_probs == nullptr;
    const int64_t one_need = static_cast<int64_t>(num_classes) * width * height;
    if (!fast_only && (!out_probs || static_cast<int64_t>(out_probs_len) < one_need * batch_count)) {
        result.code = 1;
        result.error = "RF-DETR-Seg 機率圖輸出緩衝不足。";
        return result;
    }
    const std::string base_weights = resolve_infer_weights(cfgj, architecture);
    if (base_weights.empty() || !fs::exists(utf8_to_path(base_weights))) {
        result.code = 1;
        result.error = "找不到 RF-DETR-Seg 模型權重：" + base_weights;
        return result;
    }
    try {
        auto t0 = std::chrono::steady_clock::now();
        auto choice = resolve_device(device_mode, device_mode != "cpu", false, cpu_threads);
        if (!choice.ok) {
            result.code = 1;
            result.error = choice.error;
            return result;
        }
        // CPU 若已轉出較小解析度的加速權重，改走該檔；CUDA 仍用原本 312 等預設尺寸。
        const auto runtime = resolve_runtime_weights(
            base_weights, architecture, input_w, input_h, !choice.device.is_cuda());
        const std::string weights = runtime.path;
        const int run_w = runtime.input_w;
        const int run_h = runtime.input_h;
        auto cached = acquire_cached_module(weights, choice.device, run_w, run_h);
        auto module = cached.module;
        c10::InferenceMode infer_guard;
        auto t_fwd0 = std::chrono::steady_clock::now();
        std::ostringstream inst_all;
        inst_all << "[";
        std::vector<std::vector<SegInstance>> batch_preds;
        batch_preds.reserve(static_cast<size_t>(batch_count));
        std::string output_device = device_name(choice.device);
        int logit_channels = 0;
        int decode_channels = 0;
        double preprocess_ms = 0, model_ms = 0, decode_ms = 0;
        for (int b = 0; b < batch_count; ++b) {
            auto t_pre0 = std::chrono::steady_clock::now();
            std::vector<uint8_t> rgb;
            prepare_rgb(
                images + static_cast<size_t>(b) * width * height * channels,
                width, height, channels, channel_mode, rgb);
            auto input = rgb_to_nchw(rgb, width, height, run_w, run_h).to(choice.device).to(torch::kFloat32);
            preprocess_ms += std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t_pre0).count();
            auto t_model0 = std::chrono::steady_clock::now();
            auto outs = forward_seg(module, input);
#if VZ_LIBTORCH_HAS_CUDA
            if (choice.device.is_cuda()) torch::cuda::synchronize();
#endif
            model_ms += std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t_model0).count();
            output_device = outs.logits.device().str();
            if (choice.device.is_cuda() && !outs.logits.device().is_cuda()) {
                throw std::runtime_error("RF-DETR-Seg 要求 CUDA，但輸出張量不在 GPU 上：" + output_device);
            }
            logit_channels = static_cast<int>(outs.logits.size(2));
            decode_channels = resolve_decode_classes(logit_channels, fg_classes);
            auto t_dec0 = std::chrono::steady_clock::now();
            auto preds = decode_instances(outs, fg_classes, width, height, score_floor);
            if (!fast_only) {
                fuse_instances_to_probs(
                    preds, num_classes, width, height,
                    out_probs + static_cast<size_t>(b) * one_need);
            }
            if (b) inst_all << ",";
            inst_all << instances_json(preds);
            decode_ms += std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t_dec0).count();
            batch_preds.push_back(std::move(preds));
        }
        inst_all << "]";
        auto t_fwd1 = std::chrono::steady_clock::now();
        double fwd_ms = std::chrono::duration<double, std::milli>(t_fwd1 - t_fwd0).count();
        double total_ms = std::chrono::duration<double, std::milli>(t_fwd1 - t0).count();
        std::ostringstream os;
        os << "{\"ok\":true,\"elapsedMs\":" << fwd_ms
           << ",\"forwardMs\":" << fwd_ms
           << ",\"preprocessMs\":" << preprocess_ms
           << ",\"modelForwardMs\":" << model_ms
           << ",\"decodeMs\":" << decode_ms
           << ",\"loadMs\":" << cached.load_ms
           << ",\"warmupMs\":" << cached.warmup_ms
           << ",\"totalMs\":" << total_ms
           << ",\"cacheHit\":" << (cached.cache_hit ? "true" : "false")
           << ",\"hardcodedDeviceConstants\":" << cached.hardcoded_after
           << ",\"outputDevice\":\"" << json_escape(output_device)
           << "\",\"device\":\"" << json_escape(device_name(choice.device))
           << "\",\"resolvedDevice\":\"" << json_escape(choice.resolved)
           << "\",\"architecture\":\"" << json_escape(architecture)
           << "\",\"numClasses\":" << num_classes
           << ",\"inputWidth\":" << run_w
           << ",\"inputHeight\":" << run_h
           << ",\"cpuSpeed\":" << (runtime.cpu_speed ? "true" : "false")
           << ",\"logitChannels\":" << logit_channels
           << ",\"decodeChannels\":" << decode_channels
           << ",\"classDecodeMode\":\"" << (logit_channels == fg_classes ? "product" : "pretrainedAll")
           << "\",\"fp16\":false,\"engine\":\"torchscript\",\"instances\":" << inst_all.str();
        if (fast_only) {
            os << ",\"fastDecision\":true,\"items\":"
               << fast_items_from_instances(batch_preds, num_classes, width, height, pixel_threshold, min_defect_area);
        }
        os << ",\"note\":\"RF-DETR-Seg 已輸出每個實例的類別、分數、框與原圖尺寸二值遮罩；"
           << "1 通道灰階會複製成 3 通道。CPU 使用 float32。\"}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("LibTorch RF-DETR-Seg 推理失敗：") + ex.what();
        return result;
    }
}

EngineResult preload_rfdetr_seg(const std::string& config_json) {
    EngineResult result;
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) {
        result.code = 1;
        result.error = "RF-DETR-Seg 預載組態 JSON 無效：" + err;
        return result;
    }
    const std::string architecture = cfgj.get_string("architecture");
    if (!is_rfdetr_seg_architecture(architecture)) {
        result.code = 1;
        result.error = "預載只接受 RF-DETR-Seg 架構。";
        return result;
    }
    const int input_w = std::max(32, cfgj.get_int("inputWidth", default_input_size_for(architecture)));
    const int input_h = std::max(32, cfgj.get_int("inputHeight", input_w));
    const std::string device_mode = cfgj.get_string("deviceMode", "auto");
    const int cpu_threads = cfgj.get_int("cpuThreads", 0);
    const std::string base_weights = resolve_infer_weights(cfgj, architecture);
    if (base_weights.empty() || !fs::exists(utf8_to_path(base_weights))) {
        result.code = 1;
        result.error = "找不到 RF-DETR-Seg 模型權重：" + base_weights;
        return result;
    }
    try {
        auto t0 = std::chrono::steady_clock::now();
        auto choice = resolve_device(device_mode, device_mode != "cpu", false, cpu_threads);
        if (!choice.ok) {
            result.code = 1;
            result.error = choice.error;
            return result;
        }
        const auto runtime = resolve_runtime_weights(
            base_weights, architecture, input_w, input_h, !choice.device.is_cuda());
        auto cached = acquire_cached_module(runtime.path, choice.device, runtime.input_w, runtime.input_h);
        const double total_ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
        std::ostringstream os;
        os << "{\"ok\":true,\"preloaded\":true,\"cacheHit\":" << (cached.cache_hit ? "true" : "false")
           << ",\"loadMs\":" << cached.load_ms
           << ",\"warmupMs\":" << cached.warmup_ms
           << ",\"totalMs\":" << total_ms
           << ",\"inputWidth\":" << runtime.input_w
           << ",\"cpuSpeed\":" << (runtime.cpu_speed ? "true" : "false")
           << ",\"device\":\"" << json_escape(device_name(choice.device))
           << "\",\"architecture\":\"" << json_escape(architecture) << "\"}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("RF-DETR-Seg 預載失敗：") + ex.what();
        return result;
    }
}

EngineResult run_rfdetr_seg_self_test(const std::string& work_dir_or_json) {
    EngineResult result;
    try {
        std::string dir = work_dir_or_json;
        std::string device = "cpu";
        std::string models_dir = default_detr_dir();
        if (!work_dir_or_json.empty() && work_dir_or_json.front() == '{') {
            std::string err;
            Json js = Json::parse(work_dir_or_json, err);
            if (!err.empty()) {
                result.code = 1;
                result.error = "RF-DETR-Seg 自我測試 JSON 無效：" + err;
                return result;
            }
            dir = js.get_string("workDir", dir);
            device = js.get_string("device", "cpu");
            models_dir = js.get_string("modelsDir", models_dir);
        }
        // JSON 若指到隔離空目錄，仍允許環境變數覆寫到真正的權重目錄。
        if (const char* env = std::getenv("VZ_RFDETR_SEG_MODELS_DIR")) {
            if (env[0]) models_dir = env;
        }
        fs::create_directories(utf8_to_path(dir));

        // 1) 座標還原：正規化框應對回非正方形原圖。
        float x0, y0, x1, y1;
        map_box_to_image(0.5f, 0.5f, 0.4f, 0.5f, 200, 100, x0, y0, x1, y1);
        const bool box_ok = std::fabs(x0 - 60.f) < 1e-3f && std::fabs(y0 - 25.f) < 1e-3f &&
                            std::fabs(x1 - 140.f) < 1e-3f && std::fabs(y1 - 75.f) < 1e-3f;
        if (!box_ok) {
            result.code = 4;
            result.error = "RF-DETR-Seg 框座標還原失敗。";
            return result;
        }

        // 2) 遮罩解碼與座標還原：低解析度 logits 拉伸回原圖後，框內高分像素應為 1。
        auto mask_logits = torch::full({4, 8}, -8.f);
        mask_logits.slice(0, 1, 3).slice(1, 2, 6) = 8.f;
        std::vector<uint8_t> decoded;
        decode_mask_to_image(mask_logits, 16, 8, 0.f, 0.f, 16.f, 8.f, decoded);
        int ones = 0;
        for (uint8_t v : decoded) ones += v ? 1 : 0;
        if (decoded.size() != 16 * 8 || ones <= 0) {
            result.code = 4;
            result.error = "RF-DETR-Seg 遮罩解碼或原圖尺寸還原失敗。";
            return result;
        }

        // 3) 灰階複製成 3 通道。
        std::vector<uint8_t> gray = {10, 20, 30, 40};
        std::vector<uint8_t> rgb;
        prepare_rgb(gray.data(), 2, 2, 1, "Gray", rgb);
        const bool gray_ok = rgb.size() == 12 && rgb[0] == 10 && rgb[1] == 10 && rgb[2] == 10 && rgb[9] == 40;
        if (!gray_ok) {
            result.code = 4;
            result.error = "RF-DETR-Seg 灰階複製成 3 通道失敗。";
            return result;
        }

        // 4) 產品類別數與 logits 通道數不一致時，必須掃完全部通道，不能只看第 0 通道。
        SegOutputs mismatch;
        mismatch.logits = torch::full({1, 2, 91}, -8.f);
        mismatch.logits[0][0][50] = 8.f;
        mismatch.boxes = torch::zeros({1, 2, 4});
        mismatch.boxes[0][0][0] = 0.5f;
        mismatch.boxes[0][0][1] = 0.5f;
        mismatch.boxes[0][0][2] = 0.4f;
        mismatch.boxes[0][0][3] = 0.4f;
        mismatch.masks = torch::full({1, 2, 4, 4}, -8.f);
        mismatch.masks[0][0] = 8.f;
        auto mismatch_preds = decode_instances(mismatch, 1, 16, 16, 0.25f);
        if (mismatch_preds.size() != 1 || mismatch_preds[0].class_id != 51) {
            result.code = 4;
            result.error = "RF-DETR-Seg 在 numClasses=2 時沒有掃到第 50 個 logit 通道。";
            return result;
        }

        auto dummy = make_dummy_module();
        const std::string dummy_path = path_to_utf8(utf8_to_path(dir) / "rfdetr-seg-dummy.torchscript.pt");
        save_module(dummy, dummy_path);

        const int W = 32, H = 24;
        std::vector<uint8_t> color(W * H * 3, 40);
        std::vector<uint8_t> gray_img(W * H, 40);
        std::vector<float> prob(3 * W * H, 0.f);
        std::ostringstream icfg;
        icfg << "{\"weights\":\"" << json_escape(dummy_path)
             << "\",\"architecture\":\"RfDetrSegNano\",\"channelMode\":\"Color\",\"numClasses\":3,"
             << "\"inputWidth\":32,\"inputHeight\":32,\"deviceMode\":\"cpu\",\"pixelThreshold\":0.25}";
        auto inf3 = infer_rfdetr_seg_batch(icfg.str(), color.data(), 1, W, H, 3, prob.data(), static_cast<int>(prob.size()));
        if (inf3.code != 0) return inf3;
        if (inf3.json.find("\"maskRle\"") == std::string::npos || inf3.json.find("\"classId\"") == std::string::npos) {
            result.code = 4;
            result.error = "RF-DETR-Seg 彩色推論沒有輸出實例遮罩。";
            result.json = inf3.json;
            return result;
        }

        std::ostringstream gcfg;
        gcfg << "{\"weights\":\"" << json_escape(dummy_path)
             << "\",\"architecture\":\"RfDetrSegNano\",\"channelMode\":\"Gray\",\"numClasses\":3,"
             << "\"inputWidth\":32,\"inputHeight\":32,\"deviceMode\":\"cpu\",\"pixelThreshold\":0.25}";
        auto inf1 = infer_rfdetr_seg_batch(gcfg.str(), gray_img.data(), 1, W, H, 1, prob.data(), static_cast<int>(prob.size()));
        if (inf1.code != 0) return inf1;

        auto inf3b = infer_rfdetr_seg_batch(icfg.str(), color.data(), 1, W, H, 3, prob.data(), static_cast<int>(prob.size()));
        if (inf3b.code != 0) return inf3b;
        if (inf3b.json.find("\"cacheHit\":true") == std::string::npos) {
            result.code = 4;
            result.error = "RF-DETR-Seg 第二次推論沒有命中模型快取。";
            result.json = inf3b.json;
            return result;
        }
        {
            std::string err;
            Json cached = Json::parse(inf3b.json, err);
            if (err.empty() && cached.get_number("loadMs", 99.0) > 5.0) {
                result.code = 4;
                result.error = "RF-DETR-Seg 快取命中後 loadMs 仍偏高，裝置改寫可能還在重跑。";
                result.json = inf3b.json;
                return result;
            }
        }

        std::string cuda_json = "{\"ok\":false,\"skipped\":true,\"reason\":\"要求 CPU 或本機沒有 CUDA\"}";
        const bool want_cuda = device == "cuda" || device == "CUDA" || device == "auto";
        if (want_cuda) {
            auto dc = resolve_device("cuda", true, false, 0);
            if (dc.ok) {
                std::ostringstream ccfg;
                ccfg << "{\"weights\":\"" << json_escape(dummy_path)
                     << "\",\"architecture\":\"RfDetrSegNano\",\"channelMode\":\"Color\",\"numClasses\":3,"
                     << "\"inputWidth\":32,\"inputHeight\":32,\"deviceMode\":\"cuda\",\"pixelThreshold\":0.25}";
                auto infc = infer_rfdetr_seg_batch(ccfg.str(), color.data(), 1, W, H, 3, prob.data(), static_cast<int>(prob.size()));
                if (infc.code != 0) return infc;
                if (infc.json.find("\"outputDevice\":\"cuda") == std::string::npos) {
                    result.code = 4;
                    result.error = "RF-DETR-Seg CUDA 前向的輸出張量不在 GPU 上。";
                    result.json = infc.json;
                    return result;
                }
                cuda_json = infc.json;
            } else if (device == "cuda" || device == "CUDA") {
                result.code = 2;
                result.error = dc.error.empty() ? "要求 CUDA 前向，但目前無法使用 CUDA。" : dc.error;
                return result;
            }
        }

        std::string official_json = "{\"ok\":false,\"skipped\":true,\"reason\":\"略過：找不到官方 RfDetrSegNano 推論 TorchScript\"}";
        std::string official_cuda_json = "{\"ok\":false,\"skipped\":true,\"reason\":\"略過：找不到官方權重或本機沒有 CUDA\"}";
        std::string official_note = "略過：未找到官方 RfDetrSegNano 推論 TorchScript，已用合成圖完成前向。";
        auto official = utf8_to_path(models_dir) / "RfDetrSegNano.infer.torchscript.pt";
        if (!fs::exists(official)) {
            auto fallback = utf8_to_path(default_detr_dir()) / "RfDetrSegNano.infer.torchscript.pt";
            if (fs::exists(fallback)) official = fallback;
        }
        if (fs::exists(official)) {
            const std::string official_device = (device == "cuda" || device == "CUDA") ? "cuda" : "cpu";
            std::ostringstream ocfg;
            ocfg << "{\"weights\":\"" << json_escape(path_to_utf8(official))
                 << "\",\"architecture\":\"RfDetrSegNano\",\"channelMode\":\"Color\",\"numClasses\":2,"
                 << "\"inputWidth\":312,\"inputHeight\":312,\"deviceMode\":\"" << official_device
                 << "\",\"pixelThreshold\":0.05}";
            auto of = infer_rfdetr_seg_batch(ocfg.str(), color.data(), 1, W, H, 3, prob.data(), static_cast<int>(prob.size()));
            if (of.code != 0) return of;
            official_json = of.json;
            official_note = std::string("已用官方 RfDetrSegNano 推論 TorchScript 完成 ") + official_device + " 前向。";
            if (of.json.find("\"classDecodeMode\":\"pretrainedAll\"") == std::string::npos &&
                of.json.find("\"logitChannels\":") != std::string::npos) {
                // 官方 COCO 頭通常不是 1 個前景通道；若剛好相等則維持 product 模式。
            }
            auto of2 = infer_rfdetr_seg_batch(ocfg.str(), color.data(), 1, W, H, 3, prob.data(), static_cast<int>(prob.size()));
            if (of2.code != 0) return of2;
            if (of2.json.find("\"cacheHit\":true") == std::string::npos) {
                result.code = 4;
                result.error = "官方 RF-DETR-Seg 第二次推論沒有命中模型快取。";
                result.json = of2.json;
                return result;
            }
            if (want_cuda) {
                auto dc = resolve_device("cuda", true, false, 0);
                if (dc.ok) {
                    std::ostringstream ocuda;
                    ocuda << "{\"weights\":\"" << json_escape(path_to_utf8(official))
                          << "\",\"architecture\":\"RfDetrSegNano\",\"channelMode\":\"Color\",\"numClasses\":2,"
                          << "\"inputWidth\":312,\"inputHeight\":312,\"deviceMode\":\"cuda\",\"pixelThreshold\":0.05}";
                    auto ofc = infer_rfdetr_seg_batch(ocuda.str(), color.data(), 1, W, H, 3, prob.data(), static_cast<int>(prob.size()));
                    if (ofc.code != 0) return ofc;
                    if (ofc.json.find("\"outputDevice\":\"cuda") == std::string::npos) {
                        result.code = 4;
                        result.error = "官方 RF-DETR-Seg CUDA 前向的輸出張量不在 GPU 上。";
                        result.json = ofc.json;
                        return result;
                    }
                    official_cuda_json = ofc.json;
                    official_note += " CUDA 官方權重前向也完成。";
                }
            }
        }

        std::ostringstream os;
        os << "{\"ok\":true,\"boxRestore\":true,\"maskDecode\":true,\"grayToRgb\":true,\"logitChannelScan\":true,"
           << "\"infer3\":" << inf3.json << ",\"infer1\":" << inf1.json
           << ",\"infer3Cached\":" << inf3b.json
           << ",\"cuda\":" << cuda_json
           << ",\"official\":" << official_json
           << ",\"officialCuda\":" << official_cuda_json
           << ",\"modelsDir\":\"" << json_escape(models_dir)
           << "\",\"note\":\"" << json_escape(official_note) << "\"}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("RF-DETR-Seg 自我測試失敗：") + ex.what();
        return result;
    }
}

}  // namespace vz
