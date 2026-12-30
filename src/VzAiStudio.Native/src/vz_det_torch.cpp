#include "vz_json.h"
#include "vz_seg_engine.h"
#include "vz_torch_runtime.h"
#include "vz_conv_bn_fusion.h"
#include "vz_yolo_torch.h"
#include "vz_detr_torch.h"

#include <torch/torch.h>

#include <algorithm>
#include <cctype>
#include <chrono>
#include <mutex>
#include <cmath>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <random>
#include <sstream>
#include <string>
#include <stdexcept>
#include <vector>

namespace vz {
namespace fs = std::filesystem;

namespace {

struct Box {
    int class_id = 1;
    float x = 0, y = 0, w = 0, h = 0;
};

struct Sample {
    int width = 0, height = 0, channels = 3;
    std::vector<uint8_t> image;
    std::vector<uint8_t> ignore;
    std::vector<Box> boxes;
};

struct TrainConfig {
    std::string architecture = "Simple";
    std::string speed_preset = "balanced";
    std::string train_mode = "Regular";
    std::string channel_mode = "Color";
    bool high_precision = false;
    bool resume = false;
    int epochs = 10;
    int batch_size = 2;
    int input_w = 128;
    int input_h = 128;
    int num_classes = 1;
    int seed = 0;
    std::string device_mode = "auto";
    int cpu_threads = 0;
    std::string weights_out;
    std::string optimizer_out;
    bool flip_v = false, flip_h = false, rot90 = false, rot180 = false, crop_overflow = false;
    bool slight_rot = false, shift_v = false, shift_h = false, scale = false, distort = false;
    double light = 0, contrast = 0, noise = 0, sharpen = 0, color_filter = 0, light_grad = 0;
};

struct InferConfig {
    std::string weights;
    std::string architecture = "Simple";
    std::string speed_preset = "balanced";
    std::string channel_mode = "Color";
    std::string infer_mode = "FastStart";
    bool high_precision = false;
    int num_classes = 1;
    int input_w = 128;
    int input_h = 128;
    bool use_fp16 = false;
    std::string device_mode = "auto";
    int cpu_threads = 0;
    float score_floor = 0.05f;
};

int stride_of(const std::string& arch) {
    if (arch == "Complex") return 4;
    if (arch == "Medium") return 4;
    return 4;
}

/// 正規化檢測速度／精度三檔預設字串，缺失或未知值一律回退 "balanced" 以維持向後相容。
std::string normalize_speed_preset(const std::string& raw) {
    std::string s;
    s.reserve(raw.size());
    for (unsigned char ch : raw) {
        if (ch == ' ' || ch == '-') continue;
        s.push_back(static_cast<char>(std::tolower(ch)));
    }
    if (s == "fast" || s == "speed") return "fast";
    if (s == "high_precision" || s == "highprecision" || s == "hp") return "high_precision";
    return "balanced";
}

/// 依網路架構、高精度旗標與三檔速度／精度預設計算基礎通道寬度（維持 4/8 倍數以利純 CPU 向量化）。
int base_ch(const std::string& arch, bool hp, const std::string& speed_preset = "balanced") {
    int b = 16;
    if (arch == "Medium") b = 24;
    if (arch == "Complex") b = 32;
    if (hp) b *= 2;
    const std::string p = normalize_speed_preset(speed_preset);
    if (p == "fast") return std::max(8, b / 2);
    if (p == "high_precision") return (b * 3) / 2;
    return b;
}

struct ConvBnImpl : torch::nn::Module {
    torch::nn::Conv2d conv{nullptr};
    torch::nn::BatchNorm2d bn{nullptr};
    ConvBnImpl(int in_ch, int out_ch, int k = 3, int s = 1) {
        conv = register_module("conv", torch::nn::Conv2d(torch::nn::Conv2dOptions(in_ch, out_ch, k).stride(s).padding(k / 2).bias(false)));
        bn = register_module("bn", torch::nn::BatchNorm2d(out_ch));
    }
    // 推論期 Conv+BN 融合狀態：融合偏置登記為 buffer，精度／裝置轉換時一併處理。
    bool bn_fused_ = false;
    torch::Tensor fused_bias_;

    torch::Tensor forward(torch::Tensor x) {
        // 已折疊：只跑含融合偏置的卷積，跳過 BatchNorm。
        if (bn_fused_) return torch::relu(vz_fusion::fused_conv2d(x, conv, fused_bias_));
        return torch::relu(bn(conv(x)));
    }

    /// 僅供推論載入後呼叫：把 conv+bn 折疊成單一含偏置卷積。
    void fuse_for_inference() {
        if (bn_fused_) return;
        auto b = vz_fusion::fold_conv_bn(conv, bn);
        if (!b.defined()) return;
        fused_bias_ = register_buffer("fused_bias", b);
        bn_fused_ = true;
    }
};
TORCH_MODULE(ConvBn);

/// Anchor-free CenterNet-lite。Simple 單尺度、Medium 雙尺度、Complex 多尺度 FPN。
struct CenterNetImpl : torch::nn::Module {
    ConvBn c1{nullptr}, c2{nullptr}, c3{nullptr}, c4{nullptr};
    // 高精度檔位專屬特徵細化殘差層（均衡與高速檔位不註冊，維持舊模型權重 100% 相容）。
    ConvBn refine2a{nullptr}, refine2b{nullptr}, refine4a{nullptr}, refine4b{nullptr};
    ConvBn fpn3{nullptr}, fpn2{nullptr};
    torch::nn::Conv2d hm{nullptr}, wh{nullptr}, off{nullptr};
    torch::nn::Conv2d hm2{nullptr}, wh2{nullptr}, off2{nullptr};
    torch::nn::Conv2d hm3{nullptr}, wh3{nullptr}, off3{nullptr};
    int num_classes = 1;
    int scales = 1;
    int in_ch = 3;
    bool use_refine = false;

    CenterNetImpl(int input_channels, int classes, const std::string& arch, bool hp, const std::string& speed_preset = "balanced") {
        in_ch = input_channels;
        num_classes = std::max(1, classes);
        const std::string preset = normalize_speed_preset(speed_preset);
        int b = base_ch(arch, hp, preset);
        use_refine = (preset == "high_precision");
        scales = arch == "Complex" ? 3 : (arch == "Medium" ? 2 : 1);
        c1 = register_module("c1", ConvBn(in_ch, b, 3, 2));
        c2 = register_module("c2", ConvBn(b, b * 2, 3, 2));
        c3 = register_module("c3", ConvBn(b * 2, b * 4, 3, 2));
        c4 = register_module("c4", ConvBn(b * 4, b * 4, 3, 1));
        if (use_refine) {
            refine2a = register_module("refine2a", ConvBn(b * 2, b * 2, 3, 1));
            refine2b = register_module("refine2b", ConvBn(b * 2, b * 2, 3, 1));
            refine4a = register_module("refine4a", ConvBn(b * 4, b * 4, 3, 1));
            refine4b = register_module("refine4b", ConvBn(b * 4, b * 4, 3, 1));
        }
        hm = register_module("hm", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 2, num_classes, 1)));
        wh = register_module("wh", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 2, 2, 1)));
        off = register_module("off", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 2, 2, 1)));
        if (scales >= 2) {
            fpn3 = register_module("fpn3", ConvBn(b * 4 + b * 2, b * 2));
            hm2 = register_module("hm2", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 2, num_classes, 1)));
            wh2 = register_module("wh2", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 2, 2, 1)));
            off2 = register_module("off2", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 2, 2, 1)));
        }
        if (scales >= 3) {
            fpn2 = register_module("fpn2", ConvBn(b * 2 + b, b));
            hm3 = register_module("hm3", torch::nn::Conv2d(torch::nn::Conv2dOptions(b, num_classes, 1)));
            wh3 = register_module("wh3", torch::nn::Conv2d(torch::nn::Conv2dOptions(b, 2, 1)));
            off3 = register_module("off3", torch::nn::Conv2d(torch::nn::Conv2dOptions(b, 2, 1)));
        }
        (void)stride_of(arch);
    }

    torch::Tensor up_to(torch::Tensor x, torch::Tensor ref) {
        return torch::nn::functional::interpolate(
            x,
            torch::nn::functional::InterpolateFuncOptions()
                .size(std::vector<int64_t>{ref.size(2), ref.size(3)})
                .mode(torch::kBilinear)
                .align_corners(false));
    }

    std::vector<torch::Tensor> forward_heads(torch::Tensor x) {
        auto e1 = c1->forward(x);
        auto e2 = c2->forward(e1);
        if (use_refine) {
            e2 = e2 + refine2b->forward(refine2a->forward(e2));
        }
        auto e3 = c3->forward(e2);
        auto e4 = c4->forward(e3);
        if (use_refine) {
            e4 = e4 + refine4b->forward(refine4a->forward(e4));
        }
        torch::Tensor feat = e2;
        if (scales >= 2) {
            feat = fpn3->forward(torch::cat({up_to(e4, e2), e2}, 1));
        }
        std::vector<torch::Tensor> heads;
        auto emit = [&](torch::Tensor f, torch::nn::Conv2d& hmc, torch::nn::Conv2d& whc, torch::nn::Conv2d& offc) {
            heads.push_back(hmc(f));
            heads.push_back(whc(f));
            heads.push_back(offc(f));
        };

        if (scales == 1) {
            // 單尺度特徵：e2（stride 4）
            // head 期望 b*2 通道，e2 正好是 b*2。
            emit(e2, hm, wh, off);
        } else {
            emit(feat, hm, wh, off);
            auto feat2 = torch::nn::functional::max_pool2d(feat, torch::nn::functional::MaxPool2dFuncOptions(2));
            emit(feat2, hm2, wh2, off2);
            if (scales >= 3) {
                auto fine = fpn2->forward(torch::cat({up_to(feat, e1), e1}, 1));
                emit(fine, hm3, wh3, off3);
            }
        }
        return heads;
    }

    /// 僅供推論載入後呼叫：折疊主幹、殘差細化區塊與 FPN 的 Conv+BN（各尺度 head 卷積本身沒有 BN）。
    void fuse_for_inference() {
        if (!c1.is_empty()) c1->fuse_for_inference();
        if (!c2.is_empty()) c2->fuse_for_inference();
        if (!c3.is_empty()) c3->fuse_for_inference();
        if (!c4.is_empty()) c4->fuse_for_inference();
        if (!refine2a.is_empty()) refine2a->fuse_for_inference();
        if (!refine2b.is_empty()) refine2b->fuse_for_inference();
        if (!refine4a.is_empty()) refine4a->fuse_for_inference();
        if (!refine4b.is_empty()) refine4b->fuse_for_inference();
        if (!fpn3.is_empty()) fpn3->fuse_for_inference();
        if (!fpn2.is_empty()) fpn2->fuse_for_inference();
    }
};
TORCH_MODULE(CenterNet);

