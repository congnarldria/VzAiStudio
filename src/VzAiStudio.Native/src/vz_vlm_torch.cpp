#include "vz_json.h"
#include "vz_seg_engine.h"
#include "vz_torch_runtime.h"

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
#include <unordered_map>
#include <vector>

namespace vz {
namespace fs = std::filesystem;

namespace {

constexpr int kPromptDim = 32;

struct Box {
    int class_id = 1;
    float x = 0, y = 0, w = 0, h = 0;
    std::string class_name;
};

struct ClassPrompt {
    int id = 1;
    std::string name;
    std::string prompt;
};

struct Sample {
    int width = 0, height = 0, channels = 3;
    std::vector<uint8_t> image;
    std::vector<uint8_t> ignore;
    std::vector<Box> boxes;
};

struct TrainConfig {
    std::string architecture = "Simple";
    std::string channel_mode = "Color";
    bool resume = false;
    int epochs = 8;
    int batch_size = 2;
    int input_w = 128;
    int input_h = 128;
    int num_classes = 1;
    int seed = 0;
    std::string device_mode = "auto";
    int cpu_threads = 0;
    std::string weights_out;
    std::string optimizer_out;
    std::string inherit_weights;
    std::vector<ClassPrompt> classes;
};

struct InferConfig {
    std::string weights;
    std::string architecture = "Simple";
    std::string channel_mode = "Color";
    int num_classes = 1;
    int input_w = 128;
    int input_h = 128;
    bool use_fp16 = false;
    std::string device_mode = "auto";
    int cpu_threads = 0;
    float score_floor = 0.05f;
    std::vector<ClassPrompt> classes;
};

uint32_t fnv1a(const std::string& text) {
    uint32_t h = 2166136261u;
    for (unsigned char c : text) {
        h ^= c;
        h *= 16777619u;
    }
    return h;
}

/// 確定性文字提示詞特徵：類別名稱＋描述的雜湊與 n-gram。
std::vector<float> prompt_features(const std::vector<ClassPrompt>& classes, int num_classes) {
    std::vector<float> feat(static_cast<size_t>(kPromptDim), 0.f);
    auto add_text = [&](const std::string& text, float scale) {
        if (text.empty()) return;
        uint32_t h = fnv1a(text);
        for (int i = 0; i < kPromptDim; ++i) {
            h = h * 1664525u + 1013904223u;
            feat[static_cast<size_t>(i)] += scale * (static_cast<float>(h % 1000) / 500.f - 1.f);
        }
        for (size_t i = 0; i < text.size(); ++i) {
            unsigned char c = static_cast<unsigned char>(text[i]);
            feat[c % kPromptDim] += scale * 0.15f;
            if (i + 1 < text.size()) {
                unsigned char n = static_cast<unsigned char>(text[i + 1]);
                feat[(c * 31u + n) % kPromptDim] += scale * 0.1f;
            }
        }
    };
    if (classes.empty()) {
        add_text("目標", 1.f);
    } else {
        for (const auto& c : classes) {
            add_text(c.name, 1.f);
            add_text(c.prompt, 0.8f);
        }
    }
    (void)num_classes;
    float norm = 1e-6f;
    for (float v : feat) norm += v * v;
    norm = std::sqrt(norm);
    for (float& v : feat) v /= norm;
    return feat;
}

int base_ch(const std::string& arch) {
    return arch == "Complex" ? 24 : 16;
}

/// 輕量多層卷積特徵編碼器＋文字提示條件投影＋檢測熱圖／框回歸頭。
struct VlmAdapterNetImpl : torch::nn::Module {
    torch::nn::Conv2d e1{nullptr}, e2{nullptr}, e3{nullptr};
    torch::nn::Linear prompt_proj{nullptr};
    torch::nn::Conv2d hm{nullptr}, box{nullptr};
    bool complex = false;
    int in_ch = 3;
    int feat_ch = 32;
    int num_classes = 1;

    VlmAdapterNetImpl(int input_channels, int classes, const std::string& arch) {
        in_ch = input_channels;
        num_classes = std::max(1, classes);
        complex = arch == "Complex";
        int b = base_ch(arch);
        feat_ch = b * 2;
        e1 = register_module("e1", torch::nn::Conv2d(torch::nn::Conv2dOptions(in_ch, b, 3).stride(2).padding(1)));
        e2 = register_module("e2", torch::nn::Conv2d(torch::nn::Conv2dOptions(b, b * 2, 3).stride(2).padding(1)));
        if (complex)
            e3 = register_module("e3", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 2, b * 2, 3).stride(1).padding(1)));
        prompt_proj = register_module("prompt_proj", torch::nn::Linear(kPromptDim, feat_ch));
        hm = register_module("hm", torch::nn::Conv2d(torch::nn::Conv2dOptions(feat_ch, num_classes, 1)));
        box = register_module("box", torch::nn::Conv2d(torch::nn::Conv2dOptions(feat_ch, 4, 1)));
    }

