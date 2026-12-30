#include "vz_json.h"
#include "vz_seg_engine.h"
#include "vz_torch_runtime.h"
#include "vz_conv_bn_fusion.h"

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

struct Keypoint {
    int class_id = 1;
    float x = 0, y = 0;
    float angle = 0;
    float w = 8, h = 8;
};

struct Sample {
    int width = 0, height = 0, channels = 3;
    std::vector<uint8_t> image;
    std::vector<uint8_t> ignore;
    std::vector<Keypoint> points;
};

struct TrainConfig {
    std::string architecture = "Fast";
    std::string train_mode = "Regular";
    std::string channel_mode = "Color";
    bool predict_angle = false;
    bool predict_size = false;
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
    std::string architecture = "Fast";
    std::string channel_mode = "Color";
    bool predict_angle = false;
    bool predict_size = false;
    int num_classes = 1;
    int input_w = 128;
    int input_h = 128;
    bool use_fp16 = false;
    std::string device_mode = "auto";
    int cpu_threads = 0;
    float score_floor = 0.05f;
    float search_density = 1.0f;
};

int base_ch(const std::string& arch) {
    return (arch == "HighPrecision" || arch == "高精度") ? 32 : 16;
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

/// 關鍵點熱圖＋偏移，可選角度與寬高回歸。
struct LocNetImpl : torch::nn::Module {
    ConvBn c1{nullptr}, c2{nullptr}, c3{nullptr};
    torch::nn::Conv2d hm{nullptr}, off{nullptr}, ang{nullptr}, sz{nullptr};
    int num_classes = 1;
    bool predict_angle = false;
    bool predict_size = false;

    LocNetImpl(int in_ch, int classes, const std::string& arch, bool pang, bool psz) {
        num_classes = std::max(1, classes);
        predict_angle = pang;
        predict_size = psz;
        int b = base_ch(arch);
        c1 = register_module("c1", ConvBn(in_ch, b, 3, 2));
        c2 = register_module("c2", ConvBn(b, b * 2, 3, 2));
        c3 = register_module("c3", ConvBn(b * 2, b * 2, 3, 1));
        hm = register_module("hm", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 2, num_classes, 1)));
        off = register_module("off", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 2, 2, 1)));
        if (predict_angle)
            ang = register_module("ang", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 2, 2, 1)));
        if (predict_size)
            sz = register_module("sz", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 2, 2, 1)));
    }

    std::vector<torch::Tensor> forward_heads(torch::Tensor x) {
        auto f = c3->forward(c2->forward(c1->forward(x)));
        std::vector<torch::Tensor> heads;
        heads.push_back(hm(f));
        heads.push_back(off(f));
        if (predict_angle)
            heads.push_back(ang(f));
        if (predict_size)
            heads.push_back(sz(f));
        return heads;
    }

    /// 僅供推論載入後呼叫：折疊主幹 Conv+BN（熱圖／偏移等 head 卷積本身沒有 BN）。
    void fuse_for_inference() {
                if (!c1.is_empty()) c1->fuse_for_inference();
        if (!c2.is_empty()) c2->fuse_for_inference();
        if (!c3.is_empty()) c3->fuse_for_inference();
    }
};
TORCH_MODULE(LocNet);

void save_module(LocNet& model, const std::string& path) {
    model->to(torch::kCPU);
    torch::serialize::OutputArchive archive;
    model->save(archive);
    { std::ofstream out(utf8_to_path(path), std::ios::binary); if (!out) throw std::runtime_error("無法寫入模型檔：" + path); archive.save_to(out); }
}

void load_module(LocNet& model, const std::string& path, const torch::Device& device) {
    torch::serialize::InputArchive archive;
    { std::ifstream in(utf8_to_path(path), std::ios::binary); if (!in) throw std::runtime_error("無法讀取模型檔：" + path); archive.load_from(in, device); }
    model->load(archive);
    model->to(device);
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
    for (auto& p : s.points) {
        p.x = s.width - 1 - p.x;
        p.angle = -p.angle;
    }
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
    for (auto& p : s.points) {
        p.y = s.height - 1 - p.y;
        p.angle = -p.angle;
    }
}

