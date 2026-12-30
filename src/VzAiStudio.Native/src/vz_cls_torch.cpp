#include "vz_json.h"
#include "vz_seg_engine.h"
#include "vz_torch_runtime.h"
#include "vz_conv_bn_fusion.h"
#include "vz_partial_load.h"

#include <torch/torch.h>

#include <algorithm>
#include <chrono>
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

struct Sample {
    int width = 0, height = 0, channels = 3;
    int class_id = 1;
    std::vector<uint8_t> image;
    std::vector<uint8_t> ref_image;
    bool has_ref = false;
};

struct TrainConfig {
    std::string architecture = "Fast";
    std::string train_mode = "Regular";
    std::string channel_mode = "Color";
    bool resume = false;
    bool detect_small = false;
    bool contrastive = false;
    int epochs = 10;
    int batch_size = 8;
    int input_w = 64;
    int input_h = 64;
    int num_classes = 2;
    int seed = 0;
    std::string device_mode = "auto";
    int cpu_threads = 0;
    std::string weights_out;
    std::string optimizer_out;
    double learning_rate = 1e-3;
    bool partial_load = false;
    std::string pretrained_channel_mode;
    int pretrained_num_classes = 0;
    std::string pretrained_architecture;
    bool flip_v = false, flip_h = false, rot90 = false, rot180 = false;
    bool crop_overflow = false, slight_rot = false, shift_v = false, shift_h = false, scale = false, distort = false;
    double light = 0, contrast = 0, noise = 0, sharpen = 0, color_filter = 0, light_grad = 0;
};

struct InferConfig {
    std::string weights;
    std::string architecture = "Fast";
    std::string channel_mode = "Color";
    std::string infer_mode = "FastStart";
    int num_classes = 2;
    int input_w = 64;
    int input_h = 64;
    bool use_fp16 = false;
    bool detect_small = false;
    std::string device_mode = "auto";
    int cpu_threads = 0;
};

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

struct ResBlockImpl : torch::nn::Module {
    ConvBn c1{nullptr}, c2{nullptr};
    torch::nn::Conv2d skip{nullptr};
    bool use_skip = false;
    ResBlockImpl(int in_ch, int out_ch, int stride = 1) {
        c1 = register_module("c1", ConvBn(in_ch, out_ch, 3, stride));
        c2 = register_module("c2", ConvBn(out_ch, out_ch, 3, 1));
        use_skip = in_ch != out_ch || stride != 1;
        if (use_skip)
            skip = register_module("skip", torch::nn::Conv2d(torch::nn::Conv2dOptions(in_ch, out_ch, 1).stride(stride).bias(false)));
    }
    torch::Tensor forward(torch::Tensor x) {
        auto y = c2->forward(c1->forward(x));
        auto s = use_skip ? skip(x) : x;
        return torch::relu(y + s);
    }

    /// 僅供推論載入後呼叫（skip 投影卷積沒有 BN，不需融合）。
    void fuse_for_inference() {
        if (!c1.is_empty()) c1->fuse_for_inference();
        if (!c2.is_empty()) c2->fuse_for_inference();
    }
};
TORCH_MODULE(ResBlock);

/// 殘差分類網路。FineGrained 另加局部細節分支與多尺度注意力池化。
struct ClsNetImpl : torch::nn::Module {
    ConvBn stem{nullptr};
    ResBlock r1{nullptr}, r2{nullptr}, r3{nullptr}, r4{nullptr};
    ConvBn local{nullptr};
    torch::nn::Linear fc{nullptr};
    torch::nn::Linear attn{nullptr};
    int feat_ch = 64;
    int in_ch = 3;
    bool fine = false;
    bool deep = false;

    ClsNetImpl(int input_channels, int classes, const std::string& arch) {
        in_ch = input_channels;
        fine = arch == "FineGrained";
        deep = arch == "HighPrecision" || fine;
        int b = arch == "Fast" ? 16 : 24;
        feat_ch = deep ? b * 4 : b * 2;
        stem = register_module("stem", ConvBn(in_ch, b, 3, 2));
        r1 = register_module("r1", ResBlock(b, b, 1));
        r2 = register_module("r2", ResBlock(b, b * 2, 2));
        r3 = register_module("r3", ResBlock(b * 2, feat_ch, 2));
        if (deep)
            r4 = register_module("r4", ResBlock(feat_ch, feat_ch, 1));
        if (fine) {
            local = register_module("local", ConvBn(feat_ch, feat_ch, 3, 1));
            attn = register_module("attn", torch::nn::Linear(feat_ch, 1));
        }
        fc = register_module("fc", torch::nn::Linear(feat_ch, classes));
    }

    torch::Tensor features(torch::Tensor x) {
        x = r1->forward(stem->forward(x));
        x = r2->forward(x);
        x = r3->forward(x);
        if (deep) x = r4->forward(x);
        if (fine) {
            auto loc = local->forward(x);
            x = x + loc;
        }
        return x;
    }

    torch::Tensor pool(torch::Tensor feat) {
        if (!fine) {
            return feat.mean({2, 3});
        }
        // 多尺度注意力池化：全域平均與注意力加權平均混合。
        auto gap = feat.mean({2, 3});
        auto flat = feat.flatten(2).transpose(1, 2);  // N, HW, C
        auto score = attn(flat).squeeze(-1);          // N, HW
        auto w = torch::softmax(score, 1).unsqueeze(-1);
        auto att = (flat * w).sum(1);
        return 0.5 * (gap + att);
    }