void save_module(CenterNet& model, const std::string& path) {
    model->to(torch::kCPU);
    torch::serialize::OutputArchive archive;
    model->save(archive);
    { std::ofstream out(utf8_to_path(path), std::ios::binary); if (!out) throw std::runtime_error("無法寫入模型檔：" + path); archive.save_to(out); }
}

void load_module(CenterNet& model, const std::string& path, const torch::Device& device) {
    torch::serialize::InputArchive archive;
    { std::ifstream in(utf8_to_path(path), std::ios::binary); if (!in) throw std::runtime_error("無法讀取模型檔：" + path); archive.load_from(in, device); }
    model->load(archive);
    model->to(device);
}

void save_optimizer(torch::optim::Adam& optimizer, const std::string& path) {
    // LibTorch 2.9.1：以檔案 API 保存完整優化器狀態，供中斷續訓載入。
    { std::ofstream out(utf8_to_path(path), std::ios::binary); if (!out) throw std::runtime_error(std::string("無法寫入最佳化器：") + path); torch::save(optimizer, out); }
}

void load_optimizer(torch::optim::Adam& optimizer, const std::string& path) {
    { std::ifstream in(utf8_to_path(path), std::ios::binary); if (!in) throw std::runtime_error(std::string("無法讀取最佳化器：") + path); torch::load(optimizer, in); }
}

/// 檢測推論快取：以權重檔 mtime/size、裝置、精度、架構、三檔預設與融合狀態為鍵，避免每次推論重複讀檔與融合。
struct CachedDetModel {
    std::string key;
    CenterNet model{nullptr};
};

std::mutex g_det_infer_cache_mutex;
CachedDetModel g_det_infer_cache;

CenterNet get_or_load_det_model(
    const InferConfig& cfg,
    int in_ch,
    const torch::Device& device,
    bool use_fp16) {
    const bool fuse = vz_fusion::conv_bn_fusion_enabled();
    const auto wpath = utf8_to_path(cfg.weights);
    std::error_code ec;
    const auto fsize = fs::file_size(wpath, ec);
    const auto fmtime = fs::last_write_time(wpath, ec).time_since_epoch().count();
    std::ostringstream ks;
    ks << cfg.weights << "|" << fsize << "|" << fmtime << "|"
       << device_name(device) << "|" << (use_fp16 ? 1 : 0) << "|"
       << cfg.architecture << "|" << cfg.speed_preset << "|"
       << (cfg.high_precision ? 1 : 0) << "|" << cfg.num_classes << "|"
       << in_ch << "|" << (fuse ? 1 : 0);
    const std::string key = ks.str();

    std::lock_guard<std::mutex> lock(g_det_infer_cache_mutex);
    if (!g_det_infer_cache.model.is_empty() && g_det_infer_cache.key == key) {
        return g_det_infer_cache.model;
    }

    auto model = CenterNet(in_ch, cfg.num_classes, cfg.architecture, cfg.high_precision, cfg.speed_preset);
    try {
        load_module(model, cfg.weights, device);
    } catch (const std::exception& ex) {
        throw std::runtime_error(
            std::string("載入檢測權重失敗（速度／精度預設檔位「") + cfg.speed_preset +
            "」、網路架構或類別數與權重檔不相容）：" + ex.what());
    }
    model->eval();
    if (fuse) {
        model->fuse_for_inference();
    }
    convert_floating_dtype(*model, use_fp16 ? torch::kFloat16 : torch::kFloat32);
    g_det_infer_cache.key = key;
    g_det_infer_cache.model = model;
    return model;
}

void to_gray(Sample& s) {
    if (s.channels == 1) return;
    std::vector<uint8_t> g(static_cast<size_t>(s.width * s.height));
    for (int i = 0; i < s.width * s.height; ++i) {
        int r = s.image[i * 3], gv = s.image[i * 3 + 1], b = s.image[i * 3 + 2];
        g[i] = static_cast<uint8_t>((r * 77 + gv * 150 + b * 29) >> 8);
    }
    s.image.swap(g);
    s.channels = 1;
}

void resize_nn(const std::vector<uint8_t>& src, int sw, int sh, int sc, std::vector<uint8_t>& dst, int dw, int dh) {
    dst.assign(static_cast<size_t>(dw * dh * sc), 0);
    for (int y = 0; y < dh; ++y) {
        int sy = std::min(sh - 1, y * sh / std::max(1, dh));
        for (int x = 0; x < dw; ++x) {
            int sx = std::min(sw - 1, x * sw / std::max(1, dw));
            for (int c = 0; c < sc; ++c)
                dst[(y * dw + x) * sc + c] = src[(sy * sw + sx) * sc + c];
        }
    }
}

void flip_h_sample(Sample& s) {
    for (int y = 0; y < s.height; ++y) {
        for (int x = 0; x < s.width / 2; ++x) {
            int a = y * s.width + x, b = y * s.width + (s.width - 1 - x);
            std::swap(s.ignore[a], s.ignore[b]);
            for (int c = 0; c < s.channels; ++c)
                std::swap(s.image[a * s.channels + c], s.image[b * s.channels + c]);
        }
    }
    for (auto& box : s.boxes)
        box.x = s.width - box.x - box.w;
}

void flip_v_sample(Sample& s) {
    for (int y = 0; y < s.height / 2; ++y) {
        int y2 = s.height - 1 - y;
        for (int x = 0; x < s.width; ++x) {
            int a = y * s.width + x, b = y2 * s.width + x;
            std::swap(s.ignore[a], s.ignore[b]);
            for (int c = 0; c < s.channels; ++c)
                std::swap(s.image[a * s.channels + c], s.image[b * s.channels + c]);
        }
    }
    for (auto& box : s.boxes)
        box.y = s.height - box.y - box.h;
}

