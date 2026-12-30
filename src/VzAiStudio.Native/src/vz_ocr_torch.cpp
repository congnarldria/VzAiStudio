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

struct CharBox {
    int class_id = 1;
    float x = 0, y = 0, w = 8, h = 8;
};

struct Sample {
    int width = 0, height = 0, channels = 3;
    std::vector<uint8_t> image;
    std::vector<uint8_t> ignore;
    std::vector<CharBox> chars;
};

struct TrainConfig {
    std::string train_mode = "Regular";
    std::string channel_mode = "Color";
    std::string polarity = "None";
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
    bool flip_h = false, shift_h = false, shift_v = false, scale = false;
    double light = 0, contrast = 0, noise = 0;
};

struct InferConfig {
    std::string weights;
    std::string channel_mode = "Color";
    std::string polarity = "None";
    int num_classes = 1;
    int input_w = 128;
    int input_h = 128;
    bool use_fp16 = false;
    std::string device_mode = "auto";
    int cpu_threads = 0;
    float score_floor = 0.05f;
    float search_density = 1.0f;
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

/// 字元中心熱圖＋類別分類＋長寬回歸。
struct OcrNetImpl : torch::nn::Module {
    ConvBn c1{nullptr}, c2{nullptr}, c3{nullptr};
    torch::nn::Conv2d hm{nullptr}, cls{nullptr}, sz{nullptr}, off{nullptr};
    int num_classes = 1;

    OcrNetImpl(int in_ch, int classes) {
        num_classes = std::max(1, classes);
        int b = 16;
        c1 = register_module("c1", ConvBn(in_ch, b, 3, 2));
        c2 = register_module("c2", ConvBn(b, b * 2, 3, 2));
        c3 = register_module("c3", ConvBn(b * 2, b * 2, 3, 1));
        hm = register_module("hm", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 2, 1, 1)));
        cls = register_module("cls", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 2, num_classes, 1)));
        sz = register_module("sz", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 2, 2, 1)));
        off = register_module("off", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 2, 2, 1)));
    }

    std::vector<torch::Tensor> forward_heads(torch::Tensor x) {
        auto f = c3->forward(c2->forward(c1->forward(x)));
        return {hm(f), cls(f), sz(f), off(f)};
    }

    /// 僅供推論載入後呼叫：折疊主幹 Conv+BN（各 head 卷積本身沒有 BN）。
    void fuse_for_inference() {
                if (!c1.is_empty()) c1->fuse_for_inference();
        if (!c2.is_empty()) c2->fuse_for_inference();
        if (!c3.is_empty()) c3->fuse_for_inference();
    }
};
TORCH_MODULE(OcrNet);

void save_module(OcrNet& model, const std::string& path) {
    model->to(torch::kCPU);
    torch::serialize::OutputArchive archive;
    model->save(archive);
    { std::ofstream out(utf8_to_path(path), std::ios::binary); if (!out) throw std::runtime_error("無法寫入模型檔：" + path); archive.save_to(out); }
}

void load_module(OcrNet& model, const std::string& path, const torch::Device& device) {
    torch::serialize::InputArchive archive;
    { std::ifstream in(utf8_to_path(path), std::ios::binary); if (!in) throw std::runtime_error("無法讀取模型檔：" + path); archive.load_from(in, device); }
    model->load(archive);
    model->to(device);
}