    torch::Tensor forward(torch::Tensor x) {
        return fc(pool(features(x)));
    }
};
TORCH_MODULE(ClsNet);

void save_module(ClsNet& model, const std::string& path) {
    model->to(torch::kCPU);
    torch::serialize::OutputArchive archive;
    model->save(archive);
    { std::ofstream out(utf8_to_path(path), std::ios::binary); if (!out) throw std::runtime_error("無法寫入模型檔：" + path); archive.save_to(out); }
}

void load_module(ClsNet& model, const std::string& path, const torch::Device& device) {
    torch::serialize::InputArchive archive;
    { std::ifstream in(utf8_to_path(path), std::ios::binary); if (!in) throw std::runtime_error("無法讀取模型檔：" + path); archive.load_from(in, device); }
    model->load(archive);
    model->to(device);
}

bool try_load_cls(ClsNet& model, const std::string& path, const torch::Device& device) {
    try {
        load_module(model, path, device);
        return true;
    } catch (...) {
        return false;
    }
}

PartialLoadReport load_pretrained_cls(ClsNet& dest, const TrainConfig& cfg, const std::string& path, const torch::Device& device) {
    PartialLoadReport report;
    if (try_load_cls(dest, path, device)) {
        report.full_load = true;
        report.summary_zh = "母模型結構完全相符，已整份載入。";
        return report;
    }
    if (!cfg.partial_load) {
        throw std::runtime_error("無法整份載入分類預訓練權重，且未啟用部分載入：" + path);
    }
    const std::string src_arch = cfg.pretrained_architecture.empty() ? cfg.architecture : cfg.pretrained_architecture;
    std::vector<int> channels;
    auto ch_of = [](const std::string& mode) {
        return (mode == "Gray" || mode == "Grayscale") ? 1 : 3;
    };
    if (!cfg.pretrained_channel_mode.empty()) channels.push_back(ch_of(cfg.pretrained_channel_mode));
    channels.push_back(ch_of(cfg.channel_mode));
    channels.push_back(1);
    channels.push_back(3);
    std::vector<int> class_try;
    if (cfg.pretrained_num_classes >= 2) class_try.push_back(cfg.pretrained_num_classes);
    class_try.push_back(cfg.num_classes);
    for (int c = 2; c <= 32; ++c) class_try.push_back(c);

    ClsNet src{nullptr};
    bool loaded = false;
    for (int in_ch : channels) {
        for (int classes : class_try) {
            try {
                src = ClsNet(in_ch, classes, src_arch);
            } catch (...) {
                continue;
            }
            if (try_load_cls(src, path, device)) {
                loaded = true;
                break;
            }
        }
        if (loaded) break;
    }
    if (!loaded) {
        throw std::runtime_error("無法讀取分類母模型權重，部分載入失敗：" + path);
    }
    report = transfer_matching_state(dest, src);
    dest->to(device);
    return report;
}

void save_optimizer(torch::optim::Adam& optimizer, const std::string& path) {
    // LibTorch 2.9.1：以檔案 API 保存完整優化器狀態，供中斷續訓載入。
    { std::ofstream out(utf8_to_path(path), std::ios::binary); if (!out) throw std::runtime_error(std::string("無法寫入最佳化器：") + path); torch::save(optimizer, out); }
}