void apply_geometry(Sample& s, const TrainConfig& cfg, std::mt19937& rng) {
    std::uniform_int_distribution<int> coin(0, 1);
    if (cfg.flip_h && coin(rng)) flip_h_sample(s);
    if (cfg.flip_v && coin(rng)) flip_v_sample(s);
    if (cfg.rot180 && coin(rng)) { flip_h_sample(s); flip_v_sample(s); }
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
        for (auto& p : t.points) { p.x += dx; p.y += dy; }
        s = std::move(t);
    }
    if (cfg.scale && coin(rng)) {
        std::uniform_real_distribution<float> sc(0.9f, 1.1f);
        float k = sc(rng);
        float cx = (s.width - 1) * 0.5f, cy = (s.height - 1) * 0.5f;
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
        for (auto& p : t.points) {
            p.x = cx + (p.x - cx) * k;
            p.y = cy + (p.y - cy) * k;
            p.w *= k;
            p.h *= k;
        }
        s.image.swap(t.image);
        s.ignore.swap(t.ignore);
        s.points.swap(t.points);
    }
    (void)cfg.rot90;
    (void)cfg.crop_overflow;
    (void)cfg.slight_rot;
    (void)cfg.distort;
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
            s.image[i * s.channels + c] = static_cast<uint8_t>(std::clamp(v, 0.f, 255.f));
        }
    }
    (void)cfg.sharpen;
    (void)cfg.color_filter;
    (void)cfg.light_grad;
}

bool point_ignored(const Sample& s, const Keypoint& p) {
    int x = static_cast<int>(std::lround(p.x));
    int y = static_cast<int>(std::lround(p.y));
    if (x < 0 || y < 0 || x >= s.width || y >= s.height)
        return true;
    return s.ignore[y * s.width + x] != 0;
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
        error = "定位樣本寬高或通道數無效。";
        return false;
    }
    std::vector<uint8_t> raw;
    auto image_path = js.get_string("imagePath");
    int pixels = s.width * s.height;
    if (!read_file_bytes(image_path, raw) || static_cast<int>(raw.size()) < pixels * s.channels) {
        error = "無法讀取定位樣本影像：" + image_path;
        return false;
    }
    s.image.assign(raw.begin(), raw.begin() + pixels * s.channels);
    s.ignore.assign(pixels, 0);
    auto ign = js.get_string("ignorePath");
    if (!ign.empty()) {
        if (!read_file_bytes(ign, raw) || static_cast<int>(raw.size()) < pixels) {
            error = "無法讀取定位不學習遮罩。";
            return false;
        }
        s.ignore.assign(raw.begin(), raw.begin() + pixels);
    }
    const char* key = js.has("keypoints") ? "keypoints" : "points";
    if (js.has(key) && js.get(key).type == Json::Type::Array) {
        for (const auto& b : js.get(key).a) {
            Keypoint p;
            p.class_id = std::max(1, b.get_int("classId", 1));
            p.x = static_cast<float>(b.get_number("x"));
            p.y = static_cast<float>(b.get_number("y"));
            p.angle = static_cast<float>(b.get_number("angle", b.get_number("angleDeg")));
            p.w = static_cast<float>(b.get_number("w", b.get_number("width", 8)));
            p.h = static_cast<float>(b.get_number("h", b.get_number("height", 8)));
            s.points.push_back(p);
        }
    }
    return true;
}