    torch::Tensor encode(torch::Tensor x, torch::Tensor prompt) {
        x = torch::relu(e1(x));
        x = torch::relu(e2(x));
        if (complex) x = torch::relu(e3(x));
        auto cond = prompt_proj(prompt).view({prompt.size(0), feat_ch, 1, 1});
        return x + cond;
    }

    std::vector<torch::Tensor> forward_heads(torch::Tensor x, torch::Tensor prompt) {
        auto feat = encode(x, prompt);
        return {hm(feat), box(feat)};
    }
};
TORCH_MODULE(VlmAdapterNet);

void save_module(VlmAdapterNet& model, const std::string& path) {
    model->to(torch::kCPU);
    torch::serialize::OutputArchive archive;
    model->save(archive);
    { std::ofstream out(utf8_to_path(path), std::ios::binary); if (!out) throw std::runtime_error("無法寫入 VLM 模型檔：" + path); archive.save_to(out); }
}

void load_module(VlmAdapterNet& model, const std::string& path, const torch::Device& device) {
    torch::serialize::InputArchive archive;
    { std::ifstream in(utf8_to_path(path), std::ios::binary); if (!in) throw std::runtime_error("無法讀取 VLM 模型檔：" + path); archive.load_from(in, device); }
    model->load(archive);
    model->to(device);
}

