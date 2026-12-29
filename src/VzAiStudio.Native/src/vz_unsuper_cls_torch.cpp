#include "vz_json.h"
#include "vz_patchcore.h"
#include "vz_efficientad.h"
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
#include <stdexcept>
#include <vector>

namespace vz {
namespace fs = std::filesystem;

namespace {

struct Sample {
    int width = 0, height = 0, channels = 3;
    std::vector<uint8_t> image;
};

struct TrainConfig {
    std::string architecture = "Simple";
    std::string channel_mode = "Color";
    bool resume = false;
    bool incremental = false;
    int epochs = 10;
    int batch_size = 4;
    int input_w = 64;
    int input_h = 64;
    int seed = 0;
    std::string device_mode = "auto";
    int cpu_threads = 0;
    std::string weights_out;
    std::string optimizer_out;
    bool flip_v = false, flip_h = false, rot90 = false, rot180 = false;
    bool crop_overflow = false, slight_rot = false, shift_v = false, shift_h = false, scale = false, distort = false;
    double light = 0, contrast = 0, noise = 0, sharpen = 0, color_filter = 0, light_grad = 0;
};

struct InferConfig {
    std::string weights;
    std::string architecture = "Simple";
    std::string channel_mode = "Color";
    std::string center_path;
    int input_w = 64;
    int input_h = 64;
    double ng_threshold = 0.5;
    double defect_radius = 0;
    bool auto_radius = true;
    bool use_fp16 = false;
    std::string device_mode = "auto";
    int cpu_threads = 0;
};

/// 自編碼器：重建誤差加上潛在特徵與 OK 中心的距離，作為整圖異常分數。
struct UnsuperClsNetImpl : torch::nn::Module {
    torch::nn::Conv2d e1{nullptr}, e2{nullptr};
    torch::nn::ConvTranspose2d d1{nullptr}, d2{nullptr};
    int in_ch = 3;
    int latent_ch = 32;

    UnsuperClsNetImpl(int input_channels, const std::string& arch) {
        in_ch = input_channels;
        int b = arch == "Complex" ? 24 : 16;
        latent_ch = b * 2;
        e1 = register_module("e1", torch::nn::Conv2d(torch::nn::Conv2dOptions(in_ch, b, 3).stride(2).padding(1)));
        e2 = register_module("e2", torch::nn::Conv2d(torch::nn::Conv2dOptions(b, latent_ch, 3).stride(2).padding(1)));
        d1 = register_module("d1", torch::nn::ConvTranspose2d(torch::nn::ConvTranspose2dOptions(latent_ch, b, 4).stride(2).padding(1)));
        d2 = register_module("d2", torch::nn::ConvTranspose2d(torch::nn::ConvTranspose2dOptions(b, in_ch, 4).stride(2).padding(1)));
    }

    torch::Tensor encode(torch::Tensor x) { return torch::relu(e2(torch::relu(e1(x)))); }

    torch::Tensor decode(torch::Tensor z, int out_h, int out_w) {
        auto x = torch::relu(d1(z));
        x = torch::sigmoid(d2(x));
        if (x.size(2) != out_h || x.size(3) != out_w)
            x = torch::nn::functional::interpolate(x, torch::nn::functional::InterpolateFuncOptions().size(std::vector<int64_t>{out_h, out_w}).mode(torch::kBilinear).align_corners(false));
        return x;
    }