void load_optimizer(torch::optim::Adam& optimizer, const std::string& path) {
    { std::ifstream in(utf8_to_path(path), std::ios::binary); if (!in) throw std::runtime_error(std::string("無法讀取最佳化器：") + path); torch::load(optimizer, in); }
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

torch::Tensor sample_to_input(const Sample& s, int dw, int dh, bool detect_small) {
    std::vector<uint8_t> resized;
    if (detect_small && s.width > dw && s.height > dh) {
        int x0 = (s.width - dw) / 2, y0 = (s.height - dh) / 2;
        resized.resize(static_cast<size_t>(dw * dh * s.channels));
        for (int y = 0; y < dh; ++y)
            for (int x = 0; x < dw; ++x)
                for (int c = 0; c < s.channels; ++c)
                    resized[(y * dw + x) * s.channels + c] = s.image[((y0 + y) * s.width + (x0 + x)) * s.channels + c];
    } else {
        resize_nn(s.image, s.width, s.height, s.channels, resized, dw, dh);
    }
    auto t = torch::from_blob(resized.data(), {dh, dw, s.channels}, torch::kUInt8).clone();
    return t.permute({2, 0, 1}).to(torch::kFloat32).div(255.0);
}

void remap_cls(Sample& s, const std::vector<uint8_t>& src) {
    s.image = src;
}

void apply_aug(Sample& s, const TrainConfig& cfg, std::mt19937& rng) {
    std::uniform_int_distribution<int> coin(0, 1);
    auto flip_h = [&]() {
        for (int y = 0; y < s.height; ++y)
            for (int x = 0; x < s.width / 2; ++x)
                for (int c = 0; c < s.channels; ++c)
                    std::swap(s.image[(y * s.width + x) * s.channels + c], s.image[(y * s.width + (s.width - 1 - x)) * s.channels + c]);
    };
    auto flip_v = [&]() {
        for (int y = 0; y < s.height / 2; ++y)
            for (int x = 0; x < s.width; ++x)
                for (int c = 0; c < s.channels; ++c)
                    std::swap(s.image[(y * s.width + x) * s.channels + c], s.image[((s.height - 1 - y) * s.width + x) * s.channels + c]);
    };
    if (cfg.flip_h && coin(rng)) flip_h();
    if (cfg.flip_v && coin(rng)) flip_v();
    if (cfg.rot180 && coin(rng)) { flip_h(); flip_v(); }
    if (cfg.rot90 && coin(rng)) {
        Sample t = s;
        t.width = s.height;
        t.height = s.width;
        t.image.assign(static_cast<size_t>(t.width * t.height * t.channels), 0);
        for (int y = 0; y < s.height; ++y) {
            for (int x = 0; x < s.width; ++x) {
                int nx = s.height - 1 - y;
                int ny = x;
                for (int c = 0; c < s.channels; ++c)
                    t.image[(ny * t.width + nx) * t.channels + c] = s.image[(y * s.width + x) * s.channels + c];
            }
        }
        s = std::move(t);
    }
    if (cfg.shift_h || cfg.shift_v || (cfg.crop_overflow && coin(rng))) {
        std::uniform_int_distribution<int> dxd((cfg.shift_h || cfg.crop_overflow) ? -4 : 0, (cfg.shift_h || cfg.crop_overflow) ? 4 : 0);
        std::uniform_int_distribution<int> dyd((cfg.shift_v || cfg.crop_overflow) ? -4 : 0, (cfg.shift_v || cfg.crop_overflow) ? 4 : 0);
        int dx = dxd(rng), dy = dyd(rng);
        std::vector<uint8_t> dst(s.image.size(), 0);
        for (int y = 0; y < s.height; ++y) {
            int ny = y + dy;
            if (ny < 0 || ny >= s.height) continue;
            for (int x = 0; x < s.width; ++x) {
                int nx = x + dx;
                if (nx < 0 || nx >= s.width) continue;
                for (int c = 0; c < s.channels; ++c)
                    dst[(ny * s.width + nx) * s.channels + c] = s.image[(y * s.width + x) * s.channels + c];
            }
        }
        remap_cls(s, dst);
    }
    if (cfg.scale && coin(rng)) {
        std::uniform_real_distribution<float> sc(0.85f, 1.15f);
        float k = sc(rng);
        float cx = (s.width - 1) * 0.5f, cy = (s.height - 1) * 0.5f;
        std::vector<uint8_t> dst(s.image.size(), 0);
        for (int y = 0; y < s.height; ++y) {
            for (int x = 0; x < s.width; ++x) {
                int sx = static_cast<int>(std::lround(cx + (x - cx) / std::max(1e-6f, k)));
                int sy = static_cast<int>(std::lround(cy + (y - cy) / std::max(1e-6f, k)));
                if (sx < 0 || sy < 0 || sx >= s.width || sy >= s.height) continue;
                for (int c = 0; c < s.channels; ++c)
                    dst[(y * s.width + x) * s.channels + c] = s.image[(sy * s.width + sx) * s.channels + c];
            }
        }
        remap_cls(s, dst);
    }
    if (cfg.slight_rot && coin(rng)) {
        std::uniform_real_distribution<float> ang(-8.f, 8.f);
        float rad = ang(rng) * 3.14159265f / 180.f;
        float cs = std::cos(rad), sn = std::sin(rad);
        float cx = (s.width - 1) * 0.5f, cy = (s.height - 1) * 0.5f;
        std::vector<uint8_t> dst(s.image.size(), 0);
        for (int y = 0; y < s.height; ++y) {
            for (int x = 0; x < s.width; ++x) {
                float dx = x - cx, dy = y - cy;
                int sx = static_cast<int>(std::lround(cx + dx * cs + dy * sn));
                int sy = static_cast<int>(std::lround(cy - dx * sn + dy * cs));
                if (sx < 0 || sy < 0 || sx >= s.width || sy >= s.height) continue;
                for (int c = 0; c < s.channels; ++c)
                    dst[(y * s.width + x) * s.channels + c] = s.image[(sy * s.width + sx) * s.channels + c];
            }
        }
        remap_cls(s, dst);
    }
    if (cfg.distort && coin(rng)) {
        std::uniform_real_distribution<float> sh(-0.12f, 0.12f);
        float shear = sh(rng);
        std::vector<uint8_t> dst(s.image.size(), 0);
        for (int y = 0; y < s.height; ++y) {
            for (int x = 0; x < s.width; ++x) {
                int sx = static_cast<int>(std::lround(x - shear * (y - s.height * 0.5f)));
                if (sx < 0 || sx >= s.width) continue;
                for (int c = 0; c < s.channels; ++c)
                    dst[(y * s.width + x) * s.channels + c] = s.image[(y * s.width + sx) * s.channels + c];
            }
        }
        remap_cls(s, dst);
    }
    std::uniform_real_distribution<float> uni(-1.f, 1.f);
    std::normal_distribution<float> gauss(0.f, 1.f);
    float light = 1.f + static_cast<float>(cfg.light) * 0.15f * uni(rng);
    float contrast = 1.f + static_cast<float>(cfg.contrast) * 0.15f * uni(rng);
    float noise_amp = static_cast<float>(cfg.noise) * 8.f;
    for (int i = 0; i < s.width * s.height; ++i) {
        for (int c = 0; c < s.channels; ++c) {
            int idx = i * s.channels + c;
            float v = s.image[idx];
            v = (v - 127.5f) * contrast + 127.5f;
            v *= light;
            if (noise_amp > 0) v += gauss(rng) * noise_amp;
            if (cfg.light_grad > 0)
                v += static_cast<float>(cfg.light_grad) * 18.f * ((i / std::max(1, s.width)) / static_cast<float>(std::max(1, s.height)) - 0.5f);
            s.image[idx] = static_cast<uint8_t>(std::clamp(v, 0.f, 255.f));
        }
        if (s.channels == 3 && cfg.color_filter > 0) {
            float k = 1.f + static_cast<float>(cfg.color_filter) * 0.12f * uni(rng);
            s.image[i * 3] = static_cast<uint8_t>(std::clamp(s.image[i * 3] * k, 0.f, 255.f));
        }
    }
    if (std::abs(cfg.sharpen) > 1e-6) {
        std::vector<uint8_t> dst = s.image;
        float amt = static_cast<float>(cfg.sharpen);
        for (int y = 1; y < s.height - 1; ++y) {
            for (int x = 1; x < s.width - 1; ++x) {
                for (int c = 0; c < s.channels; ++c) {
                    int i = (y * s.width + x) * s.channels + c;
                    float mid = s.image[i];
                    float blur = (s.image[i - s.channels] + s.image[i + s.channels] +
                                  s.image[i - s.width * s.channels] + s.image[i + s.width * s.channels]) * 0.25f;
                    float v = amt >= 0 ? mid + amt * (mid - blur) : mid * (1.f + amt) + blur * (-amt);
                    dst[i] = static_cast<uint8_t>(std::clamp(v, 0.f, 255.f));
                }
            }
        }
        s.image.swap(dst);
    }
}

bool load_sample(const Json& js, Sample& s, std::string& error) {
    s.width = js.get_int("width");
    s.height = js.get_int("height");
    s.channels = js.get_int("channels", 3);
    s.class_id = std::max(1, js.get_int("classId", 1));
    if (s.width <= 0 || s.height <= 0 || (s.channels != 1 && s.channels != 3)) {
        error = "分類樣本寬高或通道數無效。";
        return false;
    }
    std::vector<uint8_t> raw;
    auto image_path = js.get_string("imagePath");
    int pixels = s.width * s.height;
    if (!read_file_bytes(image_path, raw) || static_cast<int>(raw.size()) < pixels * s.channels) {
        error = "無法讀取分類樣本影像：" + image_path;
        return false;
    }
    s.image.assign(raw.begin(), raw.begin() + pixels * s.channels);
    auto ref = js.get_string("referencePath");
    if (!ref.empty()) {
        if (!read_file_bytes(ref, raw) || static_cast<int>(raw.size()) < pixels * s.channels) {
            error = "無法讀取分類參考圖。";
            return false;
        }
        s.ref_image.assign(raw.begin(), raw.begin() + pixels * s.channels);
        s.has_ref = true;
    }
    return true;
}

TrainConfig parse_train(const Json& js) {
    TrainConfig c;
    c.architecture = js.get_string("architecture", "Fast");
    c.train_mode = js.get_string("trainMode", "Regular");
    c.channel_mode = js.get_string("channelMode", "Color");
    c.resume = js.get_bool("resume", false) || c.train_mode == "Resume";
    c.detect_small = js.get_bool("detectSmallObjects", false);
    c.contrastive = js.get_bool("contrastive", false);
    c.epochs = std::clamp(js.get_int("epochs", 10), 1, 20000);
    c.batch_size = std::clamp(js.get_int("batchSize", 8), 1, 512);
    c.input_w = std::clamp(js.get_int("inputWidth", 64), 32, 10240);
    c.input_h = std::clamp(js.get_int("inputHeight", 64), 32, 10240);
    c.num_classes = std::clamp(js.get_int("numClasses", 2), 2, 254);
    c.seed = js.get_int("seed", 0);
    c.device_mode = js.get_string("deviceMode", "auto");
    c.cpu_threads = js.get_int("cpuThreads", 0);
    c.weights_out = js.get_string("weightsOut");
    c.optimizer_out = js.get_string("optimizerOut");
    {
        double raw_lr = js.get_number("learningRate", 1e-3);
        if (!std::isfinite(raw_lr) || raw_lr <= 0.0) raw_lr = 1e-3;
        c.learning_rate = std::clamp(raw_lr, 1e-6, 1.0);
    }
    c.partial_load = js.get_bool("partialLoad", false);
    c.pretrained_channel_mode = js.get_string("pretrainedChannelMode");
    c.pretrained_num_classes = js.get_int("pretrainedNumClasses", 0);
    c.pretrained_architecture = js.get_string("pretrainedArchitecture");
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
    std::stringstream ss; ss << in.rdbuf();
    std::string err;
    Json js = Json::parse(ss.str(), err);
    return err.empty() ? js.get_int("completedEpochs", 0) : 0;
}

std::string previous_curves_json(const std::string& output_dir) {
    auto path = utf8_to_path(output_dir) / "resume-meta.json";
    if (!fs::exists(path)) return "[]";
    std::ifstream in(path);
    std::stringstream ss; ss << in.rdbuf();
    std::string err;
    Json js = Json::parse(ss.str(), err);
    if (!err.empty() || !js.has("curves")) return "[]";
    return js.get("curves").dump();
}

}  // namespace