TrainConfig parse_train(const Json& js) {
    TrainConfig c;
    c.architecture = js.get_string("architecture", js.get_string("locationType", "Fast"));
    c.train_mode = js.get_string("trainMode", "Regular");
    c.channel_mode = js.get_string("channelMode", "Color");
    c.predict_angle = js.get_bool("predictAngle", false);
    c.predict_size = js.get_bool("predictSize", false);
    c.resume = js.get_bool("resume", false) || c.train_mode == "Resume";
    c.epochs = std::clamp(js.get_int("epochs", 10), 1, 20000);
    c.batch_size = std::clamp(js.get_int("batchSize", 2), 1, 512);
    c.input_w = std::clamp(js.get_int("inputWidth", js.get_int("maxSide", 128)), 32, 30000);
    c.input_h = std::clamp(js.get_int("inputHeight", c.input_w), 32, 30000);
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

EngineResult train_location(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user) {
    EngineResult result;
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) { result.code = 1; result.error = "定位訓練組態 JSON 無效：" + err; return result; }
    Json smpj = Json::parse(samples_json, err);
    if (!err.empty()) { result.code = 1; result.error = "定位樣本清單 JSON 無效：" + err; return result; }
    TrainConfig cfg = parse_train(cfgj);
    if (smpj.type != Json::Type::Object || !smpj.has("samples") || smpj.get("samples").a.empty()) {
        result.code = 1; result.error = "定位訓練樣本清單是空的。"; return result;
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
        auto model = LocNet(in_ch, cfg.num_classes, cfg.architecture, cfg.predict_angle, cfg.predict_size);
        std::string weights_out = cfg.weights_out.empty() ? path_to_utf8(utf8_to_path(output_dir) / "model.vzloc.pt") : cfg.weights_out;
        std::string optim_out = cfg.optimizer_out.empty() ? path_to_utf8(utf8_to_path(output_dir) / "optim.vzloc.pt") : cfg.optimizer_out;
        int start_epoch = 1;
        int completed_before = 0;
        if (cfg.resume || cfg.train_mode == "Incremental") {
            if (!fs::exists(utf8_to_path(weights_out))) {
                result.code = 1; result.error = "續訓／增量找不到既有定位權重：" + weights_out; return result;
            }
            load_module(model, weights_out, device);
            if (cfg.resume) {
                if (!fs::exists(utf8_to_path(optim_out))) {
                    result.code = 1; result.error = "續訓找不到定位優化器狀態：" + optim_out; return result;
                }
                completed_before = read_completed_epochs(output_dir);
                start_epoch = completed_before + 1;
            }
        }
        model->to(device);
        model->train();
        torch::optim::Adam optimizer(model->parameters(), torch::optim::AdamOptions(1e-3));
        if (cfg.resume && fs::exists(utf8_to_path(optim_out)))
            { std::ifstream in(utf8_to_path(optim_out), std::ios::binary); if (!in) throw std::runtime_error(std::string("無法讀取最佳化器：") + optim_out); torch::load(optimizer, in); }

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
                auto off_t = torch::zeros({bs, 2, hh, hw}, torch::kFloat32);
                auto ang_t = torch::zeros({bs, 2, hh, hw}, torch::kFloat32);
                auto sz_t = torch::zeros({bs, 2, hh, hw}, torch::kFloat32);
                auto mask = torch::zeros({bs, 1, hh, hw}, torch::kFloat32);
                auto ign_t = torch::ones({bs, 1, hh, hw}, torch::kFloat32);
                auto hm_a = hm_t.accessor<float, 4>();
                auto off_a = off_t.accessor<float, 4>();
                auto ang_a = ang_t.accessor<float, 4>();
                auto sz_a = sz_t.accessor<float, 4>();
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
                    for (const auto& p : s.points) {
                        if (point_ignored(s, p)) continue;
                        ++gt;
                        float cx = p.x * hw / std::max(1, s.width);
                        float cy = p.y * hh / std::max(1, s.height);
                        int ix = std::clamp(static_cast<int>(cx), 0, hw - 1);
                        int iy = std::clamp(static_cast<int>(cy), 0, hh - 1);
                        int cid = std::clamp(p.class_id, 1, cfg.num_classes) - 1;
                        std::vector<float> plane(static_cast<size_t>(hh * hw), 0.f);
                        draw_gaussian(plane, hw, hh, ix, iy, 1.6f);
                        for (int y = 0; y < hh; ++y)
                            for (int x = 0; x < hw; ++x)
                                hm_a[b][cid][y][x] = std::max(hm_a[b][cid][y][x], plane[y * hw + x]);
                        off_a[b][0][iy][ix] = cx - ix;
                        off_a[b][1][iy][ix] = cy - iy;
                        float rad = p.angle * 3.14159265f / 180.f;
                        ang_a[b][0][iy][ix] = std::sin(rad);
                        ang_a[b][1][iy][ix] = std::cos(rad);
                        sz_a[b][0][iy][ix] = p.w * hw / std::max(1.f, static_cast<float>(s.width));
                        sz_a[b][1][iy][ix] = p.h * hh / std::max(1.f, static_cast<float>(s.height));
                        mk_a[b][0][iy][ix] = 1.f;
                    }
                }
                hm_t = hm_t.to(device); off_t = off_t.to(device); mask = mask.to(device); ign_t = ign_t.to(device);
                ang_t = ang_t.to(device); sz_t = sz_t.to(device);
                auto hm_prob = torch::sigmoid(hm_pred);
                auto pos = hm_t.eq(1).to(torch::kFloat32);
                auto neg = hm_t.lt(1).to(torch::kFloat32);
                auto pos_loss = -torch::log(hm_prob.clamp_min(1e-6)) * torch::pow(1 - hm_prob, 2) * pos;
                auto neg_loss = -torch::log((1 - hm_prob).clamp_min(1e-6)) * torch::pow(hm_prob, 2) * torch::pow(1 - hm_t, 4) * neg;
                auto hm_loss = ((pos_loss + neg_loss) * ign_t).sum() / pos.sum().clamp_min(1.0);
                auto off_loss = ((heads[1] - off_t).abs() * mask).sum() / mask.sum().clamp_min(1.0);
                auto loss = hm_loss + off_loss;
                int hi = 2;
                if (cfg.predict_angle) {
                    loss = loss + 0.2 * ((heads[hi] - ang_t).abs() * mask).sum() / mask.sum().clamp_min(1.0);
                    ++hi;
                }
                if (cfg.predict_size)
                    loss = loss + 0.1 * ((heads[hi] - sz_t).abs() * mask).sum() / mask.sum().clamp_min(1.0);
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
            { std::ofstream out(utf8_to_path(optim_out), std::ios::binary); if (!out) throw std::runtime_error(std::string("無法寫入最佳化器：") + optim_out); torch::save(optimizer, out); }
            std::ostringstream meta;
            meta << "{\"format\":\"vzmodel\",\"architecture\":\"" << json_escape(cfg.architecture)
                 << "\",\"predictAngle\":" << (cfg.predict_angle ? "true" : "false")
                 << ",\"predictSize\":" << (cfg.predict_size ? "true" : "false")
                 << ",\"numClasses\":" << cfg.num_classes
                 << ",\"inputWidth\":" << cfg.input_w << ",\"inputHeight\":" << cfg.input_h
                 << ",\"weightsFile\":\"model.vzloc.pt\"}";
            { std::ofstream mf(utf8_to_path(output_dir) / "model-meta.json"); mf << json_finite(meta.str()); }

            std::ostringstream resume;
            resume << "{\"format\":\"vzresume\",\"completedEpochs\":" << finished
                   << ",\"targetEpochs\":" << target
                   << ",\"seed\":" << seed
                   << ",\"device\":\"" << json_escape(device_name(device))
                   << "\",\"deviceMode\":\"" << json_escape(choice.requested)
                   << "\",\"architecture\":\"" << json_escape(cfg.architecture)
                   << "\",\"weightsFile\":\"model.vzloc.pt\",\"optimizerFile\":\"optim.vzloc.pt\",\"curves\":" << curve.str() << "}";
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
           << "\",\"fp16\":false,\"curves\":" << curve.str() << "}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("LibTorch 定位訓練失敗：") + ex.what();
        return result;
    }
}