int inherit_backbone(VlmAdapterNet& dest, const std::string& path, const torch::Device& device) {
    // 類別表可能已變更：依序嘗試常見類別數，只複製名稱與形狀都相符的骨幹參數。
    std::vector<int> try_classes = {dest->num_classes};
    for (int c = 1; c <= 16; ++c) {
        if (c != dest->num_classes) try_classes.push_back(c);
    }
    VlmAdapterNet src{nullptr};
    bool loaded = false;
    for (int classes : try_classes) {
        try {
            src = VlmAdapterNet(dest->in_ch, classes, dest->complex ? "Complex" : "Simple");
            load_module(src, path, device);
            loaded = true;
            break;
        } catch (...) {
            loaded = false;
        }
    }
    if (!loaded) return 0;

    std::unordered_map<std::string, torch::Tensor> src_params;
    for (const auto& item : src->named_parameters())
        src_params[item.key()] = item.value();
    int copied = 0;
    torch::NoGradGuard no_grad;
    for (auto& item : dest->named_parameters()) {
        auto it = src_params.find(item.key());
        if (it == src_params.end()) continue;
        if (it->second.sizes() != item.value().sizes()) continue;
        item.value().copy_(it->second.to(item.value().device()).to(item.value().dtype()));
        ++copied;
    }
    return copied;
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

void draw_gaussian(float* hm, int hw, int hh, int cx, int cy, float sigma) {
    int r = std::max(1, static_cast<int>(std::ceil(sigma * 3)));
    for (int y = std::max(0, cy - r); y <= std::min(hh - 1, cy + r); ++y) {
        for (int x = std::max(0, cx - r); x <= std::min(hw - 1, cx + r); ++x) {
            float d2 = static_cast<float>((x - cx) * (x - cx) + (y - cy) * (y - cy));
            float v = std::exp(-d2 / (2 * sigma * sigma));
            hm[y * hw + x] = std::max(hm[y * hw + x], v);
        }
    }
}

bool box_ignored(const Sample& s, const Box& box) {
    int cx = static_cast<int>(std::lround(box.x + box.w * 0.5f));
    int cy = static_cast<int>(std::lround(box.y + box.h * 0.5f));
    if (cx >= 0 && cy >= 0 && cx < s.width && cy < s.height && !s.ignore.empty() && s.ignore[cy * s.width + cx])
        return true;
    return false;
}

std::vector<ClassPrompt> parse_classes(const Json& js) {
    std::vector<ClassPrompt> out;
    if (!js.has("classes") || js.get("classes").type != Json::Type::Array)
        return out;
    for (const auto& item : js.get("classes").a) {
        ClassPrompt c;
        c.id = std::max(1, item.get_int("id", item.get_int("classId", 1)));
        c.name = item.get_string("name", item.get_string("className", "類別"));
        c.prompt = item.get_string("prompt", item.get_string("description", c.name));
        out.push_back(std::move(c));
    }
    return out;
}

bool load_sample(const Json& js, Sample& s, std::string& error) {
    s.width = js.get_int("width");
    s.height = js.get_int("height");
    s.channels = js.get_int("channels", 3);
    if (s.width <= 0 || s.height <= 0 || (s.channels != 1 && s.channels != 3)) {
        error = "VLM 微調樣本寬高或通道數無效。";
        return false;
    }
    std::vector<uint8_t> raw;
    auto image_path = js.get_string("imagePath");
    int pixels = s.width * s.height;
    if (!read_file_bytes(image_path, raw) || static_cast<int>(raw.size()) < pixels * s.channels) {
        error = "無法讀取 VLM 微調樣本影像：" + image_path;
        return false;
    }
    s.image.assign(raw.begin(), raw.begin() + pixels * s.channels);
    s.ignore.assign(pixels, 0);
    auto ign = js.get_string("ignorePath");
    if (!ign.empty()) {
        if (!read_file_bytes(ign, raw) || static_cast<int>(raw.size()) < pixels) {
            error = "無法讀取 VLM 不學習遮罩。";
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
            box.class_name = b.get_string("className");
            s.boxes.push_back(box);
        }
    }
    return true;
}

TrainConfig parse_train(const Json& js) {
    TrainConfig c;
    c.architecture = js.get_string("architecture", "Simple");
    c.channel_mode = js.get_string("channelMode", "Color");
    c.resume = js.get_bool("resume", false) || js.get_string("trainMode") == "Resume";
    c.epochs = std::clamp(js.get_int("epochs", 8), 1, 20000);
    c.batch_size = std::clamp(js.get_int("batchSize", 2), 1, 512);
    c.input_w = std::clamp(js.get_int("inputWidth", 128), 128, 1024);
    c.input_h = std::clamp(js.get_int("inputHeight", 128), 128, 1024);
    c.num_classes = std::clamp(js.get_int("numClasses", 1), 1, 254);
    c.seed = js.get_int("seed", 0);
    c.device_mode = js.get_string("deviceMode", "auto");
    c.cpu_threads = js.get_int("cpuThreads", 0);
    c.weights_out = js.get_string("weightsOut");
    c.optimizer_out = js.get_string("optimizerOut");
    c.inherit_weights = js.get_string("inheritWeightsPath");
    c.classes = parse_classes(js);
    if (!c.classes.empty())
        c.num_classes = std::max(c.num_classes, static_cast<int>(c.classes.size()));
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
    return err.empty() ? js.get_int("completedEpochs", 0) : 0;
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

torch::Tensor make_prompt_batch(const std::vector<ClassPrompt>& classes, int num_classes, int batch, const torch::Device& device) {
    auto feat = prompt_features(classes, num_classes);
    auto t = torch::from_blob(feat.data(), {1, kPromptDim}, torch::kFloat32).clone();
    return t.repeat({batch, 1}).to(device);
}

}  // namespace

EngineResult train_vlm_adapter(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user) {
    EngineResult result;
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) { result.code = 1; result.error = "VLM 微調訓練組態 JSON 無效：" + err; return result; }
    Json smpj = Json::parse(samples_json, err);
    if (!err.empty()) { result.code = 1; result.error = "VLM 微調樣本清單 JSON 無效：" + err; return result; }
    TrainConfig cfg = parse_train(cfgj);
    if (smpj.type != Json::Type::Object || !smpj.has("samples") || smpj.get("samples").a.empty()) {
        result.code = 1; result.error = "VLM 微調訓練樣本清單是空的。"; return result;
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
        unsigned seed = cfg.seed != 0 ? static_cast<unsigned>(cfg.seed) : 13u;
        apply_training_seed(static_cast<uint64_t>(seed));
        auto model = VlmAdapterNet(in_ch, cfg.num_classes, cfg.architecture);
        std::string weights_out = cfg.weights_out.empty() ? path_to_utf8(utf8_to_path(output_dir) / "model.vzvlm.pt") : cfg.weights_out;
        std::string optim_out = cfg.optimizer_out.empty() ? path_to_utf8(utf8_to_path(output_dir) / "optim.vzvlm.pt") : cfg.optimizer_out;
        int start_epoch = 0;
        int inherited = 0;
        std::string inherit_note;
        if (!cfg.inherit_weights.empty()) {
            if (!fs::exists(utf8_to_path(cfg.inherit_weights))) {
                result.code = 1; result.error = "找不到要繼承的上次模型：" + cfg.inherit_weights; return result;
            }
            inherited = inherit_backbone(model, cfg.inherit_weights, device);
            inherit_note = cfg.inherit_weights;
        }
        if (cfg.resume) {
            if (!fs::exists(utf8_to_path(weights_out)) || !fs::exists(utf8_to_path(optim_out))) {
                result.code = 1; result.error = "找不到 VLM 微調續訓檢查點（model.vzvlm.pt、optim.vzvlm.pt）。"; return result;
            }
            load_module(model, weights_out, device);
            start_epoch = read_completed_epochs(output_dir);
        }
        model->to(device);
        convert_floating_dtype(*model, torch::kFloat32);
        model->train();
        torch::optim::Adam optimizer(model->parameters(), torch::optim::AdamOptions(1e-3));
        if (cfg.resume && fs::exists(utf8_to_path(optim_out)))
            { std::ifstream in(utf8_to_path(optim_out), std::ios::binary); if (!in) throw std::runtime_error("無法讀取 VLM 最佳化器：" + optim_out); torch::load(optimizer, in); }

        std::mt19937 rng{seed};
        int target = start_epoch + cfg.epochs;
        double last_loss = 0;
        std::ostringstream curve;
        std::string prev = cfg.resume ? previous_curves_json(output_dir) : "[]";
        bool first_new = true;
        if (prev.size() >= 2 && prev.front() == '[' && prev.back() == ']') {
            curve << prev.substr(0, prev.size() - 1);
            if (prev.size() > 2) first_new = false;
        } else {
            curve << "[";
        }

        auto t0 = std::chrono::steady_clock::now();
        int finished = start_epoch;
        const int stride = 4;
        int hw = std::max(1, cfg.input_w / stride);
        int hh = std::max(1, cfg.input_h / stride);

        for (int epoch = start_epoch; epoch < target; ++epoch) {
            if (stop_flag && *stop_flag) break;
            std::vector<int> order(samples.size());
            for (size_t i = 0; i < order.size(); ++i) order[i] = static_cast<int>(i);
            std::shuffle(order.begin(), order.end(), rng);
            double epoch_loss = 0;
            int steps = 0;
            for (size_t i = 0; i < order.size(); i += static_cast<size_t>(cfg.batch_size)) {
                size_t end = std::min(order.size(), i + static_cast<size_t>(cfg.batch_size));
                std::vector<torch::Tensor> batch;
                std::vector<torch::Tensor> hm_tgts;
                std::vector<torch::Tensor> box_tgts;
                std::vector<torch::Tensor> masks;
                for (size_t k = i; k < end; ++k) {
                    const Sample& s = samples[static_cast<size_t>(order[k])];
                    batch.push_back(sample_to_input(s, cfg.input_w, cfg.input_h));
                    std::vector<float> hm(static_cast<size_t>(cfg.num_classes * hh * hw), 0.f);
                    std::vector<float> bx(static_cast<size_t>(4 * hh * hw), 0.f);
                    std::vector<float> mk(static_cast<size_t>(hh * hw), 0.f);
                    for (const auto& box : s.boxes) {
                        if (box_ignored(s, box)) continue;
                        int cid = std::clamp(box.class_id, 1, cfg.num_classes) - 1;
                        float cx = (box.x + box.w * 0.5f) * hw / std::max(1, s.width);
                        float cy = (box.y + box.h * 0.5f) * hh / std::max(1, s.height);
                        int ix = std::clamp(static_cast<int>(cx), 0, hw - 1);
                        int iy = std::clamp(static_cast<int>(cy), 0, hh - 1);
                        draw_gaussian(hm.data() + cid * hh * hw, hw, hh, ix, iy, 1.2f);
                        int idx = iy * hw + ix;
                        bx[idx] = std::max(1.f, box.w * hw / std::max(1, s.width));
                        bx[hh * hw + idx] = std::max(1.f, box.h * hh / std::max(1, s.height));
                        bx[2 * hh * hw + idx] = cx - ix;
                        bx[3 * hh * hw + idx] = cy - iy;
                        mk[idx] = 1.f;
                    }
                    hm_tgts.push_back(torch::from_blob(hm.data(), {cfg.num_classes, hh, hw}, torch::kFloat32).clone());
                    box_tgts.push_back(torch::from_blob(bx.data(), {4, hh, hw}, torch::kFloat32).clone());
                    masks.push_back(torch::from_blob(mk.data(), {1, hh, hw}, torch::kFloat32).clone());
                }
                auto input = torch::stack(batch).to(device);
                auto prompt = make_prompt_batch(cfg.classes, cfg.num_classes, static_cast<int>(batch.size()), device);
                auto hm_t = torch::stack(hm_tgts).to(device);
                auto bx_t = torch::stack(box_tgts).to(device);
                auto mk_t = torch::stack(masks).to(device);
                optimizer.zero_grad();
                auto heads = model->forward_heads(input, prompt);
                auto pred_hm = heads[0];
                auto pred_bx = heads[1];
                if (pred_hm.size(2) != hh || pred_hm.size(3) != hw) {
                    pred_hm = torch::nn::functional::interpolate(
                        pred_hm, torch::nn::functional::InterpolateFuncOptions().size(std::vector<int64_t>{hh, hw}).mode(torch::kBilinear).align_corners(false));
                    pred_bx = torch::nn::functional::interpolate(
                        pred_bx, torch::nn::functional::InterpolateFuncOptions().size(std::vector<int64_t>{hh, hw}).mode(torch::kBilinear).align_corners(false));
                }
                auto hm_loss = torch::mse_loss(torch::sigmoid(pred_hm), hm_t);
                auto box_loss = torch::l1_loss(pred_bx * mk_t, bx_t * mk_t);
                auto loss = hm_loss + 0.15 * box_loss;
                loss.backward();
                optimizer.step();
                epoch_loss += loss.item<double>();
                ++steps;
            }
            if (steps == 0 && stop_flag && *stop_flag) break;
            last_loss = steps ? epoch_loss / steps : 0;
            finished = epoch + 1;
            if (!first_new) curve << ",";
            first_new = false;
            curve << "{\"epoch\":" << finished << ",\"loss\":" << last_loss << ",\"recall\":0,\"precision\":0}";
            if (progress) progress(finished, target, last_loss, 0, 0, "{}", user);
        }
        curve << "]";
        bool saved_checkpoint = (finished > start_epoch);
        auto t1 = std::chrono::steady_clock::now();
        double total_ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        if (saved_checkpoint) {
            save_module(model, weights_out);
            { std::ofstream out(utf8_to_path(optim_out), std::ios::binary); if (!out) throw std::runtime_error("無法寫入 VLM 最佳化器：" + optim_out); torch::save(optimizer, out); }
            std::ostringstream resume;
            resume << "{\"format\":\"vzresume\",\"module\":\"vlm-adapter\",\"completedEpochs\":" << finished
                   << ",\"targetEpochs\":" << target << ",\"seed\":" << cfg.seed
                   << ",\"device\":\"" << json_escape(device_name(choice.device))
                   << "\",\"architecture\":\"" << json_escape(cfg.architecture)
                   << "\",\"weightsFile\":\"model.vzvlm.pt\",\"optimizerFile\":\"optim.vzvlm.pt\""
                   << ",\"inheritWeightsPath\":\"" << json_escape(inherit_note)
                   << "\",\"inheritedTensors\":" << inherited
                   << ",\"curves\":" << curve.str() << "}";
            { std::ofstream rf(utf8_to_path(output_dir) / "resume-meta.json"); rf << json_finite(resume.str()); }
            std::ostringstream meta;
            meta << "{\"format\":\"vzmodel\",\"module\":\"vlm-adapter\",\"honesty\":\"本機輕量視覺提示微調模型（LibTorch，非大型 Qwen/VLM 權重）\""
                 << ",\"architecture\":\"" << json_escape(cfg.architecture)
                 << "\",\"numClasses\":" << cfg.num_classes
                 << ",\"inputWidth\":" << cfg.input_w << ",\"inputHeight\":" << cfg.input_h
                 << ",\"weightsFile\":\"model.vzvlm.pt\",\"inheritWeightsPath\":\"" << json_escape(inherit_note)
                 << "\",\"inheritedTensors\":" << inherited << "}";
            { std::ofstream mf(utf8_to_path(output_dir) / "model-meta.json"); mf << json_finite(meta.str()); }
        }
        std::ostringstream os;
        os << "{\"ok\":true,\"stopped\":" << ((stop_flag && *stop_flag) ? "true" : "false")
           << ",\"savedCheckpoint\":" << (saved_checkpoint ? "true" : "false")
           << ",\"epochsFinished\":" << finished << ",\"targetEpochs\":" << target
           << ",\"lastLoss\":" << last_loss << ",\"numClasses\":" << cfg.num_classes
           << ",\"inputWidth\":" << cfg.input_w << ",\"inputHeight\":" << cfg.input_h
           << ",\"inheritedTensors\":" << inherited
           << ",\"inheritWeightsPath\":\"" << json_escape(inherit_note) << "\""
           << ",\"totalMs\":" << total_ms << ",\"device\":\"" << json_escape(device_name(choice.device))
           << "\",\"fp16\":false,\"curves\":" << curve.str()
           << ",\"honesty\":\"本機輕量視覺提示微調模型（LibTorch，非大型 Qwen/VLM 權重）\"}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("LibTorch VLM 微調訓練失敗：") + ex.what();
        return result;
    }
}