EngineResult train_classification(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user) {
    EngineResult result;
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) { result.code = 1; result.error = "分類訓練組態 JSON 無效：" + err; return result; }
    Json smpj = Json::parse(samples_json, err);
    if (!err.empty()) { result.code = 1; result.error = "分類樣本清單 JSON 無效：" + err; return result; }
    TrainConfig cfg = parse_train(cfgj);
    if (smpj.type != Json::Type::Object || !smpj.has("samples") || smpj.get("samples").a.empty()) {
        result.code = 1; result.error = "分類訓練樣本清單是空的。"; return result;
    }
    std::vector<Sample> samples;
    bool any_ref = false;
    for (const auto& item : smpj.get("samples").a) {
        Sample s;
        if (!load_sample(item, s, err)) { result.code = 1; result.error = err; return result; }
        if (cfg.channel_mode == "Gray" || cfg.channel_mode == "Grayscale") to_gray(s);
        any_ref = any_ref || s.has_ref;
        samples.push_back(std::move(s));
    }
    if (cfg.contrastive && !any_ref) {
        result.code = 1;
        result.error = "對比學習僅適用「樣本圖＋缺陷圖」混合圖。目前是單圖專案，已拒絕訓練。";
        return result;
    }

    try {
        fs::create_directories(utf8_to_path(output_dir));
        auto choice = resolve_device(cfg.device_mode, cfg.device_mode != "cpu", false, cfg.cpu_threads);
        if (!choice.ok) { result.code = 1; result.error = choice.error; return result; }
        int in_ch = (cfg.channel_mode == "Gray" || cfg.channel_mode == "Grayscale") ? 1 : 3;
        if (cfg.contrastive) in_ch *= 2;
        // 先決定本次訓練的亂數種子，並在建構模型（權重初始化）之前固定 LibTorch 亂數產生器，
        // 確保相同 Seed 的權重初始化可重現；此種子同時沿用給下方資料增強／洗牌的 std::mt19937。
        unsigned seed = cfg.seed != 0 ? static_cast<unsigned>(cfg.seed) : std::random_device{}();
        apply_training_seed(static_cast<uint64_t>(seed));
        auto model = ClsNet(in_ch, cfg.num_classes, cfg.architecture);
        std::string weights_out = cfg.weights_out.empty() ? path_to_utf8(utf8_to_path(output_dir) / "model.vzcls.pt") : cfg.weights_out;
        std::string optim_out = cfg.optimizer_out.empty() ? path_to_utf8(utf8_to_path(output_dir) / "optim.vzcls.pt") : cfg.optimizer_out;
        int completed_before = 0;
        int start_epoch = 1;
        PartialLoadReport partial_report;
        if (cfg.resume || cfg.train_mode == "Incremental") {
            if (!fs::exists(utf8_to_path(weights_out))) {
                result.code = 1; result.error = "續訓／增量找不到既有分類權重：" + weights_out; return result;
            }
            if (cfg.resume) {
                load_module(model, weights_out, choice.device);
            } else {
                partial_report = load_pretrained_cls(model, cfg, weights_out, choice.device);
            }
            if (cfg.resume) {
                if (!fs::exists(utf8_to_path(optim_out))) {
                    result.code = 1; result.error = "續訓找不到分類優化器狀態：" + optim_out; return result;
                }
                completed_before = read_completed_epochs(output_dir);
                start_epoch = completed_before + 1;
            }
        }
        model->to(choice.device);
        model->train();
        torch::optim::Adam optimizer(model->parameters(), torch::optim::AdamOptions(cfg.learning_rate));
        if (cfg.resume && fs::exists(utf8_to_path(optim_out)))
            load_optimizer(optimizer, optim_out);

        std::mt19937 rng{seed};
        std::vector<int> order(samples.size());
        for (size_t i = 0; i < order.size(); ++i) order[i] = static_cast<int>(i);

        std::ostringstream curve;
        std::string prev = cfg.resume ? previous_curves_json(output_dir) : "[]";
        bool first_new = true;
        if (prev.size() >= 2 && prev.front() == '[' && prev.back() == ']') {
            curve << prev.substr(0, prev.size() - 1);
            if (prev.size() > 2) first_new = false;
        } else curve << "[";

        double last_loss = 0, last_acc = 0;
        int finished = completed_before;
        int target = completed_before + cfg.epochs;
        auto t0 = std::chrono::steady_clock::now();

        for (int epoch = start_epoch; epoch <= target; ++epoch) {
            if (stop_flag && *stop_flag) break;
            auto e0 = std::chrono::steady_clock::now();
            std::shuffle(order.begin(), order.end(), rng);
            double loss_sum = 0; int steps = 0, correct = 0, seen = 0;
            for (size_t begin = 0; begin < order.size(); begin += static_cast<size_t>(cfg.batch_size)) {
                if (stop_flag && *stop_flag) break;
                size_t end = std::min(order.size(), begin + static_cast<size_t>(cfg.batch_size));
                int bs = static_cast<int>(end - begin);
                std::vector<torch::Tensor> xs;
                auto labels = torch::empty({bs}, torch::kInt64);
                auto la = labels.accessor<int64_t, 1>();
                for (int b = 0; b < bs; ++b) {
                    Sample aug = samples[order[begin + b]];
                    apply_aug(aug, cfg, rng);
                    auto img = sample_to_input(aug, cfg.input_w, cfg.input_h, cfg.detect_small);
                    if (cfg.contrastive) {
                        Sample ref = aug;
                        if (aug.has_ref) ref.image = aug.ref_image;
                        auto rt = sample_to_input(ref, cfg.input_w, cfg.input_h, cfg.detect_small);
                        img = torch::cat({img, rt}, 0);
                    }
                    xs.push_back(img);
                    la[b] = std::clamp(aug.class_id, 1, cfg.num_classes) - 1;
                }
                auto input = torch::stack(xs).to(choice.device);
                auto target_t = labels.to(choice.device);
                optimizer.zero_grad();
                auto logits = model->forward(input);
                auto loss = torch::nn::functional::cross_entropy(logits, target_t);
                if (cfg.contrastive) {
                    auto feat = model->features(input);
                    auto pooled = model->pool(feat);
                    loss = loss + 0.05 * pooled.pow(2).mean();
                }
                loss.backward();
                optimizer.step();
                loss_sum += loss.item<double>();
                ++steps;
                auto pred = logits.argmax(1).to(torch::kCPU);
                auto pa = pred.accessor<int64_t, 1>();
                for (int b = 0; b < bs; ++b) {
                    if (pa[b] == la[b]) ++correct;
                    ++seen;
                }
            }
            last_loss = steps == 0 ? 0 : loss_sum / steps;
            last_acc = seen == 0 ? 0 : correct / static_cast<double>(seen);
            auto e1 = std::chrono::steady_clock::now();
            double ms = std::chrono::duration<double, std::milli>(e1 - e0).count();
            finished = epoch;
            if (steps == 0 && stop_flag && *stop_flag) break;
            if (!first_new) curve << ",";
            first_new = false;
            curve << "{\"epoch\":" << epoch << ",\"loss\":" << last_loss << ",\"accuracy\":" << last_acc
                  << ",\"error\":" << (1.0 - last_acc) << ",\"elapsedMs\":" << ms << "}";
            if (progress) {
                std::ostringstream pj;
                pj << "{\"epoch\":" << epoch << ",\"loss\":" << last_loss << ",\"accuracy\":" << last_acc << "}";
                auto s = pj.str();
                progress(epoch, target, last_loss, last_acc, 1.0 - last_acc, s.c_str(), user);
            }
        }
        curve << "]";
        bool saved_checkpoint = (finished > completed_before);
        auto t1 = std::chrono::steady_clock::now();
        double total_ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        if (saved_checkpoint) {
            save_module(model, weights_out);
            save_optimizer(optimizer, optim_out);
            std::ostringstream resume;
            resume << "{\"format\":\"vzresume\",\"completedEpochs\":" << finished << ",\"targetEpochs\":" << target
                   << ",\"seed\":" << seed << ",\"device\":\"" << json_escape(device_name(choice.device))
                   << "\",\"architecture\":\"" << json_escape(cfg.architecture)
                   << "\",\"weightsFile\":\"model.vzcls.pt\",\"optimizerFile\":\"optim.vzcls.pt\",\"curves\":" << curve.str() << "}";
            { std::ofstream rf(utf8_to_path(output_dir) / "resume-meta.json"); rf << json_finite(resume.str()); }
            std::ostringstream meta;
            meta << "{\"format\":\"vzmodel\",\"architecture\":\"" << json_escape(cfg.architecture)
                 << "\",\"channelMode\":\"" << json_escape(cfg.channel_mode)
                 << "\",\"numClasses\":" << cfg.num_classes << ",\"inputWidth\":" << cfg.input_w
                 << ",\"inputHeight\":" << cfg.input_h << ",\"weightsFile\":\"model.vzcls.pt\"}";
            { std::ofstream mf(utf8_to_path(output_dir) / "model-meta.json"); mf << json_finite(meta.str()); }
        }

        std::ostringstream os;
        os << "{\"ok\":true,\"stopped\":" << ((stop_flag && *stop_flag) ? "true" : "false")
           << ",\"savedCheckpoint\":" << (saved_checkpoint ? "true" : "false")
           << ",\"epochsFinished\":" << finished << ",\"targetEpochs\":" << target
           << ",\"seed\":" << seed << ",\"lastLoss\":" << last_loss << ",\"lastAccuracy\":" << last_acc
           << ",\"numClasses\":" << cfg.num_classes << ",\"inputWidth\":" << cfg.input_w << ",\"inputHeight\":" << cfg.input_h
           << ",\"totalMs\":" << total_ms << ",\"device\":\"" << json_escape(device_name(choice.device))
           << "\",\"fp16\":false,";
        if (!partial_report.summary_zh.empty())
            os << partial_load_json_fields(partial_report) << ",";
        os << "\"curves\":" << curve.str() << "}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("LibTorch 分類訓練失敗：") + ex.what();
        return result;
    }
}