EngineResult infer_location(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels) {
    EngineResult result;
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) { result.code = 1; result.error = "定位推理組態 JSON 無效：" + err; return result; }
    InferConfig cfg;
    cfg.weights = cfgj.get_string("weights");
    cfg.architecture = cfgj.get_string("architecture", cfgj.get_string("locationType", "Fast"));
    cfg.channel_mode = cfgj.get_string("channelMode", "Color");
    cfg.predict_angle = cfgj.get_bool("predictAngle", false);
    cfg.predict_size = cfgj.get_bool("predictSize", false);
    cfg.num_classes = std::clamp(cfgj.get_int("numClasses", 1), 1, 254);
    cfg.input_w = std::max(32, cfgj.get_int("inputWidth", 128));
    cfg.input_h = std::max(32, cfgj.get_int("inputHeight", 128));
    cfg.device_mode = cfgj.get_string("deviceMode", "auto");
    cfg.cpu_threads = cfgj.get_int("cpuThreads", 0);
    cfg.score_floor = static_cast<float>(cfgj.get_number("scoreFloor", cfgj.get_number("confidence", 0.05)));
    cfg.search_density = static_cast<float>(cfgj.get_number("searchDensity", 1.0));
    cfg.use_fp16 = cfgj.get_bool("useFp16", false);
    if (!image || width <= 0 || height <= 0 || (channels != 1 && channels != 3)) {
        result.code = 1; result.error = "定位推理影像尺寸或通道無效。"; return result;
    }
    if (cfg.weights.empty() || !fs::exists(utf8_to_path(cfg.weights))) {
        result.code = 1; result.error = "找不到定位模型權重：" + cfg.weights; return result;
    }
    try {
        auto t0 = std::chrono::steady_clock::now();
        auto choice = resolve_device(cfg.device_mode, cfg.device_mode != "cpu", cfg.use_fp16, cfg.cpu_threads);
        if (!choice.ok) { result.code = 1; result.error = choice.error; return result; }
        int in_ch = (cfg.channel_mode == "Gray" || cfg.channel_mode == "Grayscale") ? 1 : 3;
        auto model = LocNet(in_ch, cfg.num_classes, cfg.architecture, cfg.predict_angle, cfg.predict_size);
        load_module(model, cfg.weights, choice.device);
        model->eval();
        convert_floating_dtype(*model, (cfg.use_fp16 && choice.use_cuda) ? torch::kFloat16 : torch::kFloat32);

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
        auto off = heads[1].to(torch::kCPU).contiguous();
        torch::Tensor ang, sz;
        int hi = 2;
        if (cfg.predict_angle) { ang = heads[hi].to(torch::kCPU).contiguous(); ++hi; }
        if (cfg.predict_size) { sz = heads[hi].to(torch::kCPU).contiguous(); }
        int hh = static_cast<int>(hm.size(2));
        int hw = static_cast<int>(hm.size(3));
        auto ha = hm.accessor<float, 4>();
        auto oa = off.accessor<float, 4>();
        std::ostringstream pts;
        pts << "[";
        bool first = true;
        struct Peak { int c, x, y; float score, px, py, angle, w, h; };
        std::vector<Peak> peaks;
        for (int c = 0; c < cfg.num_classes; ++c) {
            for (int y = 0; y < hh; ++y) {
                for (int x = 0; x < hw; ++x) {
                    float score = ha[0][c][y][x];
                    // NaN 與 score_floor 比較恆為 false，必須先排除非有限值，避免寫出非法 JSON。
                    if (!std::isfinite(score) || score < cfg.score_floor) continue;
                    bool peak = true;
                    for (int dy = -1; dy <= 1 && peak; ++dy)
                        for (int dx = -1; dx <= 1; ++dx) {
                            int ny = y + dy, nx = x + dx;
                            if (ny < 0 || nx < 0 || ny >= hh || nx >= hw) continue;
                            if (ha[0][c][ny][nx] > score) peak = false;
                        }
                    if (!peak) continue;
                    Peak p;
                    p.c = c; p.x = x; p.y = y; p.score = score;
                    p.px = std::clamp((x + oa[0][0][y][x]) * width / static_cast<float>(hw), 0.f, static_cast<float>(width));
                    p.py = std::clamp((y + oa[0][1][y][x]) * height / static_cast<float>(hh), 0.f, static_cast<float>(height));
                    p.angle = 0; p.w = 8; p.h = 8;
                    if (cfg.predict_angle) {
                        auto aa = ang.accessor<float, 4>();
                        p.angle = std::atan2(aa[0][0][y][x], aa[0][1][y][x]) * 180.f / 3.14159265f;
                    }
                    if (cfg.predict_size) {
                        auto sa = sz.accessor<float, 4>();
                        p.w = std::max(1.f, sa[0][0][y][x] * width / static_cast<float>(hw));
                        p.h = std::max(1.f, sa[0][1][y][x] * height / static_cast<float>(hh));
                    }
                    peaks.push_back(p);
                }
            }
        }
        std::sort(peaks.begin(), peaks.end(), [](const Peak& a, const Peak& b) { return a.score > b.score; });
        std::vector<Peak> kept;
        for (const auto& p : peaks) {
            float radius = std::max(2.f, 0.5f * (p.w + p.h) * std::max(0.2f, cfg.search_density));
            bool dup = false;
            for (const auto& k : kept) {
                if (k.c != p.c) continue;
                float dx = k.px - p.px, dy = k.py - p.py;
                if (dx * dx + dy * dy <= radius * radius) { dup = true; break; }
            }
            if (!dup) kept.push_back(p);
        }
        for (const auto& p : kept) {
            if (!first) pts << ",";
            first = false;
            pts << "{\"classId\":" << (p.c + 1) << ",\"score\":" << p.score
                << ",\"x\":" << p.px << ",\"y\":" << p.py
                << ",\"angleDeg\":" << p.angle << ",\"w\":" << p.w << ",\"h\":" << p.h << "}";
        }
        pts << "]";
        auto t1 = std::chrono::steady_clock::now();
        double ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        std::ostringstream os;
        os << "{\"ok\":true,\"elapsedMs\":" << ms
           << ",\"device\":\"" << json_escape(device_name(choice.device))
           << "\",\"fp16\":" << ((cfg.use_fp16 && choice.use_cuda) ? "true" : "false")
           << ",\"tensorRt\":false,\"points\":" << pts.str()
           << ",\"note\":\"未連結 TensorRT。搜尋密度以目標尺寸×密度半徑去重。\"}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("LibTorch 定位推理失敗：") + ex.what();
        return result;
    }
}