EngineResult infer_vlm_adapter(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels) {
    EngineResult result;
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) { result.code = 1; result.error = "VLM 微調推理組態 JSON 無效：" + err; return result; }
    InferConfig cfg;
    cfg.weights = cfgj.get_string("weights");
    cfg.architecture = cfgj.get_string("architecture", "Simple");
    cfg.channel_mode = cfgj.get_string("channelMode", "Color");
    cfg.num_classes = std::clamp(cfgj.get_int("numClasses", 1), 1, 254);
    cfg.input_w = std::clamp(cfgj.get_int("inputWidth", 128), 128, 1024);
    cfg.input_h = std::clamp(cfgj.get_int("inputHeight", 128), 128, 1024);
    cfg.device_mode = cfgj.get_string("deviceMode", "auto");
    cfg.cpu_threads = cfgj.get_int("cpuThreads", 0);
    cfg.score_floor = static_cast<float>(cfgj.get_number("scoreFloor", 0.05));
    cfg.use_fp16 = cfgj.get_bool("useFp16", false);
    cfg.classes = parse_classes(cfgj);
    if (!image || width <= 0 || height <= 0 || (channels != 1 && channels != 3)) {
        result.code = 1; result.error = "VLM 微調推理影像尺寸或通道無效。"; return result;
    }
    if (cfg.weights.empty() || !fs::exists(utf8_to_path(cfg.weights))) {
        result.code = 1; result.error = "找不到 VLM 微調模型權重：" + cfg.weights; return result;
    }
    try {
        auto t0 = std::chrono::steady_clock::now();
        auto choice = resolve_device(cfg.device_mode, cfg.device_mode != "cpu", cfg.use_fp16, cfg.cpu_threads);
        if (!choice.ok) { result.code = 1; result.error = choice.error; return result; }
        int in_ch = (cfg.channel_mode == "Gray" || cfg.channel_mode == "Grayscale") ? 1 : 3;
        auto model = VlmAdapterNet(in_ch, cfg.num_classes, cfg.architecture);
        load_module(model, cfg.weights, choice.device);
        model->eval();
        convert_floating_dtype(*model, (cfg.use_fp16 && choice.use_cuda) ? torch::kFloat16 : torch::kFloat32);

        Sample s;
        s.width = width; s.height = height; s.channels = channels;
        s.image.assign(image, image + width * height * channels);
        if (cfg.channel_mode == "Gray" || cfg.channel_mode == "Grayscale") to_gray(s);

        c10::InferenceMode infer_guard;
        auto input = sample_to_input(s, cfg.input_w, cfg.input_h).unsqueeze(0).to(choice.device);
        if (cfg.use_fp16 && choice.use_cuda) input = input.to(torch::kFloat16);
        else input = input.to(torch::kFloat32);
        auto prompt = make_prompt_batch(cfg.classes, cfg.num_classes, 1, choice.device);
        if (cfg.use_fp16 && choice.use_cuda) prompt = prompt.to(torch::kFloat16);
        auto heads = model->forward_heads(input, prompt);
        auto hm = torch::sigmoid(heads[0].to(torch::kFloat32)).to(torch::kCPU).contiguous();
        auto bx = heads[1].to(torch::kFloat32).to(torch::kCPU).contiguous();
        int hh = static_cast<int>(hm.size(2));
        int hw = static_cast<int>(hm.size(3));
        auto ha = hm.accessor<float, 4>();
        auto ba = bx.accessor<float, 4>();
        std::ostringstream boxes;
        boxes << "[";
        bool first = true;
        for (int c = 0; c < cfg.num_classes; ++c) {
            std::string class_name = "類別" + std::to_string(c + 1);
            for (const auto& cp : cfg.classes) {
                if (cp.id == c + 1) { class_name = cp.name; break; }
            }
            for (int y = 0; y < hh; ++y) {
                for (int x = 0; x < hw; ++x) {
                    float score = ha[0][c][y][x];
                    if (score < cfg.score_floor) continue;
                    bool peak = true;
                    for (int dy = -1; dy <= 1 && peak; ++dy)
                        for (int dx = -1; dx <= 1; ++dx) {
                            int ny = y + dy, nx = x + dx;
                            if (ny < 0 || nx < 0 || ny >= hh || nx >= hw) continue;
                            if (ha[0][c][ny][nx] > score) peak = false;
                        }
                    if (!peak) continue;
                    float cx = (x + ba[0][2][y][x]) * width / static_cast<float>(std::max(1, hw));
                    float cy = (y + ba[0][3][y][x]) * height / static_cast<float>(std::max(1, hh));
                    float bw = std::max(1.f, ba[0][0][y][x] * width / static_cast<float>(std::max(1, hw)));
                    float bh = std::max(1.f, ba[0][1][y][x] * height / static_cast<float>(std::max(1, hh)));
                    float x0 = std::clamp(cx - bw * 0.5f, 0.f, static_cast<float>(width));
                    float y0 = std::clamp(cy - bh * 0.5f, 0.f, static_cast<float>(height));
                    float x1 = std::clamp(cx + bw * 0.5f, 0.f, static_cast<float>(width));
                    float y1 = std::clamp(cy + bh * 0.5f, 0.f, static_cast<float>(height));
                    if (x1 <= x0) x1 = std::min(static_cast<float>(width), x0 + 1.f);
                    if (y1 <= y0) y1 = std::min(static_cast<float>(height), y0 + 1.f);
                    if (!first) boxes << ",";
                    first = false;
                    boxes << "{\"classId\":" << (c + 1)
                          << ",\"className\":\"" << json_escape(class_name) << "\""
                          << ",\"score\":" << score
                          << ",\"x\":" << x0 << ",\"y\":" << y0
                          << ",\"w\":" << (x1 - x0) << ",\"h\":" << (y1 - y0)
                          << ",\"reason\":\"本機輕量視覺提示微調模型熱圖峰值\"}";
                }
            }
        }
        boxes << "]";
        auto t1 = std::chrono::steady_clock::now();
        double ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        std::ostringstream os;
        os << "{\"ok\":true,\"elapsedMs\":" << ms
           << ",\"device\":\"" << json_escape(device_name(choice.device))
           << "\",\"fp16\":" << ((cfg.use_fp16 && choice.use_cuda) ? "true" : "false")
           << ",\"boxes\":" << boxes.str()
           << ",\"honesty\":\"本機輕量視覺提示微調模型（LibTorch，非大型 Qwen/VLM 權重）。候選框以低分門檻輸出，閾值變更由呼叫端重算。\"}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("LibTorch VLM 微調推理失敗：") + ex.what();
        return result;
    }
}