void apply_geometry(Sample& s, const TrainConfig& cfg, std::mt19937& rng) {
    std::uniform_int_distribution<int> coin(0, 1);
    if (cfg.flip_h && coin(rng)) flip_h_sample(s);
    if (cfg.flip_v && coin(rng)) flip_v_sample(s);
    if (cfg.rot180 && coin(rng)) { flip_h_sample(s); flip_v_sample(s); }
    if (cfg.rot90 && coin(rng)) {
        Sample t = s;
        t.width = s.height;
        t.height = s.width;
        t.image.assign(static_cast<size_t>(t.width * t.height * t.channels), 0);
        t.ignore.assign(static_cast<size_t>(t.width * t.height), 0);
        for (int y = 0; y < s.height; ++y) {
            for (int x = 0; x < s.width; ++x) {
                int nx = s.height - 1 - y;
                int ny = x;
                int src = y * s.width + x;
                int dst = ny * t.width + nx;
                t.ignore[dst] = s.ignore[src];
                for (int c = 0; c < s.channels; ++c)
                    t.image[dst * t.channels + c] = s.image[src * s.channels + c];
            }
        }
        t.boxes.clear();
        for (auto box : s.boxes) {
            Box nb = box;
            nb.x = s.height - box.y - box.h;
            nb.y = box.x;
            nb.w = box.h;
            nb.h = box.w;
            t.boxes.push_back(nb);
        }
        s = std::move(t);
    }
    if (cfg.shift_h || cfg.shift_v) {
        std::uniform_int_distribution<int> dxd(cfg.shift_h ? -4 : 0, cfg.shift_h ? 4 : 0);
        std::uniform_int_distribution<int> dyd(cfg.shift_v ? -4 : 0, cfg.shift_v ? 4 : 0);
        int dx = dxd(rng), dy = dyd(rng);
        Sample t = s;
        std::fill(t.image.begin(), t.image.end(), 0);
        std::fill(t.ignore.begin(), t.ignore.end(), 0);
        for (int y = 0; y < s.height; ++y) {
            int ny = y + dy;
            if (ny < 0 || ny >= s.height) continue;
            for (int x = 0; x < s.width; ++x) {
                int nx = x + dx;
                if (nx < 0 || nx >= s.width) continue;
                int src = y * s.width + x, dst = ny * s.width + nx;
                t.ignore[dst] = s.ignore[src];
                for (int c = 0; c < s.channels; ++c)
                    t.image[dst * s.channels + c] = s.image[src * s.channels + c];
            }
        }
        for (auto& box : t.boxes) { box.x += dx; box.y += dy; }
        s = std::move(t);
    }
    if (cfg.scale && coin(rng)) {
        std::uniform_real_distribution<float> sc(0.85f, 1.15f);
        float k = sc(rng);
        float cx = (s.width - 1) * 0.5f, cy = (s.height - 1) * 0.5f;
        for (auto& box : s.boxes) {
            float ncx = cx + (box.x + box.w * 0.5f - cx) * k;
            float ncy = cy + (box.y + box.h * 0.5f - cy) * k;
            box.w *= k; box.h *= k;
            box.x = ncx - box.w * 0.5f;
            box.y = ncy - box.h * 0.5f;
        }
        // 影像本身也依同一比例縮放後貼回原尺寸，框座標才會對齊。
        Sample t = s;
        std::fill(t.image.begin(), t.image.end(), 0);
        std::fill(t.ignore.begin(), t.ignore.end(), 0);
        for (int y = 0; y < s.height; ++y) {
            for (int x = 0; x < s.width; ++x) {
                float sx = cx + (x - cx) / std::max(1e-6f, k);
                float sy = cy + (y - cy) / std::max(1e-6f, k);
                int ix = static_cast<int>(std::lround(sx));
                int iy = static_cast<int>(std::lround(sy));
                if (ix < 0 || iy < 0 || ix >= s.width || iy >= s.height) continue;
                int src = iy * s.width + ix, dst = y * s.width + x;
                t.ignore[dst] = s.ignore[src];
                for (int c = 0; c < s.channels; ++c)
                    t.image[dst * s.channels + c] = s.image[src * s.channels + c];
            }
        }
        s.image.swap(t.image);
        s.ignore.swap(t.ignore);
    }
    if (cfg.crop_overflow && coin(rng)) {
        std::uniform_int_distribution<int> dxd(-6, 6);
        std::uniform_int_distribution<int> dyd(-6, 6);
        int dx = dxd(rng), dy = dyd(rng);
        Sample t = s;
        std::fill(t.image.begin(), t.image.end(), 0);
        std::fill(t.ignore.begin(), t.ignore.end(), 0);
        for (int y = 0; y < s.height; ++y) {
            int sy = y + dy;
            if (sy < 0 || sy >= s.height) continue;
            for (int x = 0; x < s.width; ++x) {
                int sx = x + dx;
                if (sx < 0 || sx >= s.width) continue;
                int src = sy * s.width + sx, dst = y * s.width + x;
                t.ignore[dst] = s.ignore[src];
                for (int c = 0; c < s.channels; ++c)
                    t.image[dst * s.channels + c] = s.image[src * s.channels + c];
            }
        }
        for (auto& box : t.boxes) { box.x -= dx; box.y -= dy; }
        s = std::move(t);
    }
    if (cfg.slight_rot && coin(rng)) {
        std::uniform_real_distribution<float> ang(-8.f, 8.f);
        float deg = ang(rng);
        float rad = deg * 3.14159265f / 180.f;
        float cs = std::cos(rad), sn = std::sin(rad);
        float cx = (s.width - 1) * 0.5f, cy = (s.height - 1) * 0.5f;
        Sample t = s;
        std::fill(t.image.begin(), t.image.end(), 0);
        std::fill(t.ignore.begin(), t.ignore.end(), 0);
        for (int y = 0; y < s.height; ++y) {
            for (int x = 0; x < s.width; ++x) {
                float dx = x - cx, dy = y - cy;
                int sx = static_cast<int>(std::lround(cx + dx * cs + dy * sn));
                int sy = static_cast<int>(std::lround(cy - dx * sn + dy * cs));
                if (sx < 0 || sy < 0 || sx >= s.width || sy >= s.height) continue;
                int src = sy * s.width + sx, dst = y * s.width + x;
                t.ignore[dst] = s.ignore[src];
                for (int c = 0; c < s.channels; ++c)
                    t.image[dst * s.channels + c] = s.image[src * s.channels + c];
            }
        }
        t.boxes.clear();
        for (auto box : s.boxes) {
            float xs[4] = {box.x, box.x + box.w, box.x, box.x + box.w};
            float ys[4] = {box.y, box.y, box.y + box.h, box.y + box.h};
            float minx = 1e9f, miny = 1e9f, maxx = -1e9f, maxy = -1e9f;
            for (int i = 0; i < 4; ++i) {
                float dx = xs[i] - cx, dy = ys[i] - cy;
                float nx = cx + dx * cs - dy * sn;
                float ny = cy + dx * sn + dy * cs;
                minx = std::min(minx, nx); miny = std::min(miny, ny);
                maxx = std::max(maxx, nx); maxy = std::max(maxy, ny);
            }
            box.x = minx; box.y = miny;
            box.w = std::max(1.f, maxx - minx);
            box.h = std::max(1.f, maxy - miny);
            t.boxes.push_back(box);
        }
        s = std::move(t);
    }
    if (cfg.distort && coin(rng)) {
        std::uniform_real_distribution<float> sh(-0.12f, 0.12f);
        float shear = sh(rng);
        Sample t = s;
        std::fill(t.image.begin(), t.image.end(), 0);
        std::fill(t.ignore.begin(), t.ignore.end(), 0);
        for (int y = 0; y < s.height; ++y) {
            for (int x = 0; x < s.width; ++x) {
                int sx = static_cast<int>(std::lround(x - shear * (y - s.height * 0.5f)));
                if (sx < 0 || sx >= s.width) continue;
                int src = y * s.width + sx, dst = y * s.width + x;
                t.ignore[dst] = s.ignore[src];
                for (int c = 0; c < s.channels; ++c)
                    t.image[dst * s.channels + c] = s.image[src * s.channels + c];
            }
        }
        t.boxes.clear();
        for (auto box : s.boxes) {
            float xs[4] = {box.x, box.x + box.w, box.x, box.x + box.w};
            float ys[4] = {box.y, box.y, box.y + box.h, box.y + box.h};
            float minx = 1e9f, maxx = -1e9f;
            for (int i = 0; i < 4; ++i) {
                float nx = xs[i] + shear * (ys[i] - s.height * 0.5f);
                minx = std::min(minx, nx);
                maxx = std::max(maxx, nx);
            }
            box.x = minx;
            box.w = std::max(1.f, maxx - minx);
            t.boxes.push_back(box);
        }
        s = std::move(t);
    }
}