EngineResult infer_classification(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    float* out_cam,
    int out_cam_len) {
    EngineResult result;
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) { result.code = 1; result.error = "分類推理組態 JSON 無效：" + err; return result; }
    InferConfig cfg;
    cfg.weights = cfgj.get_string("weights");
    cfg.architecture = cfgj.get_string("architecture", "Fast");
    cfg.channel_mode = cfgj.get_string("channelMode", "Color");
    cfg.infer_mode = cfgj.get_string("inferMode", "FastStart");
    cfg.num_classes = std::clamp(cfgj.get_int("numClasses", 2), 2, 254);
    cfg.input_w = std::clamp(cfgj.get_int("inputWidth", 64), 32, 10240);
    cfg.input_h = std::clamp(cfgj.get_int("inputHeight", 64), 32, 10240);
    cfg.device_mode = cfgj.get_string("deviceMode", "auto");
    cfg.cpu_threads = cfgj.get_int("cpuThreads", 0);
    cfg.detect_small = cfgj.get_bool("detectSmallObjects", false);
    cfg.use_fp16 = cfgj.get_bool("useFp16", false) || cfg.infer_mode == "UltraFast";
    if (!image || !out_cam || width <= 0 || height <= 0 || out_cam_len < width * height) {
        result.code = 1; result.error = "分類推理緩衝或影像尺寸無效。"; return result;
    }
    if (cfg.weights.empty() || !fs::exists(utf8_to_path(cfg.weights))) {
        result.code = 1; result.error = "找不到分類模型權重：" + cfg.weights; return result;
    }
    try {
        auto t0 = std::chrono::steady_clock::now();
        auto choice = resolve_device(cfg.device_mode, cfg.device_mode != "cpu", cfg.use_fp16, cfg.cpu_threads);
        if (!choice.ok) { result.code = 1; result.error = choice.error; return result; }
        int in_ch = (cfg.channel_mode == "Gray" || cfg.channel_mode == "Grayscale") ? 1 : 3;
        auto model = ClsNet(in_ch, cfg.num_classes, cfg.architecture);
        load_module(model, cfg.weights, choice.device);
        model->eval();
        convert_floating_dtype(*model, (cfg.use_fp16 && choice.use_cuda) ? torch::kFloat16 : torch::kFloat32);

        Sample s;
        s.width = width; s.height = height; s.channels = channels;
        s.image.assign(image, image + width * height * channels);
        if (cfg.channel_mode == "Gray" || cfg.channel_mode == "Grayscale") to_gray(s);

        c10::InferenceMode infer_guard;
        auto input = sample_to_input(s, cfg.input_w, cfg.input_h, cfg.detect_small).unsqueeze(0).to(choice.device);
        if (cfg.use_fp16 && choice.use_cuda) input = input.to(torch::kFloat16);
        else input = input.to(torch::kFloat32);
        auto feat = model->features(input);
        auto logits = model->fc(model->pool(feat));
        auto prob = torch::softmax(logits.to(torch::kFloat32), 1).to(torch::kCPU).contiguous();
        int pred = static_cast<int>(prob.argmax(1).item<int64_t>());
        auto pa = prob.accessor<float, 2>();

        // 真實 CAM：最後一層特徵圖與對應類別權重。
        auto feat_cpu = feat.to(torch::kCPU).to(torch::kFloat32).contiguous();
        auto weight = model->fc->weight.to(torch::kCPU).to(torch::kFloat32).contiguous();
        int C = static_cast<int>(feat_cpu.size(1));
        int fh = static_cast<int>(feat_cpu.size(2));
        int fw = static_cast<int>(feat_cpu.size(3));
        auto fa = feat_cpu.accessor<float, 4>();
        auto wa = weight.accessor<float, 2>();
        std::vector<float> cam(static_cast<size_t>(fh * fw), 0.f);
        float cmin = 1e9f, cmax = -1e9f;
        for (int y = 0; y < fh; ++y) {
            for (int x = 0; x < fw; ++x) {
                float sum = 0;
                for (int c = 0; c < C; ++c)
                    sum += wa[pred][c] * fa[0][c][y][x];
                sum = std::max(0.f, sum);
                cam[y * fw + x] = sum;
                cmin = std::min(cmin, sum);
                cmax = std::max(cmax, sum);
            }
        }
        float span = std::max(1e-6f, cmax - cmin);
        for (int y = 0; y < height; ++y) {
            int sy = std::min(fh - 1, y * fh / height);
            for (int x = 0; x < width; ++x) {
                int sx = std::min(fw - 1, x * fw / width);
                out_cam[y * width + x] = (cam[sy * fw + sx] - cmin) / span;
            }
        }

        auto t1 = std::chrono::steady_clock::now();
        double ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        std::ostringstream scores;
        scores << "[";
        for (int i = 0; i < cfg.num_classes; ++i) {
            if (i) scores << ",";
            scores << pa[0][i];
        }
        scores << "]";
        std::ostringstream os;
        os << "{\"ok\":true,\"classId\":" << (pred + 1) << ",\"confidence\":" << pa[0][pred]
           << ",\"scores\":" << scores.str() << ",\"elapsedMs\":" << ms
           << ",\"device\":\"" << json_escape(device_name(choice.device))
           << "\",\"fp16\":" << ((cfg.use_fp16 && choice.use_cuda) ? "true" : "false")
           << ",\"tensorRt\":false,\"cam\":true}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("LibTorch 分類推理失敗：") + ex.what();
        return result;
    }
}