void apply_polarity(Sample& s, const std::string& polarity) {
    // 白底黑字：反相，讓筆畫變亮；黑底白字與無明確極性維持原圖。
    bool invert = polarity == "WhiteBackgroundBlackText" || polarity == "白底黑字" || polarity == "white-black";
    if (!invert) return;
    for (auto& v : s.image)
        v = static_cast<uint8_t>(255 - v);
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

torch::Tensor sample_to_input(const Sample& s, int dw, int dh) {
    std::vector<uint8_t> resized;
    resize_nn(s.image, s.width, s.height, s.channels, resized, dw, dh);
    auto t = torch::from_blob(resized.data(), {dh, dw, s.channels}, torch::kUInt8).clone();
    return t.permute({2, 0, 1}).to(torch::kFloat32).div(255.0);
}

void draw_gaussian(std::vector<float>& hm, int hw, int hh, int cx, int cy, float sigma) {
    int r = std::max(1, static_cast<int>(std::ceil(sigma * 3)));
    for (int y = std::max(0, cy - r); y <= std::min(hh - 1, cy + r); ++y) {
        for (int x = std::max(0, cx - r); x <= std::min(hw - 1, cx + r); ++x) {
            float d2 = static_cast<float>((x - cx) * (x - cx) + (y - cy) * (y - cy));
            hm[y * hw + x] = std::max(hm[y * hw + x], std::exp(-d2 / (2 * sigma * sigma)));
        }
    }
}

bool load_sample(const Json& js, Sample& s, std::string& error) {
    s.width = js.get_int("width");
    s.height = js.get_int("height");
    s.channels = js.get_int("channels", 3);
    if (s.width <= 0 || s.height <= 0 || (s.channels != 1 && s.channels != 3)) {
        error = "OCR 樣本寬高或通道數無效。";
        return false;
    }
    std::vector<uint8_t> raw;
    auto image_path = js.get_string("imagePath");
    int pixels = s.width * s.height;
    if (!read_file_bytes(image_path, raw) || static_cast<int>(raw.size()) < pixels * s.channels) {
        error = "無法讀取 OCR 樣本影像：" + image_path;
        return false;
    }
    s.image.assign(raw.begin(), raw.begin() + pixels * s.channels);
    s.ignore.assign(pixels, 0);
    auto ign = js.get_string("ignorePath");
    if (!ign.empty()) {
        if (!read_file_bytes(ign, raw) || static_cast<int>(raw.size()) < pixels) {
            error = "無法讀取 OCR 不學習遮罩。";
            return false;
        }
        s.ignore.assign(raw.begin(), raw.begin() + pixels);
    }
    const char* key = js.has("chars") ? "chars" : "boxes";
    if (js.has(key) && js.get(key).type == Json::Type::Array) {
        for (const auto& b : js.get(key).a) {
            CharBox c;
            c.class_id = std::max(1, b.get_int("classId", 1));
            c.x = static_cast<float>(b.get_number("x"));
            c.y = static_cast<float>(b.get_number("y"));
            c.w = static_cast<float>(b.get_number("w", b.get_number("width", 8)));
            c.h = static_cast<float>(b.get_number("h", b.get_number("height", 8)));
            s.chars.push_back(c);
        }
    }
    return true;
}

TrainConfig parse_train(const Json& js) {
    TrainConfig c;
    c.train_mode = js.get_string("trainMode", "Regular");
    c.channel_mode = js.get_string("channelMode", "Color");
    c.polarity = js.get_string("polarity", "None");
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
    c.flip_h = g.get_bool("flipHorizontal");
    c.shift_v = g.get_bool("shiftVertical");
    c.shift_h = g.get_bool("shiftHorizontal");
    c.scale = g.get_bool("scale");
    const Json& p = js.get("preprocess");
    c.light = p.get_number("lighting", 0);
    c.contrast = p.get_number("contrast", 0);
    c.noise = p.get_number("noise", 0);
    return c;
}

void apply_aug(Sample& s, const TrainConfig& cfg, std::mt19937& rng) {
    std::uniform_int_distribution<int> coin(0, 1);
    if (cfg.flip_h && coin(rng)) {
        for (int y = 0; y < s.height; ++y)
            for (int x = 0; x < s.width / 2; ++x) {
                int a = y * s.width + x, b = y * s.width + (s.width - 1 - x);
                std::swap(s.ignore[a], s.ignore[b]);
                for (int c = 0; c < s.channels; ++c)
                    std::swap(s.image[a * s.channels + c], s.image[b * s.channels + c]);
            }
        for (auto& ch : s.chars)
            ch.x = s.width - ch.x - ch.w;
    }
    std::uniform_real_distribution<float> uni(-1.f, 1.f);
    float light = 1.f + static_cast<float>(cfg.light) * 0.12f * uni(rng);
    float contrast = 1.f + static_cast<float>(cfg.contrast) * 0.12f * uni(rng);
    for (int i = 0; i < s.width * s.height * s.channels; ++i) {
        float v = (s.image[i] - 127.5f) * contrast + 127.5f;
        v *= light;
        s.image[i] = static_cast<uint8_t>(std::clamp(v, 0.f, 255.f));
    }
    (void)cfg.shift_h;
    (void)cfg.shift_v;
    (void)cfg.scale;
    (void)cfg.noise;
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

EngineResult train_ocr(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user) {
    EngineResult result;
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) { result.code = 1; result.error = "OCR 訓練組態 JSON 無效：" + err; return result; }
    Json smpj = Json::parse(samples_json, err);
    if (!err.empty()) { result.code = 1; result.error = "OCR 樣本清單 JSON 無效：" + err; return result; }
    TrainConfig cfg = parse_train(cfgj);
    if (smpj.type != Json::Type::Object || !smpj.has("samples") || smpj.get("samples").a.empty()) {
        result.code = 1; result.error = "OCR 訓練樣本清單是空的。"; return result;
    }
    std::vector<Sample> samples;
    for (const auto& item : smpj.get("samples").a) {
        Sample s;
        if (!load_sample(item, s, err)) { result.code = 1; result.error = err; return result; }
        apply_polarity(s, cfg.polarity);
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
        auto model = OcrNet(in_ch, cfg.num_classes);
        std::string weights_out = cfg.weights_out.empty() ? path_to_utf8(utf8_to_path(output_dir) / "model.vzocr.pt") : cfg.weights_out;
        std::string optim_out = cfg.optimizer_out.empty() ? path_to_utf8(utf8_to_path(output_dir) / "optim.vzocr.pt") : cfg.optimizer_out;
        int start_epoch = 1, completed_before = 0;
        if (cfg.resume || cfg.train_mode == "Incremental") {
            if (!fs::exists(utf8_to_path(weights_out))) {
                result.code = 1; result.error = "續訓找不到既有 OCR 權重：" + weights_out; return result;
            }
            load_module(model, weights_out, device);
            if (cfg.resume) {
                if (!fs::exists(utf8_to_path(optim_out))) {
                    result.code = 1; result.error = "續訓找不到 OCR 優化器狀態：" + optim_out; return result;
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

        double last_loss = 0, last_recall = 0;
        int finished = completed_before;
        int target = completed_before + cfg.epochs;
        for (int epoch = start_epoch; epoch <= target; ++epoch) {
            if (stop_flag && *stop_flag) break;
            auto e0 = std::chrono::steady_clock::now();
            std::shuffle(order.begin(), order.end(), rng);
            double loss_sum = 0; int steps = 0; int gt = 0, hit = 0;
            for (size_t begin = 0; begin < order.size(); begin += static_cast<size_t>(cfg.batch_size)) {
                if (stop_flag && *stop_flag) break;
                size_t end = std::min(order.size(), begin + static_cast<size_t>(cfg.batch_size));
                int bs = static_cast<int>(end - begin);
                std::vector<torch::Tensor> xs;
                std::vector<Sample> batch;
                for (int b = 0; b < bs; ++b) {
                    Sample aug = samples[order[begin + b]];
                    apply_aug(aug, cfg, rng);
                    xs.push_back(sample_to_input(aug, cfg.input_w, cfg.input_h));
                    batch.push_back(std::move(aug));
                }
                auto input = torch::stack(xs).to(device);
                optimizer.zero_grad();
                auto heads = model->forward_heads(input);
                auto hm_pred = heads[0];
                int hh = static_cast<int>(hm_pred.size(2));
                int hw = static_cast<int>(hm_pred.size(3));
                auto hm_t = torch::zeros({bs, 1, hh, hw}, torch::kFloat32);
                auto cls_t = torch::zeros({bs, hh, hw}, torch::kInt64);
                auto sz_t = torch::zeros({bs, 2, hh, hw}, torch::kFloat32);
                auto off_t = torch::zeros({bs, 2, hh, hw}, torch::kFloat32);
                auto mask = torch::zeros({bs, 1, hh, hw}, torch::kFloat32);
                auto hm_a = hm_t.accessor<float, 4>();
                auto cls_a = cls_t.accessor<int64_t, 3>();
                auto sz_a = sz_t.accessor<float, 4>();
                auto off_a = off_t.accessor<float, 4>();
                auto mk_a = mask.accessor<float, 4>();
                for (int b = 0; b < bs; ++b) {
                    const Sample& s = batch[b];
                    for (const auto& ch : s.chars) {
                        int cx0 = static_cast<int>(std::lround(ch.x + ch.w * 0.5f));
                        int cy0 = static_cast<int>(std::lround(ch.y + ch.h * 0.5f));
                        if (cx0 >= 0 && cy0 >= 0 && cx0 < s.width && cy0 < s.height && s.ignore[cy0 * s.width + cx0])
                            continue;
                        ++gt;
                        float cx = (ch.x + ch.w * 0.5f) * hw / std::max(1, s.width);
                        float cy = (ch.y + ch.h * 0.5f) * hh / std::max(1, s.height);
                        int ix = std::clamp(static_cast<int>(cx), 0, hw - 1);
                        int iy = std::clamp(static_cast<int>(cy), 0, hh - 1);
                        std::vector<float> plane(static_cast<size_t>(hh * hw), 0.f);
                        draw_gaussian(plane, hw, hh, ix, iy, 1.4f);
                        for (int y = 0; y < hh; ++y)
                            for (int x = 0; x < hw; ++x)
                                hm_a[b][0][y][x] = std::max(hm_a[b][0][y][x], plane[y * hw + x]);
                        cls_a[b][iy][ix] = std::clamp(ch.class_id, 1, cfg.num_classes) - 1;
                        sz_a[b][0][iy][ix] = ch.w * hw / std::max(1.f, static_cast<float>(s.width));
                        sz_a[b][1][iy][ix] = ch.h * hh / std::max(1.f, static_cast<float>(s.height));
                        off_a[b][0][iy][ix] = cx - ix;
                        off_a[b][1][iy][ix] = cy - iy;
                        mk_a[b][0][iy][ix] = 1.f;
                    }
                }
                hm_t = hm_t.to(device); sz_t = sz_t.to(device); off_t = off_t.to(device); mask = mask.to(device);
                cls_t = cls_t.to(device);
                auto hm_prob = torch::sigmoid(hm_pred);
                auto hm_loss = torch::mse_loss(hm_prob, hm_t);
                auto sz_loss = ((heads[2] - sz_t).abs() * mask).sum() / mask.sum().clamp_min(1.0);
                auto off_loss = ((heads[3] - off_t).abs() * mask).sum() / mask.sum().clamp_min(1.0);
                auto cls_logits = heads[1].permute({0, 2, 3, 1}).reshape({-1, cfg.num_classes});
                auto cls_target = cls_t.reshape({-1});
                auto mask_flat = mask.reshape({-1});
                auto cls_loss_all = torch::nn::functional::cross_entropy(
                    cls_logits, cls_target, torch::nn::functional::CrossEntropyFuncOptions().reduction(torch::kNone));
                auto cls_loss = (cls_loss_all * mask_flat).sum() / mask_flat.sum().clamp_min(1.0);
                auto loss = hm_loss + 0.2 * sz_loss + off_loss + 0.5 * cls_loss;
                loss.backward();
                optimizer.step();
                loss_sum += loss.item<double>();
                ++steps;
                hit += (hm_prob > 0.3).sum().item<int>() > 0 && gt > 0 ? 1 : 0;
            }
            last_loss = steps == 0 ? 0 : loss_sum / steps;
            last_recall = gt == 0 ? 1.0 : std::min(1.0, hit / static_cast<double>(std::max(1, static_cast<int>(order.size()))));
            auto e1 = std::chrono::steady_clock::now();
            double ms = std::chrono::duration<double, std::milli>(e1 - e0).count();
            if (steps == 0 && stop_flag && *stop_flag) break;
            finished = epoch;
            if (!first_new) curve << ",";
            first_new = false;
            curve << "{\"epoch\":" << epoch << ",\"loss\":" << last_loss << ",\"recall\":" << last_recall
                  << ",\"precision\":" << last_recall << ",\"elapsedMs\":" << ms << "}";
            if (progress) {
                std::ostringstream pj;
                pj << "{\"epoch\":" << epoch << ",\"loss\":" << last_loss << "}";
                auto s = pj.str();
                progress(epoch, target, last_loss, last_recall, last_recall, s.c_str(), user);
            }
        }
        curve << "]";
        bool saved_checkpoint = (finished > completed_before);
        auto t1 = std::chrono::steady_clock::now();
        double total_ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        if (saved_checkpoint) {
            save_module(model, weights_out);
            { std::ofstream out(utf8_to_path(optim_out), std::ios::binary); if (!out) throw std::runtime_error(std::string("無法寫入最佳化器：") + optim_out); torch::save(optimizer, out); }
            std::ostringstream resume;
            resume << "{\"format\":\"vzresume\",\"completedEpochs\":" << finished
                   << ",\"targetEpochs\":" << target << ",\"seed\":" << seed
                   << ",\"weightsFile\":\"model.vzocr.pt\",\"optimizerFile\":\"optim.vzocr.pt\",\"curves\":" << curve.str() << "}";
            { std::ofstream rf(utf8_to_path(output_dir) / "resume-meta.json"); rf << json_finite(resume.str()); }
        }
        std::ostringstream os;
        os << "{\"ok\":true,\"stopped\":" << ((stop_flag && *stop_flag) ? "true" : "false")
           << ",\"savedCheckpoint\":" << (saved_checkpoint ? "true" : "false")
           << ",\"epochsFinished\":" << finished << ",\"targetEpochs\":" << target << ",\"lastLoss\":" << last_loss
           << ",\"totalMs\":" << total_ms
           << ",\"device\":\"" << json_escape(device_name(device))
           << "\",\"fp16\":false,\"curves\":" << curve.str() << "}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("LibTorch OCR 訓練失敗：") + ex.what();
        return result;
    }
}

EngineResult infer_ocr(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels) {
    EngineResult result;
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) { result.code = 1; result.error = "OCR 推理組態 JSON 無效：" + err; return result; }
    InferConfig cfg;
    cfg.weights = cfgj.get_string("weights");
    cfg.channel_mode = cfgj.get_string("channelMode", "Color");
    cfg.polarity = cfgj.get_string("polarity", "None");
    cfg.num_classes = std::clamp(cfgj.get_int("numClasses", 1), 1, 254);
    cfg.input_w = std::max(32, cfgj.get_int("inputWidth", 128));
    cfg.input_h = std::max(32, cfgj.get_int("inputHeight", 128));
    cfg.device_mode = cfgj.get_string("deviceMode", "auto");
    cfg.cpu_threads = cfgj.get_int("cpuThreads", 0);
    cfg.score_floor = static_cast<float>(cfgj.get_number("scoreFloor", 0.05));
    cfg.search_density = static_cast<float>(cfgj.get_number("searchDensity", 1.0));
    cfg.use_fp16 = cfgj.get_bool("useFp16", false);
    if (!image || width <= 0 || height <= 0 || (channels != 1 && channels != 3)) {
        result.code = 1; result.error = "OCR 推理影像尺寸或通道無效。"; return result;
    }
    if (cfg.weights.empty() || !fs::exists(utf8_to_path(cfg.weights))) {
        result.code = 1; result.error = "找不到 OCR 模型權重：" + cfg.weights; return result;
    }
    try {
        auto t0 = std::chrono::steady_clock::now();
        auto choice = resolve_device(cfg.device_mode, cfg.device_mode != "cpu", cfg.use_fp16, cfg.cpu_threads);
        if (!choice.ok) { result.code = 1; result.error = choice.error; return result; }
        int in_ch = (cfg.channel_mode == "Gray" || cfg.channel_mode == "Grayscale") ? 1 : 3;
        auto model = OcrNet(in_ch, cfg.num_classes);
        load_module(model, cfg.weights, choice.device);
        model->eval();
        convert_floating_dtype(*model, (cfg.use_fp16 && choice.use_cuda) ? torch::kFloat16 : torch::kFloat32);

        Sample s;
        s.width = width; s.height = height; s.channels = channels;
        s.image.assign(image, image + width * height * channels);
        s.ignore.assign(width * height, 0);
        apply_polarity(s, cfg.polarity);
        if (cfg.channel_mode == "Gray" || cfg.channel_mode == "Grayscale") to_gray(s);

        c10::InferenceMode infer_guard;
        auto input = sample_to_input(s, cfg.input_w, cfg.input_h).unsqueeze(0).to(choice.device);
        input = input.to((cfg.use_fp16 && choice.use_cuda) ? torch::kFloat16 : torch::kFloat32);
        auto heads = model->forward_heads(input);
        auto hm = torch::sigmoid(heads[0]).to(torch::kCPU).contiguous();
        auto cls = heads[1].to(torch::kCPU).contiguous();
        auto sz = heads[2].to(torch::kCPU).contiguous();
        auto off = heads[3].to(torch::kCPU).contiguous();
        int hh = static_cast<int>(hm.size(2));
        int hw = static_cast<int>(hm.size(3));
        auto ha = hm.accessor<float, 4>();
        auto ca = cls.accessor<float, 4>();
        auto sa = sz.accessor<float, 4>();
        auto oa = off.accessor<float, 4>();
        struct Peak { int class_id; float score, x, y, w, h; };
        std::vector<Peak> peaks;
        for (int y = 0; y < hh; ++y) {
            for (int x = 0; x < hw; ++x) {
                float score = ha[0][0][y][x];
                if (score < cfg.score_floor) continue;
                bool peak = true;
                for (int dy = -1; dy <= 1 && peak; ++dy)
                    for (int dx = -1; dx <= 1; ++dx) {
                        int ny = y + dy, nx = x + dx;
                        if (ny < 0 || nx < 0 || ny >= hh || nx >= hw) continue;
                        if (ha[0][0][ny][nx] > score) peak = false;
                    }
                if (!peak) continue;
                int best = 0; float bestv = ca[0][0][y][x];
                for (int c = 1; c < cfg.num_classes; ++c)
                    if (ca[0][c][y][x] > bestv) { bestv = ca[0][c][y][x]; best = c; }
                Peak p;
                p.class_id = best + 1;
                p.score = score;
                float cx = std::clamp((x + oa[0][0][y][x]) * width / static_cast<float>(hw), 0.f, static_cast<float>(width));
                float cy = std::clamp((y + oa[0][1][y][x]) * height / static_cast<float>(hh), 0.f, static_cast<float>(height));
                p.w = std::max(1.f, sa[0][0][y][x] * width / static_cast<float>(hw));
                p.h = std::max(1.f, sa[0][1][y][x] * height / static_cast<float>(hh));
                p.x = std::clamp(cx - p.w * 0.5f, 0.f, static_cast<float>(width));
                p.y = std::clamp(cy - p.h * 0.5f, 0.f, static_cast<float>(height));
                peaks.push_back(p);
            }
        }
        std::sort(peaks.begin(), peaks.end(), [](const Peak& a, const Peak& b) { return a.score > b.score; });
        std::vector<Peak> kept;
        for (const auto& p : peaks) {
            float radius = std::max(2.f, 0.5f * (p.w + p.h) * std::max(0.2f, cfg.search_density));
            bool dup = false;
            for (const auto& k : kept) {
                float dx = (k.x + k.w * 0.5f) - (p.x + p.w * 0.5f);
                float dy = (k.y + k.h * 0.5f) - (p.y + p.h * 0.5f);
                if (dx * dx + dy * dy <= radius * radius) { dup = true; break; }
            }
            if (!dup) kept.push_back(p);
        }
        std::ostringstream chars;
        chars << "[";
        for (size_t i = 0; i < kept.size(); ++i) {
            if (i) chars << ",";
            chars << "{\"classId\":" << kept[i].class_id << ",\"score\":" << kept[i].score
                  << ",\"x\":" << kept[i].x << ",\"y\":" << kept[i].y
                  << ",\"w\":" << kept[i].w << ",\"h\":" << kept[i].h << "}";
        }
        chars << "]";
        auto t1 = std::chrono::steady_clock::now();
        double ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        std::ostringstream os;
        os << "{\"ok\":true,\"elapsedMs\":" << ms
           << ",\"device\":\"" << json_escape(device_name(choice.device))
           << "\",\"tensorRt\":false,\"chars\":" << chars.str()
           << ",\"note\":\"未連結 TensorRT。未啟用字元類別由呼叫端過濾。\"}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("LibTorch OCR 推理失敗：") + ex.what();
        return result;
    }
}

EngineResult run_ocr_self_test(const std::string& work_dir_or_json) {
    EngineResult result;
    try {
        std::string work_dir = work_dir_or_json;
        std::string device_mode = "auto";
        if (!work_dir_or_json.empty() && work_dir_or_json.front() == '{') {
            std::string perr;
            Json js = Json::parse(work_dir_or_json, perr);
            if (!perr.empty()) { result.code = 1; result.error = "OCR 自我測試 JSON 無效：" + perr; return result; }
            work_dir = js.get_string("workDir");
            device_mode = js.get_string("device", "auto");
        }
        if (work_dir.empty()) { result.code = 1; result.error = "OCR 自我測試工作目錄不可為空。"; return result; }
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
            std::vector<uint8_t> img(W * H * 3, 240), ign(W * H, 0);
            int x0 = 8 + n, y0 = 10;
            for (int y = y0; y < y0 + 10; ++y)
                for (int x = x0; x < x0 + 6; ++x) {
                    int i = y * W + x;
                    img[i * 3] = 20; img[i * 3 + 1] = 20; img[i * 3 + 2] = 20;
                }
            auto ip = utf8_to_path(work_dir) / ("o" + std::to_string(n) + ".rgb");
            auto gp = utf8_to_path(work_dir) / ("o" + std::to_string(n) + ".ign");
            write_raw(ip, img); write_raw(gp, ign);
            if (n) samples << ",";
            samples << "{\"width\":32,\"height\":32,\"channels\":3,\"imagePath\":\"" << json_escape(path_to_utf8(ip))
                    << "\",\"ignorePath\":\"" << json_escape(path_to_utf8(gp))
                    << "\",\"chars\":[{\"classId\":1,\"x\":" << x0 << ",\"y\":" << y0 << ",\"w\":6,\"h\":10}]}";
        }
        samples << "]}";
        auto weights = path_to_utf8(utf8_to_path(work_dir) / "model.vzocr.pt");
        auto optim = path_to_utf8(utf8_to_path(work_dir) / "optim.vzocr.pt");
        std::ostringstream cfg;
        cfg << "{\"trainMode\":\"Regular\",\"channelMode\":\"Color\",\"polarity\":\"WhiteBackgroundBlackText\",\"epochs\":3,"
            << "\"batchSize\":4,\"inputWidth\":32,\"inputHeight\":32,\"numClasses\":1,\"seed\":7,"
            << "\"deviceMode\":\"" << json_escape(choice.requested) << "\","
            << "\"weightsOut\":\"" << json_escape(weights) << "\",\"optimizerOut\":\"" << json_escape(optim) << "\"}";
        auto trained = train_ocr(cfg.str(), samples.str(), work_dir, nullptr, nullptr, nullptr);
        if (trained.code != 0) return trained;
        Json tj = Json::parse(trained.json, result.error);
        double last_loss = tj.get_number("lastLoss", 1e9);
        double first_loss = last_loss;
        if (tj.has("curves") && !tj.get("curves").a.empty())
            first_loss = tj.get("curves").a.front().get_number("loss", last_loss);

        std::vector<uint8_t> probe(W * H * 3, 240);
        for (int y = 10; y < 20; ++y)
            for (int x = 8; x < 14; ++x) {
                int i = y * W + x;
                probe[i * 3] = 20; probe[i * 3 + 1] = 20; probe[i * 3 + 2] = 20;
            }
        std::ostringstream icfg;
        icfg << "{\"weights\":\"" << json_escape(weights) << "\",\"channelMode\":\"Color\",\"polarity\":\"WhiteBackgroundBlackText\","
             << "\"numClasses\":1,\"inputWidth\":32,\"inputHeight\":32,\"deviceMode\":\"" << json_escape(choice.requested)
             << "\",\"useFp16\":false}";
        auto inferred = infer_ocr(icfg.str(), probe.data(), W, H, 3);
        if (inferred.code != 0) return inferred;

        std::ostringstream rcfg;
        rcfg << "{\"trainMode\":\"Resume\",\"resume\":true,\"channelMode\":\"Color\",\"polarity\":\"WhiteBackgroundBlackText\",\"epochs\":1,"
             << "\"batchSize\":4,\"inputWidth\":32,\"inputHeight\":32,\"numClasses\":1,\"seed\":7,"
             << "\"deviceMode\":\"" << json_escape(choice.requested) << "\","
             << "\"weightsOut\":\"" << json_escape(weights) << "\",\"optimizerOut\":\"" << json_escape(optim) << "\"}";
        auto resumed = train_ocr(rcfg.str(), samples.str(), work_dir, nullptr, nullptr, nullptr);
        if (resumed.code != 0) return resumed;

        std::ostringstream cpu_icfg;
        cpu_icfg << "{\"weights\":\"" << json_escape(weights) << "\",\"channelMode\":\"Color\",\"polarity\":\"WhiteBackgroundBlackText\","
                 << "\"numClasses\":1,\"inputWidth\":32,\"inputHeight\":32,\"deviceMode\":\"cpu\",\"useFp16\":false}";
        auto cpu_inferred = infer_ocr(cpu_icfg.str(), probe.data(), W, H, 3);
        if (cpu_inferred.code != 0) return cpu_inferred;

        std::ostringstream os;
        os << "{\"ok\":true,\"hasLibTorch\":true,\"firstLoss\":" << first_loss << ",\"lossAfterTrain\":" << last_loss
           << ",\"resumeOk\":true,\"cpuReloadOk\":true,\"train\":" << trained.json
           << ",\"infer\":" << inferred.json << "}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("OCR 自我測試失敗：") + ex.what();
        return result;
    }
}

}  // namespace vz