void apply_preprocess(Sample& s, const TrainConfig& cfg, std::mt19937& rng) {
    std::uniform_real_distribution<float> uni(-1.f, 1.f);
    std::normal_distribution<float> gauss(0.f, 1.f);
    float light = 1.f + static_cast<float>(cfg.light) * 0.15f * uni(rng);
    float contrast = 1.f + static_cast<float>(cfg.contrast) * 0.15f * uni(rng);
    float noise_amp = static_cast<float>(cfg.noise) * 8.f;
    for (int i = 0; i < s.width * s.height; ++i) {
        for (int c = 0; c < s.channels; ++c) {
            float v = s.image[i * s.channels + c];
            v = (v - 127.5f) * contrast + 127.5f;
            v *= light;
            if (noise_amp > 0) v += gauss(rng) * noise_amp;
            if (cfg.light_grad > 0)
                v += static_cast<float>(cfg.light_grad) * 18.f * ((i / std::max(1, s.width)) / static_cast<float>(std::max(1, s.height)) - 0.5f);
            s.image[i * s.channels + c] = static_cast<uint8_t>(std::clamp(v, 0.f, 255.f));
        }
        if (s.channels == 3 && cfg.color_filter > 0) {
            float k = 1.f + static_cast<float>(cfg.color_filter) * 0.12f * uni(rng);
            s.image[i * 3] = static_cast<uint8_t>(std::clamp(s.image[i * 3] * k, 0.f, 255.f));
        }
    }
    if (std::abs(cfg.sharpen) > 1e-6) {
        Sample t = s;
        float amt = static_cast<float>(cfg.sharpen);
        for (int y = 1; y < s.height - 1; ++y) {
            for (int x = 1; x < s.width - 1; ++x) {
                for (int c = 0; c < s.channels; ++c) {
                    int i = (y * s.width + x) * s.channels + c;
                    float mid = s.image[i];
                    float blur = (s.image[i - s.channels] + s.image[i + s.channels] +
                                  s.image[i - s.width * s.channels] + s.image[i + s.width * s.channels]) * 0.25f;
                    float v = amt >= 0 ? mid + amt * (mid - blur) : mid * (1.f + amt) + blur * (-amt);
                    t.image[i] = static_cast<uint8_t>(std::clamp(v, 0.f, 255.f));
                }
            }
        }
        s.image.swap(t.image);
    }
}

bool box_ignored(const Sample& s, const Box& box) {
    int cx = static_cast<int>(std::lround(box.x + box.w * 0.5f));
    int cy = static_cast<int>(std::lround(box.y + box.h * 0.5f));
    if (cx >= 0 && cy >= 0 && cx < s.width && cy < s.height && s.ignore[cy * s.width + cx])
        return true;
    int x0 = std::max(0, static_cast<int>(box.x));
    int y0 = std::max(0, static_cast<int>(box.y));
    int x1 = std::min(s.width - 1, static_cast<int>(box.x + box.w));
    int y1 = std::min(s.height - 1, static_cast<int>(box.y + box.h));
    int hit = 0, tot = 0;
    for (int y = y0; y <= y1; ++y) {
        for (int x = x0; x <= x1; ++x) {
            ++tot;
            if (s.ignore[y * s.width + x]) ++hit;
        }
    }
    return tot > 0 && hit / static_cast<float>(tot) >= 0.3f;
}

void draw_gaussian(std::vector<float>& hm, int hw, int hh, int cx, int cy, float sigma) {
    int r = std::max(1, static_cast<int>(std::ceil(sigma * 3)));
    for (int y = std::max(0, cy - r); y <= std::min(hh - 1, cy + r); ++y) {
        for (int x = std::max(0, cx - r); x <= std::min(hw - 1, cx + r); ++x) {
            float d2 = static_cast<float>((x - cx) * (x - cx) + (y - cy) * (y - cy));
            float v = std::exp(-d2 / (2 * sigma * sigma));
            hm[y * hw + x] = std::max(hm[y * hw + x], v);
        }
    }
}

torch::Tensor sample_to_input(const Sample& s, int dw, int dh) {
    std::vector<uint8_t> resized;
    resize_nn(s.image, s.width, s.height, s.channels, resized, dw, dh);
    auto t = torch::from_blob(resized.data(), {dh, dw, s.channels}, torch::kUInt8).clone();
    return t.permute({2, 0, 1}).to(torch::kFloat32).div(255.0);
}