EngineResult run_classification_self_test(const std::string& work_dir_or_json) {
    EngineResult result;
    try {
        std::string work_dir = work_dir_or_json;
        std::string device_mode = "auto";
        if (!work_dir_or_json.empty() && work_dir_or_json.front() == '{') {
            std::string perr;
            Json js = Json::parse(work_dir_or_json, perr);
            if (!perr.empty()) { result.code = 1; result.error = "分類自我測試 JSON 無效：" + perr; return result; }
            work_dir = js.get_string("workDir");
            device_mode = js.get_string("device", "auto");
        }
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
        for (int n = 0; n < 6; ++n) {
            std::vector<uint8_t> img(W * H * 3, 20);
            int cls = (n % 2) + 1;
            for (int y = 0; y < H; ++y)
                for (int x = 0; x < W; ++x) {
                    int i = y * W + x;
                    if (cls == 1) { img[i * 3] = 200; img[i * 3 + 1] = 30; img[i * 3 + 2] = 30; }
                    else { img[i * 3] = 30; img[i * 3 + 1] = 30; img[i * 3 + 2] = 200; }
                }
            auto ip = utf8_to_path(work_dir) / ("c" + std::to_string(n) + ".rgb");
            write_raw(ip, img);
            if (n) samples << ",";
            samples << "{\"width\":32,\"height\":32,\"channels\":3,\"classId\":" << cls
                    << ",\"imagePath\":\"" << json_escape(path_to_utf8(ip)) << "\"}";
        }
        samples << "]}";
        auto weights = path_to_utf8(utf8_to_path(work_dir) / "model.vzcls.pt");
        auto optim = path_to_utf8(utf8_to_path(work_dir) / "optim.vzcls.pt");
        std::ostringstream cfg;
        cfg << "{\"architecture\":\"Fast\",\"trainMode\":\"Regular\",\"channelMode\":\"Color\",\"epochs\":6,"
            << "\"batchSize\":6,\"inputWidth\":32,\"inputHeight\":32,\"numClasses\":2,\"seed\":11,"
            << "\"deviceMode\":\"" << json_escape(choice.requested) << "\","
            << "\"weightsOut\":\"" << json_escape(weights) << "\",\"optimizerOut\":\"" << json_escape(optim) << "\"}";
        auto trained = train_classification(cfg.str(), samples.str(), work_dir, nullptr, nullptr, nullptr);
        if (trained.code != 0) return trained;
        Json tj = Json::parse(trained.json, result.error);
        double last_loss = tj.get_number("lastLoss", 1e9);
        double first_loss = last_loss;
        if (tj.has("curves") && !tj.get("curves").a.empty())
            first_loss = tj.get("curves").a.front().get_number("loss", last_loss);
        if (!(last_loss < first_loss)) {
            result.code = 4; result.error = "分類自我測試失敗：訓練 loss 沒有下降。"; return result;
        }
        std::vector<uint8_t> probe(W * H * 3, 20);
        for (int i = 0; i < W * H; ++i) { probe[i * 3] = 200; probe[i * 3 + 1] = 30; probe[i * 3 + 2] = 30; }
        std::vector<float> cam(W * H, 0.f);
        std::ostringstream icfg;
        icfg << "{\"weights\":\"" << json_escape(weights) << "\",\"architecture\":\"Fast\",\"channelMode\":\"Color\","
             << "\"numClasses\":2,\"inputWidth\":32,\"inputHeight\":32,\"deviceMode\":\"" << json_escape(choice.requested) << "\"}";
        auto inferred = infer_classification(icfg.str(), probe.data(), W, H, 3, cam.data(), static_cast<int>(cam.size()));
        if (inferred.code != 0) return inferred;
        float cam_max = *std::max_element(cam.begin(), cam.end());
        if (!(cam_max > 0)) {
            result.code = 4; result.error = "分類自我測試失敗：CAM 熱力圖沒有有效激活。"; return result;
        }
        std::ostringstream rcfg;
        rcfg << "{\"architecture\":\"Fast\",\"trainMode\":\"Resume\",\"resume\":true,\"epochs\":1,\"batchSize\":6,"
             << "\"inputWidth\":32,\"inputHeight\":32,\"numClasses\":2,\"deviceMode\":\"" << json_escape(choice.requested)
             << "\",\"weightsOut\":\"" << json_escape(weights) << "\",\"optimizerOut\":\"" << json_escape(optim) << "\"}";
        auto resumed = train_classification(rcfg.str(), samples.str(), work_dir, nullptr, nullptr, nullptr);
        if (resumed.code != 0) return resumed;
        std::vector<float> cpu_cam(W * H, 0.f);
        std::ostringstream cpu_icfg;
        cpu_icfg << "{\"weights\":\"" << json_escape(weights) << "\",\"architecture\":\"Fast\",\"numClasses\":2,"
                 << "\"inputWidth\":32,\"inputHeight\":32,\"deviceMode\":\"cpu\"}";
        auto cpu_inferred = infer_classification(cpu_icfg.str(), probe.data(), W, H, 3, cpu_cam.data(), static_cast<int>(cpu_cam.size()));
        if (cpu_inferred.code != 0) return cpu_inferred;
        std::ostringstream os;
        os << "{\"ok\":true,\"hasLibTorch\":true,\"firstLoss\":" << first_loss << ",\"lossAfterTrain\":" << last_loss
           << ",\"camMax\":" << cam_max << ",\"resumeOk\":true,\"cpuReloadOk\":true,\"train\":" << trained.json
           << ",\"infer\":" << inferred.json << "}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("分類自我測試失敗：") + ex.what();
        return result;
    }
}

}  // namespace vz