    torch::Tensor forward(torch::Tensor x) {
        int h = static_cast<int>(x.size(2));
        int w = static_cast<int>(x.size(3));
        return decode(encode(x), h, w);
    }
};
TORCH_MODULE(UnsuperClsNet);

void save_module(UnsuperClsNet& model, const std::string& path) {
    model->to(torch::kCPU);
    torch::serialize::OutputArchive archive;
    model->save(archive);
    { std::ofstream out(utf8_to_path(path), std::ios::binary); if (!out) throw std::runtime_error("無法寫入模型檔：" + path); archive.save_to(out); }
}

void load_module(UnsuperClsNet& model, const std::string& path, const torch::Device& device) {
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

torch::Tensor sample_to_input(const Sample& s, int dw, int dh) {
    std::vector<uint8_t> resized;
    resize_nn(s.image, s.width, s.height, s.channels, resized, dw, dh);
    auto t = torch::from_blob(resized.data(), {dh, dw, s.channels}, torch::kUInt8).clone();
    return t.permute({2, 0, 1}).to(torch::kFloat32).div(255.0);
}

void apply_aug(Sample& s, const TrainConfig& cfg, std::mt19937& rng) {
    std::uniform_int_distribution<int> coin(0, 1);
    if (cfg.flip_h && coin(rng)) {
        for (int y = 0; y < s.height; ++y)
            for (int x = 0; x < s.width / 2; ++x)
                for (int c = 0; c < s.channels; ++c)
                    std::swap(s.image[(y * s.width + x) * s.channels + c], s.image[(y * s.width + (s.width - 1 - x)) * s.channels + c]);
    }
    if (cfg.flip_v && coin(rng)) {
        for (int y = 0; y < s.height / 2; ++y)
            for (int x = 0; x < s.width; ++x)
                for (int c = 0; c < s.channels; ++c)
                    std::swap(s.image[(y * s.width + x) * s.channels + c], s.image[((s.height - 1 - y) * s.width + x) * s.channels + c]);
    }
    std::uniform_real_distribution<float> uni(-1.f, 1.f);
    float light = 1.f + static_cast<float>(cfg.light) * 0.1f * uni(rng);
    for (int i = 0; i < s.width * s.height * s.channels; ++i)
        s.image[i] = static_cast<uint8_t>(std::clamp(s.image[i] * light, 0.f, 255.f));
}

bool load_sample(const Json& js, Sample& s, std::string& error) {
    s.width = js.get_int("width");
    s.height = js.get_int("height");
    s.channels = js.get_int("channels", 3);
    if (s.width <= 0 || s.height <= 0 || (s.channels != 1 && s.channels != 3)) {
        error = "非監督分類樣本寬高或通道數無效。";
        return false;
    }
    std::vector<uint8_t> raw;
    auto image_path = js.get_string("imagePath");
    int pixels = s.width * s.height;
    if (!read_file_bytes(image_path, raw) || static_cast<int>(raw.size()) < pixels * s.channels) {
        error = "無法讀取非監督分類樣本影像：" + image_path;
        return false;
    }
    s.image.assign(raw.begin(), raw.begin() + pixels * s.channels);
    return true;
}

TrainConfig parse_train(const Json& js) {
    TrainConfig c;
    c.architecture = js.get_string("architecture", "Simple");
    c.channel_mode = js.get_string("channelMode", "Color");
    c.resume = js.get_bool("resume", false) || js.get_string("trainMode") == "Resume";
    c.incremental = js.get_string("trainMode") == "Incremental";
    c.epochs = std::clamp(js.get_int("epochs", 10), 1, 20000);
    c.batch_size = std::clamp(js.get_int("batchSize", 4), 1, 512);
    c.input_w = std::clamp(js.get_int("inputWidth", 64), 32, 10240);
    c.input_h = std::clamp(js.get_int("inputHeight", 64), 32, 10240);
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
    const Json& p = js.get("preprocess");
    c.light = p.get_number("lighting", 0);
    c.contrast = p.get_number("contrast", 0);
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
    std::string s = ss.str();
    auto pos = s.find("\"curves\"");
    if (pos == std::string::npos) return "[]";
    auto lb = s.find('[', pos);
    auto rb = s.rfind(']');
    if (lb == std::string::npos || rb == std::string::npos || rb <= lb) return "[]";
    return s.substr(lb, rb - lb + 1);
}

void write_center(const std::string& path, const torch::Tensor& center) {
    auto cpu = center.to(torch::kCPU).contiguous();
    std::ofstream out(utf8_to_path(path));
    out << "{\"dim\":" << cpu.size(0) << ",\"values\":[";
    auto a = cpu.accessor<float, 1>();
    for (int i = 0; i < cpu.size(0); ++i) {
        if (i) out << ",";
        out << a[i];
    }
    out << "]}";
}

torch::Tensor read_center(const std::string& path, int dim, const torch::Device& device) {
    if (!fs::exists(utf8_to_path(path)))
        return torch::zeros({dim}, torch::TensorOptions().dtype(torch::kFloat32).device(device));
    std::ifstream in(utf8_to_path(path));
    std::stringstream ss; ss << in.rdbuf();
    std::string err;
    Json js = Json::parse(ss.str(), err);
    auto t = torch::zeros({dim}, torch::kFloat32);
    if (!err.empty() || !js.has("values")) return t.to(device);
    const auto& vals = js.get("values").a;
    auto a = t.accessor<float, 1>();
    for (int i = 0; i < dim && i < static_cast<int>(vals.size()); ++i)
        a[i] = static_cast<float>(vals[i].n);
    return t.to(device);
}

}  // namespace

EngineResult train_unsuper_cls(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user) {
    EngineResult result;
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) { result.code = 1; result.error = "非監督分類訓練組態 JSON 無效：" + err; return result; }
    Json smj = Json::parse(samples_json, err);
    if (!err.empty()) { result.code = 1; result.error = "非監督分類樣本 JSON 無效：" + err; return result; }
    if (patchcore::requested(cfgj)) return patchcore::train(cfgj, smj, output_dir, stop_flag, progress, user, true);
    if (efficientad::requested(cfgj)) return efficientad::train(cfgj, smj, output_dir, stop_flag, progress, user, true);
    TrainConfig cfg = parse_train(cfgj);
    if (cfg.weights_out.empty()) cfg.weights_out = path_to_utf8(utf8_to_path(output_dir) / "model.vzucls.pt");
    if (cfg.optimizer_out.empty()) cfg.optimizer_out = path_to_utf8(utf8_to_path(output_dir) / "optim.vzucls.pt");