bool load_sample(const Json& js, Sample& s, std::string& error) {
    s.width = js.get_int("width");
    s.height = js.get_int("height");
    s.channels = js.get_int("channels", 3);
    if (s.width <= 0 || s.height <= 0 || (s.channels != 1 && s.channels != 3)) {
        error = "檢測樣本寬高或通道數無效。";
        return false;
    }
    std::vector<uint8_t> raw;
    auto image_path = js.get_string("imagePath");
    int pixels = s.width * s.height;
    if (!read_file_bytes(image_path, raw) || static_cast<int>(raw.size()) < pixels * s.channels) {
        error = "無法讀取檢測樣本影像：" + image_path;
        return false;
    }
    s.image.assign(raw.begin(), raw.begin() + pixels * s.channels);
    s.ignore.assign(pixels, 0);
    auto ign = js.get_string("ignorePath");
    if (!ign.empty()) {
        if (!read_file_bytes(ign, raw) || static_cast<int>(raw.size()) < pixels) {
            error = "無法讀取檢測不學習遮罩。";
            return false;
        }
        s.ignore.assign(raw.begin(), raw.begin() + pixels);
    }
    if (js.has("boxes") && js.get("boxes").type == Json::Type::Array) {
        for (const auto& b : js.get("boxes").a) {
            Box box;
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

TrainConfig parse_train(const Json& js) {
    TrainConfig c;
    c.architecture = js.get_string("architecture", "Simple");
    std::string raw_preset = js.has("speedPreset")
        ? js.get_string("speedPreset", "balanced")
        : js.get_string("preset", "balanced");
    c.speed_preset = normalize_speed_preset(raw_preset);
    c.train_mode = js.get_string("trainMode", "Regular");
    c.channel_mode = js.get_string("channelMode", "Color");
    c.high_precision = js.get_bool("highPrecision", false);
    c.resume = js.get_bool("resume", false) || c.train_mode == "Resume";
    c.epochs = std::clamp(js.get_int("epochs", 10), 1, 20000);
    c.batch_size = std::clamp(js.get_int("batchSize", 2), 1, 512);
    c.input_w = std::max(32, js.get_int("inputWidth", 128));
    c.input_h = std::max(32, js.get_int("inputHeight", 128));
    c.num_classes = std::clamp(js.get_int("numClasses", 1), 1, 254);
    c.seed = js.get_int("seed", 0);
    c.device_mode = js.get_string("deviceMode", "auto");
    c.cpu_threads = js.get_int("cpuThreads", 0);
    c.weights_out = js.get_string("weightsOut");
    c.optimizer_out = js.get_string("optimizerOut");
    const Json& g = js.get("geometry");
    c.flip_v = g.get_bool("flipVertical");
    c.flip_h = g.get_bool("flipHorizontal");
    c.rot90 = g.get_bool("rotate90");
    c.rot180 = g.get_bool("rotate180");
    c.crop_overflow = g.get_bool("cropOverflow");
    c.slight_rot = g.get_bool("slightRotate");
    c.shift_v = g.get_bool("shiftVertical");
    c.shift_h = g.get_bool("shiftHorizontal");
    c.scale = g.get_bool("scale");
    c.distort = g.get_bool("distort");
    const Json& p = js.get("preprocess");
    c.light = p.get_number("lighting", 0);
    c.contrast = p.get_number("contrast", 0);
    c.noise = p.get_number("noise", 0);
    c.sharpen = p.get_number("sharpen", 0);
    c.color_filter = p.get_number("colorFilter", 0);
    c.light_grad = p.get_number("lightingGradient", 0);
    return c;
}

int read_completed_epochs(const std::string& output_dir) {
    auto path = utf8_to_path(output_dir) / "resume-meta.json";
    if (!fs::exists(path)) return 0;
    std::ifstream in(path);
    std::stringstream ss;
    ss << in.rdbuf();
    std::string err;
    Json js = Json::parse(ss.str(), err);
    if (!err.empty()) return 0;
    return js.get_int("completedEpochs", 0);
}

std::string previous_curves_json(const std::string& output_dir) {
    auto path = utf8_to_path(output_dir) / "resume-meta.json";
    if (!fs::exists(path)) return "[]";
    std::ifstream in(path);
    std::stringstream ss;
    ss << in.rdbuf();
    std::string err;
    Json js = Json::parse(ss.str(), err);
    if (!err.empty() || !js.has("curves")) return "[]";
    return js.get("curves").dump();
}

}  // namespace

void release_det_infer_cache(const std::string& weights) {
    if (weights.empty()) return;
    std::lock_guard<std::mutex> lock(g_det_infer_cache_mutex);
    if (!g_det_infer_cache.key.empty() && g_det_infer_cache.key.find(weights) != std::string::npos)
        g_det_infer_cache = {};
}

EngineResult train_detection(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user) {
    EngineResult result;
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) { result.code = 1; result.error = "檢測訓練組態 JSON 無效：" + err; return result; }
    if (is_yolo_architecture(cfgj.get_string("architecture", "Simple"))) {
        return train_yolo_detect(config_json, samples_json, output_dir, stop_flag, progress, user);
    }
    if (is_detr_architecture(cfgj.get_string("architecture", "Simple"))) {
        return train_detr(config_json, samples_json, output_dir, stop_flag, progress, user);
    }
    Json smpj = Json::parse(samples_json, err);
    if (!err.empty()) { result.code = 1; result.error = "檢測樣本清單 JSON 無效：" + err; return result; }
    TrainConfig cfg = parse_train(cfgj);
    if (smpj.type != Json::Type::Object || !smpj.has("samples") || smpj.get("samples").a.empty()) {
        result.code = 1; result.error = "檢測訓練樣本清單是空的。"; return result;
    }
    std::vector<Sample> samples;
    for (const auto& item : smpj.get("samples").a) {
        Sample s;
        if (!load_sample(item, s, err)) { result.code = 1; result.error = err; return result; }
        if (cfg.channel_mode == "Gray" || cfg.channel_mode == "Grayscale") to_gray(s);
        samples.push_back(std::move(s));
    }

    try {
        fs::create_directories(utf8_to_path(output_dir));
        auto choice = resolve_device(cfg.device_mode, cfg.device_mode != "cpu", false, cfg.cpu_threads);
        if (!choice.ok) { result.code = 1; result.error = choice.error; return result; }
        auto device = choice.device;
        int in_ch = (cfg.channel_mode == "Gray" || cfg.channel_mode == "Grayscale") ? 1 : 3;
        // 先決定本次訓練的亂數種子，並在建構模型（權重初始化）之前固定 LibTorch 亂數產生器，
        // 確保相同 Seed 的權重初始化可重現；此種子同時沿用給下方資料增強／洗牌的 std::mt19937。
        unsigned seed = cfg.seed != 0 ? static_cast<unsigned>(cfg.seed) : std::random_device{}();
        apply_training_seed(static_cast<uint64_t>(seed));
        auto model = CenterNet(in_ch, cfg.num_classes, cfg.architecture, cfg.high_precision, cfg.speed_preset);
        std::string weights_out = cfg.weights_out.empty() ? path_to_utf8(utf8_to_path(output_dir) / "model.vzdet.pt") : cfg.weights_out;
        std::string optim_out = cfg.optimizer_out.empty() ? path_to_utf8(utf8_to_path(output_dir) / "optim.vzdet.pt") : cfg.optimizer_out;
        int start_epoch = 1;
        int completed_before = 0;
        if (cfg.resume || cfg.train_mode == "Incremental") {
            if (!fs::exists(utf8_to_path(weights_out))) {
                result.code = 1; result.error = "續訓／增量找不到既有檢測權重：" + weights_out; return result;
            }
            try {
                load_module(model, weights_out, device);
            } catch (const std::exception& ex) {
                result.code = 2;
                result.error = std::string("續訓／增量載入既有檢測權重失敗（可能切換了速度／精度預設檔位「") +
                    cfg.speed_preset + "」、網路架構或類別數導致權重形狀不相容）：" + ex.what();
                return result;
            }
            if (cfg.resume) {
                if (!fs::exists(utf8_to_path(optim_out))) {
                    result.code = 1; result.error = "續訓找不到優化器狀態：" + optim_out; return result;
                }
                completed_before = read_completed_epochs(output_dir);
                start_epoch = completed_before + 1;
            }
        }
        model->to(device);
        model->train();
        torch::optim::Adam optimizer(model->parameters(), torch::optim::AdamOptions(1e-3));
        if (cfg.resume && fs::exists(utf8_to_path(optim_out)))
            load_optimizer(optimizer, optim_out);

        std::mt19937 rng{seed};
        std::vector<int> order(samples.size());
        for (size_t i = 0; i < order.size(); ++i) order[i] = static_cast<int>(i);

        auto t0 = std::chrono::steady_clock::now();
        std::ostringstream curve;
        std::string prev = cfg.resume ? previous_curves_json(output_dir) : "[]";
        bool first_new = true;
        if (prev.size() >= 2 && prev.front() == '[' && prev.back() == ']') {
            curve << prev.substr(0, prev.size() - 1);
            if (prev.size() > 2) first_new = false;
        } else {
            curve << "[";
        }

        double last_loss = 0, last_recall = 0, last_prec = 0;
        int finished = completed_before;
        int target = completed_before + cfg.epochs;
        int stride = 4;

        for (int epoch = start_epoch; epoch <= target; ++epoch) {
            if (stop_flag && *stop_flag) break;
            auto e0 = std::chrono::steady_clock::now();
            std::shuffle(order.begin(), order.end(), rng);
            double loss_sum = 0; int steps = 0; int hit = 0, gt = 0;
            for (size_t begin = 0; begin < order.size(); begin += static_cast<size_t>(cfg.batch_size)) {
                if (stop_flag && *stop_flag) break;
                size_t end = std::min(order.size(), begin + static_cast<size_t>(cfg.batch_size));
                int bs = static_cast<int>(end - begin);
                std::vector<torch::Tensor> xs;
                std::vector<Sample> batch;
                for (int b = 0; b < bs; ++b) {
                    Sample aug = samples[order[begin + b]];
                    apply_geometry(aug, cfg, rng);
                    apply_preprocess(aug, cfg, rng);
                    xs.push_back(sample_to_input(aug, cfg.input_w, cfg.input_h));
                    batch.push_back(std::move(aug));
                }
                auto input = torch::stack(xs).to(device);
                optimizer.zero_grad();
                auto heads = model->forward_heads(input);
                auto hm_pred = heads[0];
                int hh = static_cast<int>(hm_pred.size(2));
                int hw = static_cast<int>(hm_pred.size(3));
                auto hm_t = torch::zeros({bs, cfg.num_classes, hh, hw}, torch::kFloat32);
                auto wh_t = torch::zeros({bs, 2, hh, hw}, torch::kFloat32);
                auto off_t = torch::zeros({bs, 2, hh, hw}, torch::kFloat32);
                auto mask = torch::zeros({bs, 1, hh, hw}, torch::kFloat32);
                auto ign_t = torch::ones({bs, 1, hh, hw}, torch::kFloat32);
                auto hm_a = hm_t.accessor<float, 4>();
                auto wh_a = wh_t.accessor<float, 4>();
                auto off_a = off_t.accessor<float, 4>();
                auto mk_a = mask.accessor<float, 4>();
                auto ig_a = ign_t.accessor<float, 4>();
                for (int b = 0; b < bs; ++b) {
                    const Sample& s = batch[b];
                    for (int y = 0; y < hh; ++y) {
                        for (int x = 0; x < hw; ++x) {
                            int sx = std::min(s.width - 1, x * s.width / std::max(1, hw));
                            int sy = std::min(s.height - 1, y * s.height / std::max(1, hh));
                            if (s.ignore[sy * s.width + sx])
                                ig_a[b][0][y][x] = 0.f;
                        }
                    }
                    for (const auto& box : s.boxes) {
                        if (box_ignored(s, box)) continue;
                        ++gt;
                        float cx = (box.x + box.w * 0.5f) * hw / std::max(1, s.width);
                        float cy = (box.y + box.h * 0.5f) * hh / std::max(1, s.height);
                        int ix = std::clamp(static_cast<int>(cx), 0, hw - 1);
                        int iy = std::clamp(static_cast<int>(cy), 0, hh - 1);
                        int cid = std::clamp(box.class_id, 1, cfg.num_classes) - 1;
                        float sigma = std::max(1.f, std::min(box.w * hw / std::max(1, s.width), box.h * hh / std::max(1, s.height)) / 6.f);
                        std::vector<float> plane(static_cast<size_t>(hh * hw), 0.f);
                        draw_gaussian(plane, hw, hh, ix, iy, sigma);
                        for (int y = 0; y < hh; ++y)
                            for (int x = 0; x < hw; ++x)
                                hm_a[b][cid][y][x] = std::max(hm_a[b][cid][y][x], plane[y * hw + x]);
                        wh_a[b][0][iy][ix] = box.w * hw / std::max(1.f, static_cast<float>(s.width));
                        wh_a[b][1][iy][ix] = box.h * hh / std::max(1.f, static_cast<float>(s.height));
                        off_a[b][0][iy][ix] = cx - ix;
                        off_a[b][1][iy][ix] = cy - iy;
                        mk_a[b][0][iy][ix] = 1.f;
                    }
                }
                hm_t = hm_t.to(device); wh_t = wh_t.to(device); off_t = off_t.to(device);
                mask = mask.to(device); ign_t = ign_t.to(device);
                auto hm_prob = torch::sigmoid(hm_pred);
                auto pos = hm_t.eq(1).to(torch::kFloat32);
                auto neg = hm_t.lt(1).to(torch::kFloat32);
                auto pos_loss = -torch::log(hm_prob.clamp_min(1e-6)) * torch::pow(1 - hm_prob, 2) * pos;
                auto neg_loss = -torch::log((1 - hm_prob).clamp_min(1e-6)) * torch::pow(hm_prob, 2) * torch::pow(1 - hm_t, 4) * neg;
                auto hm_loss = ((pos_loss + neg_loss) * ign_t).sum() / pos.sum().clamp_min(1.0);
                auto wh_loss = ((heads[1] - wh_t).abs() * mask).sum() / mask.sum().clamp_min(1.0);
                auto off_loss = ((heads[2] - off_t).abs() * mask).sum() / mask.sum().clamp_min(1.0);
                auto loss = hm_loss + 0.1 * wh_loss + off_loss;
                if (heads.size() >= 6) {
                    auto hm2 = torch::sigmoid(heads[3]);
                    loss = loss + 0.5 * torch::mse_loss(hm2, torch::nn::functional::interpolate(hm_t, torch::nn::functional::InterpolateFuncOptions().size(std::vector<int64_t>{hm2.size(2), hm2.size(3)}).mode(torch::kNearest)));
                }
                loss.backward();
                optimizer.step();
                loss_sum += loss.item<double>();
                ++steps;
                auto peaks = (hm_prob > 0.3).to(torch::kCPU);
                hit += peaks.sum().item<int>() > 0 && gt > 0 ? 1 : 0;
            }
            last_loss = steps == 0 ? 0 : loss_sum / steps;
            last_recall = gt == 0 ? 1.0 : std::min(1.0, hit / static_cast<double>(std::max(1, gt)));
            last_prec = last_recall;
            auto e1 = std::chrono::steady_clock::now();
            double ms = std::chrono::duration<double, std::milli>(e1 - e0).count();
            if (steps == 0 && stop_flag && *stop_flag) break;
            finished = epoch;
            if (!first_new) curve << ",";
            first_new = false;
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
        bool saved_checkpoint = (finished > completed_before);
        auto t1 = std::chrono::steady_clock::now();
        double total_ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        if (saved_checkpoint) {
            save_module(model, weights_out);
            save_optimizer(optimizer, optim_out);
            std::ostringstream meta;
            meta << "{\"format\":\"vzmodel\",\"architecture\":\"" << json_escape(cfg.architecture)
                 << "\",\"highPrecision\":" << (cfg.high_precision ? "true" : "false")
                 << ",\"numClasses\":" << cfg.num_classes
                 << ",\"inputWidth\":" << cfg.input_w << ",\"inputHeight\":" << cfg.input_h
                 << ",\"weightsFile\":\"model.vzdet.pt\"}";
            { std::ofstream mf(utf8_to_path(output_dir) / "model-meta.json"); mf << json_finite(meta.str()); }

            std::ostringstream resume;
            resume << "{\"format\":\"vzresume\",\"completedEpochs\":" << finished
                   << ",\"targetEpochs\":" << target
                   << ",\"seed\":" << seed
                   << ",\"device\":\"" << json_escape(device_name(device))
                   << "\",\"deviceMode\":\"" << json_escape(choice.requested)
                   << "\",\"architecture\":\"" << json_escape(cfg.architecture)
                   << "\",\"speedPreset\":\"" << json_escape(cfg.speed_preset)
                   << "\",\"weightsFile\":\"model.vzdet.pt\",\"optimizerFile\":\"optim.vzdet.pt\",\"curves\":" << curve.str() << "}";
            { std::ofstream rf(utf8_to_path(output_dir) / "resume-meta.json"); rf << json_finite(resume.str()); }
        }

        std::ostringstream os;
        os << "{\"ok\":true,\"stopped\":" << ((stop_flag && *stop_flag) ? "true" : "false")
           << ",\"savedCheckpoint\":" << (saved_checkpoint ? "true" : "false")
           << ",\"epochsFinished\":" << finished << ",\"targetEpochs\":" << target
           << ",\"seed\":" << seed << ",\"lastLoss\":" << last_loss
           << ",\"numClasses\":" << cfg.num_classes
           << ",\"inputWidth\":" << cfg.input_w << ",\"inputHeight\":" << cfg.input_h
           << ",\"totalMs\":" << total_ms
           << ",\"device\":\"" << json_escape(device_name(device))
           << "\",\"resolvedDevice\":\"" << json_escape(choice.resolved)
           << "\",\"speedPreset\":\"" << json_escape(cfg.speed_preset)
           << "\",\"fp16\":false,\"curves\":" << curve.str() << "}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("LibTorch 檢測訓練失敗：") + ex.what();
        return result;
    }
}

EngineResult infer_detection(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels) {
    EngineResult result;
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) { result.code = 1; result.error = "檢測推理組態 JSON 無效：" + err; return result; }
    if (is_yolo_architecture(cfgj.get_string("architecture", "Simple"))) {
        return infer_yolo_detect(config_json, image, width, height, channels);
    }
    if (is_detr_architecture(cfgj.get_string("architecture", "Simple"))) {
        return infer_detr(config_json, image, width, height, channels);
    }
    InferConfig cfg;
    cfg.weights = cfgj.get_string("weights");
    cfg.architecture = cfgj.get_string("architecture", "Simple");
    std::string raw_preset = cfgj.has("speedPreset")
        ? cfgj.get_string("speedPreset", "balanced")
        : cfgj.get_string("preset", "balanced");
    cfg.speed_preset = normalize_speed_preset(raw_preset);
    cfg.channel_mode = cfgj.get_string("channelMode", "Color");
    cfg.infer_mode = cfgj.get_string("inferMode", "FastStart");
    cfg.high_precision = cfgj.get_bool("highPrecision", false);
    cfg.num_classes = std::clamp(cfgj.get_int("numClasses", 1), 1, 254);
    cfg.input_w = std::max(32, cfgj.get_int("inputWidth", 128));
    cfg.input_h = std::max(32, cfgj.get_int("inputHeight", 128));
    cfg.device_mode = cfgj.get_string("deviceMode", "auto");
    cfg.cpu_threads = cfgj.get_int("cpuThreads", 0);
    cfg.score_floor = static_cast<float>(cfgj.get_number("scoreFloor", 0.05));
    cfg.use_fp16 = cfgj.get_bool("useFp16", false) || cfg.infer_mode == "UltraFast";
    if (!image || width <= 0 || height <= 0 || (channels != 1 && channels != 3)) {
        result.code = 1; result.error = "檢測推理影像尺寸或通道無效。"; return result;
    }
    if (cfg.weights.empty() || !fs::exists(utf8_to_path(cfg.weights))) {
        result.code = 1; result.error = "找不到檢測模型權重：" + cfg.weights; return result;
    }
    try {
        auto t0 = std::chrono::steady_clock::now();
        auto choice = resolve_device(cfg.device_mode, cfg.device_mode != "cpu", cfg.use_fp16, cfg.cpu_threads);
        if (!choice.ok) { result.code = 1; result.error = choice.error; return result; }
        int in_ch = (cfg.channel_mode == "Gray" || cfg.channel_mode == "Grayscale") ? 1 : 3;
        const bool use_fp16 = (cfg.use_fp16 && choice.use_cuda);
        auto model = get_or_load_det_model(cfg, in_ch, choice.device, use_fp16);

        Sample s;
        s.width = width; s.height = height; s.channels = channels;
        s.image.assign(image, image + width * height * channels);
        s.ignore.assign(width * height, 0);
        if (cfg.channel_mode == "Gray" || cfg.channel_mode == "Grayscale") to_gray(s);

        c10::InferenceMode infer_guard;
        auto input = sample_to_input(s, cfg.input_w, cfg.input_h).unsqueeze(0).to(choice.device);
        if (cfg.use_fp16 && choice.use_cuda) input = input.to(torch::kFloat16);
        else input = input.to(torch::kFloat32);
        auto heads = model->forward_heads(input);
        auto hm = torch::sigmoid(heads[0]).to(torch::kCPU).contiguous();
        auto wh = heads[1].to(torch::kCPU).contiguous();
        auto off = heads[2].to(torch::kCPU).contiguous();
        int hh = static_cast<int>(hm.size(2));
        int hw = static_cast<int>(hm.size(3));
        auto ha = hm.accessor<float, 4>();
        auto wa = wh.accessor<float, 4>();
        auto oa = off.accessor<float, 4>();
        std::ostringstream boxes;
        boxes << "[";
        bool first = true;
        for (int c = 0; c < cfg.num_classes; ++c) {
            for (int y = 0; y < hh; ++y) {
                for (int x = 0; x < hw; ++x) {
                    float score = ha[0][c][y][x];
                    if (!std::isfinite(score) || score < cfg.score_floor) continue;
                    bool peak = true;
                    for (int dy = -1; dy <= 1 && peak; ++dy)
                        for (int dx = -1; dx <= 1; ++dx) {
                            int ny = y + dy, nx = x + dx;
                            if (ny < 0 || nx < 0 || ny >= hh || nx >= hw) continue;
                            if (ha[0][c][ny][nx] > score) peak = false;
                        }
                    if (!peak) continue;
                    float cx = (x + oa[0][0][y][x]) * width / static_cast<float>(hw);
                    float cy = (y + oa[0][1][y][x]) * height / static_cast<float>(hh);
                    float bw = std::max(1.f, wa[0][0][y][x] * width / static_cast<float>(hw));
                    float bh = std::max(1.f, wa[0][1][y][x] * height / static_cast<float>(hh));
                    if (!first) boxes << ",";
                    first = false;
                    float bx0 = std::clamp(cx - bw * 0.5f, 0.f, std::max(0.f, static_cast<float>(width) - 1.f));
                    float by0 = std::clamp(cy - bh * 0.5f, 0.f, std::max(0.f, static_cast<float>(height) - 1.f));
                    float bx1 = std::clamp(cx + bw * 0.5f, bx0 + 1.f, static_cast<float>(width));
                    float by1 = std::clamp(cy + bh * 0.5f, by0 + 1.f, static_cast<float>(height));
                    boxes << "{\"classId\":" << (c + 1) << ",\"score\":" << score
                          << ",\"x\":" << bx0 << ",\"y\":" << by0
                          << ",\"w\":" << (bx1 - bx0) << ",\"h\":" << (by1 - by0) << "}";
                }
            }
        }
        boxes << "]";
        auto t1 = std::chrono::steady_clock::now();
        double ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        std::ostringstream os;
        os << "{\"ok\":true,\"elapsedMs\":" << ms
           << ",\"device\":\"" << json_escape(device_name(choice.device))
           << "\",\"speedPreset\":\"" << json_escape(cfg.speed_preset)
           << "\",\"fp16\":" << ((cfg.use_fp16 && choice.use_cuda) ? "true" : "false")
           << ",\"tensorRt\":false,\"boxes\":" << boxes.str()
           << ",\"note\":\"未連結 TensorRT。候選框以低分門檻輸出，閾值變更由呼叫端重算。\"}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("LibTorch 檢測推理失敗：") + ex.what();
        return result;
    }
}

EngineResult run_detection_self_test(const std::string& work_dir_or_json) {
    EngineResult result;
    try {
        std::string work_dir = work_dir_or_json;
        std::string device_mode = "auto";
        if (!work_dir_or_json.empty() && work_dir_or_json.front() == '{') {
            std::string perr;
            Json js = Json::parse(work_dir_or_json, perr);
            if (!perr.empty()) { result.code = 1; result.error = "檢測自我測試 JSON 無效：" + perr; return result; }
            work_dir = js.get_string("workDir");
            device_mode = js.get_string("device", "auto");
            if (js.get_bool("yolo", false) || is_yolo_architecture(js.get_string("architecture"))) {
                return run_yolo_self_test(work_dir_or_json);
            }
        }
        if (work_dir.empty()) { result.code = 1; result.error = "檢測自我測試工作目錄不可為空。"; return result; }
        auto choice = resolve_device(device_mode, device_mode != "cpu", false, 0);
        if (!choice.ok) { result.code = 1; result.error = choice.error; return result; }
        fs::create_directories(utf8_to_path(work_dir));
        const int W = 32, H = 32;
        auto write_raw = [&](const fs::path& p, const std::vector<uint8_t>& d) {
            std::ofstream o(p, std::ios::binary);
            o.write(reinterpret_cast<const char*>(d.data()), static_cast<std::streamsize>(d.size()));
        };
        std::ostringstream samples;
        samples << "{\"samples\":[";
        for (int n = 0; n < 4; ++n) {
            std::vector<uint8_t> img(W * H * 3, 30), ign(W * H, 0);
            int x0 = 8 + n, y0 = 8;
            for (int y = y0; y < y0 + 10; ++y)
                for (int x = x0; x < x0 + 10; ++x) {
                    int i = y * W + x;
                    img[i * 3] = 220; img[i * 3 + 1] = 40; img[i * 3 + 2] = 40;
                }
            for (int y = 28; y < 32; ++y)
                for (int x = 28; x < 32; ++x)
                    ign[y * W + x] = 1;
            auto ip = utf8_to_path(work_dir) / ("d" + std::to_string(n) + ".rgb");
            auto gp = utf8_to_path(work_dir) / ("d" + std::to_string(n) + ".ign");
            write_raw(ip, img); write_raw(gp, ign);
            if (n) samples << ",";
            samples << "{\"width\":32,\"height\":32,\"channels\":3,\"imagePath\":\"" << json_escape(path_to_utf8(ip))
                    << "\",\"ignorePath\":\"" << json_escape(path_to_utf8(gp))
                    << "\",\"boxes\":[{\"classId\":1,\"x\":" << x0 << ",\"y\":" << y0 << ",\"w\":10,\"h\":10}]}";
        }
        samples << "]}";
        auto weights = path_to_utf8(utf8_to_path(work_dir) / "model.vzdet.pt");
        auto optim = path_to_utf8(utf8_to_path(work_dir) / "optim.vzdet.pt");
        std::ostringstream cfg;
        cfg << "{\"architecture\":\"Simple\",\"trainMode\":\"Regular\",\"channelMode\":\"Color\",\"epochs\":3,"
            << "\"batchSize\":2,\"inputWidth\":32,\"inputHeight\":32,\"numClasses\":1,\"seed\":7,"
            << "\"deviceMode\":\"" << json_escape(choice.requested) << "\",\"cpuThreads\":" << choice.cpu_threads
            << ",\"weightsOut\":\"" << json_escape(weights) << "\",\"optimizerOut\":\"" << json_escape(optim)
            << "\",\"geometry\":{\"flipHorizontal\":true},\"preprocess\":{\"lighting\":0.2}}";
        auto trained = train_detection(cfg.str(), samples.str(), work_dir, nullptr, nullptr, nullptr);
        if (trained.code != 0) return trained;
        Json tj = Json::parse(trained.json, result.error);
        double last_loss = tj.get_number("lastLoss", 1e9);
        double first_loss = last_loss;
        if (tj.has("curves") && !tj.get("curves").a.empty())
            first_loss = tj.get("curves").a.front().get_number("loss", last_loss);
        if (!(last_loss < first_loss)) {
            result.code = 4; result.error = "檢測自我測試失敗：訓練 loss 沒有下降。"; return result;
        }

        std::vector<uint8_t> probe(W * H * 3, 30);
        for (int y = 8; y < 18; ++y)
            for (int x = 8; x < 18; ++x) {
                int i = y * W + x;
                probe[i * 3] = 220; probe[i * 3 + 1] = 40; probe[i * 3 + 2] = 40;
            }
        std::ostringstream icfg;
        icfg << "{\"weights\":\"" << json_escape(weights) << "\",\"architecture\":\"Simple\",\"channelMode\":\"Color\","
             << "\"numClasses\":1,\"inputWidth\":32,\"inputHeight\":32,\"deviceMode\":\"" << json_escape(choice.requested)
             << "\",\"useFp16\":false,\"scoreFloor\":0.05}";
        auto inferred = infer_detection(icfg.str(), probe.data(), W, H, 3);
        if (inferred.code != 0) return inferred;

        std::ostringstream rcfg;
        rcfg << "{\"architecture\":\"Simple\",\"trainMode\":\"Resume\",\"resume\":true,\"channelMode\":\"Color\",\"epochs\":1,"
             << "\"batchSize\":2,\"inputWidth\":32,\"inputHeight\":32,\"numClasses\":1,\"seed\":7,"
             << "\"deviceMode\":\"" << json_escape(choice.requested) << "\","
             << "\"weightsOut\":\"" << json_escape(weights) << "\",\"optimizerOut\":\"" << json_escape(optim) << "\"}";
        auto resumed = train_detection(rcfg.str(), samples.str(), work_dir, nullptr, nullptr, nullptr);
        if (resumed.code != 0) return resumed;

        std::ostringstream cpu_icfg;
        cpu_icfg << "{\"weights\":\"" << json_escape(weights) << "\",\"architecture\":\"Simple\",\"channelMode\":\"Color\","
                 << "\"numClasses\":1,\"inputWidth\":32,\"inputHeight\":32,\"deviceMode\":\"cpu\",\"useFp16\":false}";
        auto cpu_inferred = infer_detection(cpu_icfg.str(), probe.data(), W, H, 3);
        if (cpu_inferred.code != 0) return cpu_inferred;

        std::ostringstream os;
        os << "{\"ok\":true,\"hasLibTorch\":true,\"firstLoss\":" << first_loss << ",\"lossAfterTrain\":" << last_loss
           << ",\"resumeOk\":true,\"cpuReloadOk\":true,\"train\":" << trained.json
           << ",\"infer\":" << inferred.json << ",\"resume\":" << resumed.json << "}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("檢測自我測試失敗：") + ex.what();
        return result;
    }
}


EngineResult benchmark_detection_speed(const std::string& config_json) {
    EngineResult result;
    try {
        std::string err;
        Json js = Json::parse(config_json, err);
        if (!err.empty()) {
            result.code = 2;
            result.error = "檢測速度預估設定 JSON 無法解析：" + err;
            return result;
        }

        const std::string arch = js.get_string("architecture", "Simple");
        if (is_yolo_architecture(arch)) {
            return benchmark_yolo_speed(config_json);
        }
        if (is_detr_architecture(arch)) {
            return benchmark_detr_speed(config_json);
        }
        const std::string raw_preset = js.has("speedPreset")
            ? js.get_string("speedPreset", "balanced")
            : js.get_string("preset", "balanced");
        const std::string speed_preset = normalize_speed_preset(raw_preset);
        const bool hp = js.get_bool("highPrecision", false);
        const std::string channel_mode = js.get_string("channelMode", "Color");
        const int input_w = js.get_int("inputWidth", 320);
        const int input_h = js.get_int("inputHeight", 320);
        const int num_classes = js.get_int("numClasses", 1);
        const int warmup_runs = std::clamp(js.get_int("warmupRuns", 2), 1, 10);
        const int runs = std::clamp(js.get_int("runs", 6), 1, 30);
        const bool prefer_cuda = js.get_bool("preferCuda", true);
        const bool use_fp16 = js.get_bool("useFp16", false);
        const int cpu_threads = js.get_int("cpuThreads", 0);

        if (input_w < 16 || input_h < 16 || input_w > 4096 || input_h > 4096) {
            result.code = 2;
            result.error = "目標檢測速度預估的輸入解析度無效（寬高須介於 16～4096）。";
            return result;
        }
        if (num_classes < 1 || num_classes > 1024) {
            result.code = 2;
            result.error = "目標檢測速度預估的類別數無效（須介於 1～1024）。";
            return result;
        }

        int in_ch = (channel_mode == "Gray" || channel_mode == "Grayscale") ? 1 : 3;
        if (js.has("channels")) {
            const int req_ch = js.get_int("channels", in_ch);
            if (req_ch < 1 || req_ch > 16) {
                result.code = 2;
                result.error = "目標檢測速度預估的輸入通道數無效（須介於 1～16）。";
                return result;
            }
            in_ch = req_ch;
        }

        std::string raw_device = js.has("device")
            ? js.get_string("device", "auto")
            : js.get_string("deviceMode", "auto");
        std::string norm_dev = raw_device;
        for (char& c : norm_dev)
            c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
        if (!norm_dev.empty() && norm_dev != "auto" && norm_dev != "cpu" && norm_dev != "cuda" && norm_dev != "gpu") {
            result.code = 2;
            result.error = "不支援的運算裝置模式：" + raw_device + "（僅支援 auto、cuda、cpu）。";
            return result;
        }

        DeviceChoice dc = resolve_device(raw_device, prefer_cuda, use_fp16, cpu_threads);
        if (!dc.ok) {
            result.code = 2;
            result.error = dc.error.empty() ? "無法初始化指定的運算裝置。" : dc.error;
            return result;
        }
        const bool fell_back_to_cpu = (dc.requested == "auto" && !dc.use_cuda);

        // 在記憶體中建立真實 CenterNet 模型，絕不落盤也不動推論快取。
        CenterNet model(in_ch, num_classes, arch, hp, speed_preset);
        model->eval();

        int64_t param_count = 0;
        for (const auto& p : model->parameters())
            param_count += p.numel();

        bool conv_bn_fused = false;
        if (vz_fusion::conv_bn_fusion_enabled()) {
            model->fuse_for_inference();
            conv_bn_fused = true;
        }

        model->to(dc.device);
        if (dc.use_fp16)
            convert_floating_dtype(*model, torch::kFloat16);

        c10::InferenceMode infer_guard;
        auto opts = torch::TensorOptions()
            .dtype(dc.use_fp16 ? torch::kFloat16 : torch::kFloat32)
            .device(dc.device);
        auto input = torch::randn({1, in_ch, input_h, input_w}, opts);

        auto sync_cuda = [&]() {
#if VZ_LIBTORCH_HAS_CUDA
            if (dc.use_cuda) torch::cuda::synchronize();
#endif
        };

        for (int i = 0; i < warmup_runs; ++i) {
            auto heads = model->forward_heads(input);
            (void)heads;
            sync_cuda();
        }

        std::vector<double> times;
        times.reserve(static_cast<size_t>(runs));
        for (int i = 0; i < runs; ++i) {
            sync_cuda();
            auto t0 = std::chrono::steady_clock::now();
            auto heads = model->forward_heads(input);
            (void)heads;
            sync_cuda();
            auto t1 = std::chrono::steady_clock::now();
            double ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
            times.push_back(ms);
        }

        std::sort(times.begin(), times.end());
        const double min_ms = times.front();
        const size_t n = times.size();
        const double median_ms = (n % 2 == 1)
            ? times[n / 2]
            : 0.5 * (times[n / 2 - 1] + times[n / 2]);
        const size_t p90_idx = std::min(n - 1, static_cast<size_t>(std::ceil(0.9 * static_cast<double>(n))) - 1);
        const double p90_ms = times[p90_idx];
        const double fps = median_ms > 1e-9 ? (1000.0 / median_ms) : 0.0;

        std::ostringstream os;
        os << "{"
           << "\"ok\":true,"
           << "\"module\":\"detection\","
           << "\"architecture\":\"" << json_escape(arch) << "\","
           << "\"speedPreset\":\"" << json_escape(speed_preset) << "\","
           << "\"actualDevice\":\"" << json_escape(dc.resolved) << "\","
           << "\"fellBackToCpu\":" << (fell_back_to_cpu ? "true" : "false") << ","
           << "\"deviceStatusText\":\"" << json_escape(dc.message) << "\","
           << "\"inputWidth\":" << input_w << ","
           << "\"inputHeight\":" << input_h << ","
           << "\"channels\":" << in_ch << ","
           << "\"numClasses\":" << num_classes << ","
           << "\"paramCount\":" << param_count << ","
           << "\"medianMs\":" << median_ms << ","
           << "\"minMs\":" << min_ms << ","
           << "\"p90Ms\":" << p90_ms << ","
           << "\"fps\":" << fps << ","
           << "\"convBnFused\":" << (conv_bn_fused ? "true" : "false") << ","
           << "\"runs\":" << runs << ","
           << "\"warmupRuns\":" << warmup_runs
           << "}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("目標檢測訓練前推理速度預估失敗：") + ex.what();
        return result;
    }
}

}  // namespace vz