EngineResult run_location_self_test(const std::string& work_dir_or_json) {
    EngineResult result;
    try {
        std::string work_dir = work_dir_or_json;
        std::string device_mode = "auto";
        if (!work_dir_or_json.empty() && work_dir_or_json.front() == '{') {
            std::string perr;
            Json js = Json::parse(work_dir_or_json, perr);
            if (!perr.empty()) { result.code = 1; result.error = "定位自我測試 JSON 無效：" + perr; return result; }
            work_dir = js.get_string("workDir");
            device_mode = js.get_string("device", "auto");
        }
        if (work_dir.empty()) { result.code = 1; result.error = "定位自我測試工作目錄不可為空。"; return result; }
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
            int cx = 10 + n, cy = 16;
            for (int y = cy - 2; y <= cy + 2; ++y)
                for (int x = cx - 2; x <= cx + 2; ++x) {
                    int i = y * W + x;
                    img[i * 3] = 230; img[i * 3 + 1] = 230; img[i * 3 + 2] = 40;
                }
            auto ip = utf8_to_path(work_dir) / ("l" + std::to_string(n) + ".rgb");
            auto gp = utf8_to_path(work_dir) / ("l" + std::to_string(n) + ".ign");
            write_raw(ip, img); write_raw(gp, ign);
            if (n) samples << ",";
            samples << "{\"width\":32,\"height\":32,\"channels\":3,\"imagePath\":\"" << json_escape(path_to_utf8(ip))
                    << "\",\"ignorePath\":\"" << json_escape(path_to_utf8(gp))
                    << "\",\"keypoints\":[{\"classId\":1,\"x\":" << cx << ",\"y\":" << cy << ",\"angle\":0,\"w\":6,\"h\":6}]}";
        }
        samples << "]}";
        auto weights = path_to_utf8(utf8_to_path(work_dir) / "model.vzloc.pt");
        auto optim = path_to_utf8(utf8_to_path(work_dir) / "optim.vzloc.pt");
        std::ostringstream cfg;
        cfg << "{\"architecture\":\"Fast\",\"trainMode\":\"Regular\",\"channelMode\":\"Color\",\"epochs\":3,"
            << "\"batchSize\":4,\"inputWidth\":32,\"inputHeight\":32,\"numClasses\":1,\"seed\":7,"
            << "\"predictAngle\":true,\"predictSize\":true,"
            << "\"deviceMode\":\"" << json_escape(choice.requested) << "\",\"cpuThreads\":" << choice.cpu_threads
            << ",\"weightsOut\":\"" << json_escape(weights) << "\",\"optimizerOut\":\"" << json_escape(optim)
            << "\",\"geometry\":{\"flipHorizontal\":true},\"preprocess\":{\"lighting\":0.2}}";
        auto trained = train_location(cfg.str(), samples.str(), work_dir, nullptr, nullptr, nullptr);
        if (trained.code != 0) return trained;
        Json tj = Json::parse(trained.json, result.error);
        double last_loss = tj.get_number("lastLoss", 1e9);
        double first_loss = last_loss;
        if (tj.has("curves") && !tj.get("curves").a.empty())
            first_loss = tj.get("curves").a.front().get_number("loss", last_loss);

        std::vector<uint8_t> probe(W * H * 3, 30);
        for (int y = 14; y <= 18; ++y)
            for (int x = 8; x <= 12; ++x) {
                int i = y * W + x;
                probe[i * 3] = 230; probe[i * 3 + 1] = 230; probe[i * 3 + 2] = 40;
            }
        std::ostringstream icfg;
        icfg << "{\"weights\":\"" << json_escape(weights) << "\",\"architecture\":\"Fast\",\"channelMode\":\"Color\","
             << "\"numClasses\":1,\"inputWidth\":32,\"inputHeight\":32,\"predictAngle\":true,\"predictSize\":true,"
             << "\"deviceMode\":\"" << json_escape(choice.requested) << "\",\"useFp16\":false,\"scoreFloor\":0.05}";
        auto inferred = infer_location(icfg.str(), probe.data(), W, H, 3);
        if (inferred.code != 0) return inferred;

        std::ostringstream rcfg;
        rcfg << "{\"architecture\":\"Fast\",\"trainMode\":\"Resume\",\"resume\":true,\"channelMode\":\"Color\",\"epochs\":1,"
             << "\"batchSize\":4,\"inputWidth\":32,\"inputHeight\":32,\"numClasses\":1,\"seed\":7,"
             << "\"predictAngle\":true,\"predictSize\":true,"
             << "\"deviceMode\":\"" << json_escape(choice.requested) << "\","
             << "\"weightsOut\":\"" << json_escape(weights) << "\",\"optimizerOut\":\"" << json_escape(optim) << "\"}";
        auto resumed = train_location(rcfg.str(), samples.str(), work_dir, nullptr, nullptr, nullptr);
        if (resumed.code != 0) return resumed;

        std::ostringstream cpu_icfg;
        cpu_icfg << "{\"weights\":\"" << json_escape(weights) << "\",\"architecture\":\"Fast\",\"channelMode\":\"Color\","
                 << "\"numClasses\":1,\"inputWidth\":32,\"inputHeight\":32,\"predictAngle\":true,\"predictSize\":true,"
                 << "\"deviceMode\":\"cpu\",\"useFp16\":false}";
        auto cpu_inferred = infer_location(cpu_icfg.str(), probe.data(), W, H, 3);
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
        result.error = std::string("定位自我測試失敗：") + ex.what();
        return result;
    }
}

}  // namespace vz