    std::vector<Sample> samples;
    const Json& arr = smj.has("samples") ? smj.get("samples") : smj;
    if (arr.type != Json::Type::Array || arr.a.empty()) {
        result.code = 1; result.error = "非監督分類訓練樣本不可為空，且只能使用 OK 圖。"; return result;
    }
    for (const auto& item : arr.a) {
        Sample s;
        if (!load_sample(item, s, err)) { result.code = 1; result.error = err; return result; }
        if (cfg.channel_mode == "Gray" || cfg.channel_mode == "Grayscale") to_gray(s);
        samples.push_back(std::move(s));
    }

    try {
        auto t0 = std::chrono::steady_clock::now();
        auto choice = resolve_device(cfg.device_mode, cfg.device_mode != "cpu", false, cfg.cpu_threads);
        if (!choice.ok) { result.code = 1; result.error = choice.error; return result; }
        fs::create_directories(utf8_to_path(output_dir));
        int in_ch = (cfg.channel_mode == "Gray" || cfg.channel_mode == "Grayscale") ? 1 : 3;
        // 先決定本次訓練的亂數種子，並在建構模型（權重初始化）之前固定 LibTorch 亂數產生器，
        // 確保相同 Seed 的權重初始化可重現；此種子同時沿用給下方資料增強／洗牌的 std::mt19937。
        unsigned seed = cfg.seed == 0 ? 23u : static_cast<unsigned>(cfg.seed);
        apply_training_seed(static_cast<uint64_t>(seed));
        auto model = UnsuperClsNet(in_ch, cfg.architecture);
        model->to(choice.device);
        convert_floating_dtype(*model, torch::kFloat32);
        torch::optim::Adam optimizer(model->parameters(), torch::optim::AdamOptions(1e-3));
        int start_epoch = 0;
        if (cfg.incremental && !cfg.resume) {
            if (!fs::exists(utf8_to_path(cfg.weights_out))) {
                result.code = 1; result.error = "找不到非監督分類預訓練權重：" + cfg.weights_out; return result;
            }
            load_module(model, cfg.weights_out, choice.device);
        } else if (cfg.resume) {
            if (!fs::exists(utf8_to_path(cfg.weights_out)) || !fs::exists(utf8_to_path(cfg.optimizer_out))) {
                result.code = 1; result.error = "找不到非監督分類續訓檢查點。"; return result;
            }
            load_module(model, cfg.weights_out, choice.device);
            { std::ifstream in(utf8_to_path(cfg.optimizer_out), std::ios::binary); if (!in) throw std::runtime_error(std::string("無法讀取最佳化器：") + cfg.optimizer_out); torch::load(optimizer, in); }
            start_epoch = read_completed_epochs(output_dir);
        }
        model->train();
        std::mt19937 rng(seed);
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
        int finished = start_epoch;
        for (int epoch = start_epoch; epoch < target; ++epoch) {
            if (stop_flag && *stop_flag) break;
            std::shuffle(samples.begin(), samples.end(), rng);
            double epoch_loss = 0;
            int steps = 0;
            for (size_t i = 0; i < samples.size(); i += static_cast<size_t>(cfg.batch_size)) {
                std::vector<torch::Tensor> batch;
                size_t end = std::min(samples.size(), i + static_cast<size_t>(cfg.batch_size));
                for (size_t k = i; k < end; ++k) {
                    Sample aug = samples[k];
                    apply_aug(aug, cfg, rng);
                    batch.push_back(sample_to_input(aug, cfg.input_w, cfg.input_h));
                }
                auto input = torch::stack(batch).to(choice.device);
                optimizer.zero_grad();
                auto recon = model->forward(input);
                auto loss = torch::mse_loss(recon, input);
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
            curve << "{\"epoch\":" << finished << ",\"loss\":" << last_loss << ",\"pixelRecall\":0,\"pixelPrecision\":0}";
            if (progress) progress(finished, target, last_loss, 0, 0, "{}", user);
        }
        curve << "]";

        bool saved_checkpoint = (finished > start_epoch);
        auto t1 = std::chrono::steady_clock::now();
        double total_ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        if (saved_checkpoint) {
            model->eval();
            torch::NoGradGuard no_grad;
            torch::Tensor center;
            int n = 0;
            for (const auto& s : samples) {
                auto input = sample_to_input(s, cfg.input_w, cfg.input_h).unsqueeze(0).to(choice.device);
                auto feat = model->encode(input).mean({2, 3}).squeeze(0);
                center = n == 0 ? feat : center + feat;
                ++n;
            }
            if (n > 0) center = center / static_cast<double>(n);
            write_center(path_to_utf8(utf8_to_path(output_dir) / "latent-center.json"), center);

            save_module(model, cfg.weights_out);
            patchcore::refresh_stale_best(cfg.weights_out);
            efficientad::refresh_stale_best(cfg.weights_out);
            { std::ofstream out(utf8_to_path(cfg.optimizer_out), std::ios::binary); if (!out) throw std::runtime_error(std::string("無法寫入最佳化器：") + cfg.optimizer_out); torch::save(optimizer, out); }
            std::ostringstream resume;
            resume << "{\"format\":\"vzresume\",\"completedEpochs\":" << finished << ",\"targetEpochs\":" << target
                   << ",\"seed\":" << cfg.seed << ",\"device\":\"" << json_escape(device_name(choice.device))
                   << "\",\"architecture\":\"" << json_escape(cfg.architecture)
                   << "\",\"weightsFile\":\"model.vzucls.pt\",\"optimizerFile\":\"optim.vzucls.pt\",\"curves\":" << curve.str() << "}";
            { std::ofstream rf(utf8_to_path(output_dir) / "resume-meta.json"); rf << json_finite(resume.str()); }
            std::ostringstream meta;
            meta << "{\"format\":\"vzmodel\",\"architecture\":\"" << json_escape(cfg.architecture)
                 << "\",\"inputWidth\":" << cfg.input_w << ",\"inputHeight\":" << cfg.input_h
                 << ",\"weightsFile\":\"model.vzucls.pt\",\"centerFile\":\"latent-center.json\"}";
            { std::ofstream mf(utf8_to_path(output_dir) / "model-meta.json"); mf << json_finite(meta.str()); }
        }
        std::ostringstream os;
        os << "{\"ok\":true,\"stopped\":" << ((stop_flag && *stop_flag) ? "true" : "false")
           << ",\"savedCheckpoint\":" << (saved_checkpoint ? "true" : "false")
           << ",\"epochsFinished\":" << finished << ",\"targetEpochs\":" << target
           << ",\"lastLoss\":" << last_loss << ",\"totalMs\":" << total_ms
           << ",\"device\":\"" << json_escape(device_name(choice.device))
           << "\",\"fp16\":false,\"curves\":" << curve.str() << "}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("LibTorch 非監督分類訓練失敗：") + ex.what();
        return result;
    }
}

EngineResult infer_unsuper_cls(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    float* out_score,
    int out_score_len) {
    EngineResult result;
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) { result.code = 1; result.error = "非監督分類推理組態 JSON 無效：" + err; return result; }
    if (patchcore::requested(cfgj) || patchcore::is_model_file(cfgj.get_string("weights")))
        return patchcore::infer(cfgj, image, width, height, channels, out_score, out_score_len, true);
    if (efficientad::requested(cfgj) || efficientad::is_model_file(cfgj.get_string("weights")))
        return efficientad::infer(cfgj, image, width, height, channels, out_score, out_score_len, true);
    InferConfig cfg;
    cfg.weights = cfgj.get_string("weights");
    cfg.architecture = cfgj.get_string("architecture", "Simple");
    cfg.channel_mode = cfgj.get_string("channelMode", "Color");
    cfg.center_path = cfgj.get_string("centerPath");
    cfg.input_w = std::clamp(cfgj.get_int("inputWidth", 64), 32, 10240);
    cfg.input_h = std::clamp(cfgj.get_int("inputHeight", 64), 32, 10240);
    cfg.ng_threshold = cfgj.get_number("ngThreshold", 0.5);
    cfg.defect_radius = cfgj.get_number("defectRadius", 0);
    cfg.auto_radius = cfgj.get_bool("autoRadius", cfg.defect_radius <= 0);
    cfg.device_mode = cfgj.get_string("deviceMode", "auto");
    cfg.cpu_threads = cfgj.get_int("cpuThreads", 0);
    cfg.use_fp16 = cfgj.get_bool("useFp16", false);
    if (!image || width <= 0 || height <= 0) {
        result.code = 1; result.error = "非監督分類推理影像尺寸無效。"; return result;
    }
    if (out_score && out_score_len < width * height) {
        result.code = 1; result.error = "非監督分類熱圖緩衝長度不足。"; return result;
    }
    if (cfg.weights.empty() || !fs::exists(utf8_to_path(cfg.weights))) {
        result.code = 1; result.error = "找不到非監督分類模型權重：" + cfg.weights; return result;
    }
    try {
        auto t0 = std::chrono::steady_clock::now();
        auto choice = resolve_device(cfg.device_mode, cfg.device_mode != "cpu", cfg.use_fp16, cfg.cpu_threads);
        if (!choice.ok) { result.code = 1; result.error = choice.error; return result; }
        int in_ch = (cfg.channel_mode == "Gray" || cfg.channel_mode == "Grayscale") ? 1 : 3;
        auto model = UnsuperClsNet(in_ch, cfg.architecture);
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
        auto latent = model->encode(input);
        auto recon = model->decode(latent, cfg.input_h, cfg.input_w);
        auto err_map = (recon.to(torch::kFloat32) - input.to(torch::kFloat32)).abs().mean(1).squeeze(0);
        float recon_score = err_map.mean().item<float>();
        auto feat = latent.to(torch::kFloat32).mean({2, 3}).squeeze(0);
        if (cfg.center_path.empty())
            cfg.center_path = path_to_utf8(utf8_to_path(cfg.weights).parent_path() / "latent-center.json");
        auto center = read_center(cfg.center_path, static_cast<int>(feat.size(0)), feat.device());
        float dist = torch::norm(feat - center).item<float>();
        float dist_n = std::clamp(dist / (1.f + dist), 0.f, 1.f);
        float recon_n = std::clamp(recon_score * 4.f, 0.f, 1.f);
        float score = std::clamp(0.65f * recon_n + 0.35f * dist_n, 0.f, 1.f);
        bool ng = score >= static_cast<float>(cfg.ng_threshold);

        auto up = torch::nn::functional::interpolate(
            err_map.unsqueeze(0).unsqueeze(0),
            torch::nn::functional::InterpolateFuncOptions().size(std::vector<int64_t>{height, width}).mode(torch::kBilinear).align_corners(false));
        auto cpu = up.squeeze().to(torch::kCPU).contiguous();
        auto acc = cpu.accessor<float, 2>();
        float max_local = 1e-6f;
        int hot = 0;
        for (int y = 0; y < height; ++y)
            for (int x = 0; x < width; ++x)
                max_local = std::max(max_local, acc[y][x]);
        for (int y = 0; y < height; ++y) {
            for (int x = 0; x < width; ++x) {
                float v = std::clamp(acc[y][x] / std::max(0.12f, max_local), 0.f, 1.f);
                if (out_score) out_score[y * width + x] = v;
                if (v >= 0.45f) ++hot;
            }
        }
        double radius = cfg.auto_radius ? std::max(2.0, std::sqrt(static_cast<double>(std::max(1, hot)) / 3.14159265)) : cfg.defect_radius;
        auto t1 = std::chrono::steady_clock::now();
        double ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        std::ostringstream os;
        os << "{\"ok\":true,\"score\":" << score << ",\"reconScore\":" << recon_n << ",\"latentDistance\":" << dist_n
           << ",\"judgment\":\"" << (ng ? "NG" : "OK") << "\",\"ng\":" << (ng ? "true" : "false")
           << ",\"defectRadius\":" << radius << ",\"elapsedMs\":" << ms
           << ",\"device\":\"" << json_escape(device_name(choice.device))
           << "\",\"fp16\":" << ((cfg.use_fp16 && choice.use_cuda) ? "true" : "false") << "}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("LibTorch 非監督分類推理失敗：") + ex.what();
        return result;
    }
}

EngineResult run_unsuper_cls_self_test(const std::string& work_dir_or_json) {
    EngineResult result;
    try {
        std::string work_dir = work_dir_or_json;
        std::string device_mode = "auto";
        if (!work_dir_or_json.empty() && work_dir_or_json.front() == '{') {
            std::string perr;
            Json js = Json::parse(work_dir_or_json, perr);
            if (!perr.empty()) { result.code = 1; result.error = "非監督分類自我測試 JSON 無效：" + perr; return result; }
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
        for (int n = 0; n < 4; ++n) {
            std::vector<uint8_t> img(W * H * 3, 70);
            for (int i = 0; i < W * H; ++i) {
                img[i * 3] = static_cast<uint8_t>(60 + (n + i) % 18);
                img[i * 3 + 1] = 90;
                img[i * 3 + 2] = 70;
            }
            auto ip = utf8_to_path(work_dir) / ("c" + std::to_string(n) + ".rgb");
            write_raw(ip, img);
            if (n) samples << ",";
            samples << "{\"width\":32,\"height\":32,\"channels\":3,\"imagePath\":\"" << json_escape(path_to_utf8(ip)) << "\"}";
        }
        samples << "]}";
        auto weights = path_to_utf8(utf8_to_path(work_dir) / "model.vzucls.pt");
        auto optim = path_to_utf8(utf8_to_path(work_dir) / "optim.vzucls.pt");
        std::ostringstream cfg;
        cfg << "{\"architecture\":\"Simple\",\"channelMode\":\"Color\",\"epochs\":5,\"batchSize\":4,"
            << "\"inputWidth\":32,\"inputHeight\":32,\"seed\":9,\"deviceMode\":\"" << json_escape(choice.requested) << "\","
            << "\"weightsOut\":\"" << json_escape(weights) << "\",\"optimizerOut\":\"" << json_escape(optim) << "\"}";
        auto trained = train_unsuper_cls(cfg.str(), samples.str(), work_dir, nullptr, nullptr, nullptr);
        if (trained.code != 0) return trained;
        Json tj = Json::parse(trained.json, result.error);
        double last_loss = tj.get_number("lastLoss", 1e9);
        double first_loss = last_loss;
        if (tj.has("curves") && !tj.get("curves").a.empty())
            first_loss = tj.get("curves").a.front().get_number("loss", last_loss);
        if (!(last_loss <= first_loss + 1e-4)) {
            result.code = 4; result.error = "非監督分類自我測試失敗：訓練 loss 沒有下降。"; return result;
        }
        std::vector<uint8_t> probe(W * H * 3, 70);
        std::vector<float> heat(W * H, 0.f);
        std::ostringstream icfg;
        icfg << "{\"weights\":\"" << json_escape(weights) << "\",\"architecture\":\"Simple\",\"channelMode\":\"Color\","
             << "\"inputWidth\":32,\"inputHeight\":32,\"ngThreshold\":0.5,\"autoRadius\":true,\"deviceMode\":\""
             << json_escape(choice.requested) << "\"}";
        auto inferred = infer_unsuper_cls(icfg.str(), probe.data(), W, H, 3, heat.data(), static_cast<int>(heat.size()));
        if (inferred.code != 0) return inferred;
        std::ostringstream rcfg;
        rcfg << "{\"architecture\":\"Simple\",\"trainMode\":\"Resume\",\"resume\":true,\"epochs\":1,\"batchSize\":4,"
             << "\"inputWidth\":32,\"inputHeight\":32,\"deviceMode\":\"" << json_escape(choice.requested)
             << "\",\"weightsOut\":\"" << json_escape(weights) << "\",\"optimizerOut\":\"" << json_escape(optim) << "\"}";
        auto resumed = train_unsuper_cls(rcfg.str(), samples.str(), work_dir, nullptr, nullptr, nullptr);
        if (resumed.code != 0) return resumed;
        std::ostringstream cpu_icfg;
        cpu_icfg << "{\"weights\":\"" << json_escape(weights) << "\",\"architecture\":\"Simple\","
                 << "\"inputWidth\":32,\"inputHeight\":32,\"deviceMode\":\"cpu\"}";
        auto cpu_inferred = infer_unsuper_cls(cpu_icfg.str(), probe.data(), W, H, 3, heat.data(), static_cast<int>(heat.size()));
        if (cpu_inferred.code != 0) return cpu_inferred;
        std::ostringstream os;
        os << "{\"ok\":true,\"hasLibTorch\":true,\"firstLoss\":" << first_loss << ",\"lossAfterTrain\":" << last_loss
           << ",\"resumeOk\":true,\"cpuReloadOk\":true,\"train\":" << trained.json << ",\"infer\":" << inferred.json << "}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("非監督分類自我測試失敗：") + ex.what();
        return result;
    }
}

}  // namespace vz