EngineResult run_vlm_adapter_self_test(const std::string& work_dir_or_json) {
    EngineResult result;
    try {
        std::string work_dir = work_dir_or_json;
        std::string device_mode = "auto";
        if (!work_dir_or_json.empty() && work_dir_or_json.front() == '{') {
            std::string perr;
            Json js = Json::parse(work_dir_or_json, perr);
            if (!perr.empty()) { result.code = 1; result.error = "VLM 自我測試 JSON 無效：" + perr; return result; }
            work_dir = js.get_string("workDir");
            device_mode = js.get_string("device", "auto");
        }
        if (work_dir.empty()) { result.code = 1; result.error = "VLM 自我測試工作目錄不可為空。"; return result; }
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
            std::vector<uint8_t> img(W * H * 3, 28), ign(W * H, 0);
            int x0 = 8 + (n % 2), y0 = 8;
            for (int y = y0; y < y0 + 10; ++y)
                for (int x = x0; x < x0 + 10; ++x) {
                    int i = y * W + x;
                    img[i * 3] = 220; img[i * 3 + 1] = 48; img[i * 3 + 2] = 48;
                }
            ign[(H - 1) * W + (W - 1)] = 1;
            auto ip = utf8_to_path(work_dir) / ("v" + std::to_string(n) + ".rgb");
            auto gp = utf8_to_path(work_dir) / ("v" + std::to_string(n) + ".ign");
            write_raw(ip, img); write_raw(gp, ign);
            if (n) samples << ",";
            samples << "{\"width\":32,\"height\":32,\"channels\":3,\"imagePath\":\"" << json_escape(path_to_utf8(ip))
                    << "\",\"ignorePath\":\"" << json_escape(path_to_utf8(gp))
                    << "\",\"boxes\":[{\"classId\":1,\"className\":\"刮痕\",\"x\":" << x0 << ",\"y\":" << y0 << ",\"w\":10,\"h\":10}]}";
        }
        samples << "]}";
        auto weights = path_to_utf8(utf8_to_path(work_dir) / "model.vzvlm.pt");
        auto optim = path_to_utf8(utf8_to_path(work_dir) / "optim.vzvlm.pt");
        std::ostringstream cfg;
        cfg << "{\"architecture\":\"Simple\",\"channelMode\":\"Color\",\"epochs\":4,"
            << "\"batchSize\":2,\"inputWidth\":128,\"inputHeight\":128,\"numClasses\":1,\"seed\":11,"
            << "\"deviceMode\":\"" << json_escape(choice.requested) << "\",\"cpuThreads\":" << choice.cpu_threads
            << ",\"weightsOut\":\"" << json_escape(weights) << "\",\"optimizerOut\":\"" << json_escape(optim)
            << "\",\"classes\":[{\"id\":1,\"name\":\"刮痕\",\"prompt\":\"表面細長刮痕\"}]}";
        auto trained = train_vlm_adapter(cfg.str(), samples.str(), work_dir, nullptr, nullptr, nullptr);
        if (trained.code != 0) return trained;
        Json tj = Json::parse(trained.json, result.error);
        double last_loss = tj.get_number("lastLoss", 1e9);
        double first_loss = last_loss;
        if (tj.has("curves") && !tj.get("curves").a.empty())
            first_loss = tj.get("curves").a.front().get_number("loss", last_loss);
        if (!(last_loss < first_loss)) {
            result.code = 4; result.error = "VLM 自我測試失敗：訓練 loss 沒有下降。"; return result;
        }

        std::vector<uint8_t> probe(W * H * 3, 28);
        for (int y = 8; y < 18; ++y)
            for (int x = 8; x < 18; ++x) {
                int i = y * W + x;
                probe[i * 3] = 220; probe[i * 3 + 1] = 48; probe[i * 3 + 2] = 48;
            }
        std::ostringstream icfg;
        icfg << "{\"weights\":\"" << json_escape(weights) << "\",\"architecture\":\"Simple\",\"channelMode\":\"Color\","
             << "\"numClasses\":1,\"inputWidth\":128,\"inputHeight\":128,\"deviceMode\":\"" << json_escape(choice.requested)
             << "\",\"useFp16\":false,\"scoreFloor\":0.01,\"classes\":[{\"id\":1,\"name\":\"刮痕\",\"prompt\":\"表面細長刮痕\"}]}";
        auto inferred = infer_vlm_adapter(icfg.str(), probe.data(), W, H, 3);
        if (inferred.code != 0) return inferred;

        std::ostringstream rcfg;
        rcfg << "{\"architecture\":\"Simple\",\"resume\":true,\"trainMode\":\"Resume\",\"channelMode\":\"Color\",\"epochs\":1,"
             << "\"batchSize\":2,\"inputWidth\":128,\"inputHeight\":128,\"numClasses\":1,\"seed\":11,"
             << "\"deviceMode\":\"" << json_escape(choice.requested) << "\","
             << "\"weightsOut\":\"" << json_escape(weights) << "\",\"optimizerOut\":\"" << json_escape(optim)
             << "\",\"classes\":[{\"id\":1,\"name\":\"刮痕\",\"prompt\":\"表面細長刮痕\"}]}";
        auto resumed = train_vlm_adapter(rcfg.str(), samples.str(), work_dir, nullptr, nullptr, nullptr);
        if (resumed.code != 0) return resumed;

        auto inherit_dir = path_to_utf8(utf8_to_path(work_dir) / "inherit");
        fs::create_directories(utf8_to_path(inherit_dir));
        auto inherit_w = path_to_utf8(utf8_to_path(inherit_dir) / "model.vzvlm.pt");
        auto inherit_o = path_to_utf8(utf8_to_path(inherit_dir) / "optim.vzvlm.pt");
        std::ostringstream icfg2;
        icfg2 << "{\"architecture\":\"Simple\",\"channelMode\":\"Color\",\"epochs\":2,"
              << "\"batchSize\":2,\"inputWidth\":128,\"inputHeight\":128,\"numClasses\":2,\"seed\":11,"
              << "\"deviceMode\":\"" << json_escape(choice.requested) << "\","
              << "\"weightsOut\":\"" << json_escape(inherit_w) << "\",\"optimizerOut\":\"" << json_escape(inherit_o)
              << "\",\"inheritWeightsPath\":\"" << json_escape(weights)
              << "\",\"classes\":[{\"id\":1,\"name\":\"刮痕\",\"prompt\":\"表面細長刮痕\"},{\"id\":2,\"name\":\"髒污\",\"prompt\":\"局部髒污\"}]}";
        auto inherited = train_vlm_adapter(icfg2.str(), samples.str(), inherit_dir, nullptr, nullptr, nullptr);
        if (inherited.code != 0) return inherited;
        Json ij = Json::parse(inherited.json, result.error);
        int inherited_tensors = ij.get_int("inheritedTensors", 0);
        if (inherited_tensors <= 0) {
            result.code = 4; result.error = "VLM 自我測試失敗：繼承上次模型沒有遷移任何骨幹權重。"; return result;
        }

        std::ostringstream cpu_icfg;
        cpu_icfg << "{\"weights\":\"" << json_escape(weights) << "\",\"architecture\":\"Simple\",\"channelMode\":\"Color\","
                 << "\"numClasses\":1,\"inputWidth\":128,\"inputHeight\":128,\"deviceMode\":\"cpu\",\"useFp16\":false,\"scoreFloor\":0.01}";
        auto cpu_inferred = infer_vlm_adapter(cpu_icfg.str(), probe.data(), W, H, 3);
        if (cpu_inferred.code != 0) return cpu_inferred;

        std::ostringstream os;
        os << "{\"ok\":true,\"hasLibTorch\":true,\"firstLoss\":" << first_loss << ",\"lossAfterTrain\":" << last_loss
           << ",\"resumeOk\":true,\"inheritOk\":true,\"cpuReloadOk\":true,\"inheritedTensors\":" << inherited_tensors
           << ",\"train\":" << trained.json << ",\"infer\":" << inferred.json
           << ",\"resume\":" << resumed.json << ",\"inherit\":" << inherited.json
           << ",\"honesty\":\"本機輕量視覺提示微調模型（LibTorch，非大型 Qwen/VLM 權重）\"}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("VLM 自我測試失敗：") + ex.what();
        return result;
    }
}

}  // namespace vz
