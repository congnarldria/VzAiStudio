#include "vz_json.h"
#include "vz_pixel_load.h"
#include "vz_patchcore.h"
#include "vz_efficientad.h"
#include "vz_seg_engine.h"
#include "vz_torch_runtime.h"
#include "vz_conv_bn_fusion.h"

#include <torch/torch.h>

#include <algorithm>
#include <cctype>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <list>
#include <mutex>
#include <random>
#include <sstream>
#include <stdexcept>
#include <string>
#include <utility>
#include <vector>

namespace vz {
namespace fs = std::filesystem;

namespace {

constexpr float kPi = 3.14159265358979323846f;

struct Sample {
    int width = 0, height = 0, channels = 3;
    std::vector<uint8_t> image;
};

struct TrainConfig {
    std::string architecture = "Simple";
    std::string channel_mode = "Color";
    bool resume = false;
    bool incremental = false;
    bool logic_defect = false;
    bool tile_train = false;
    int epochs = 10;
    int batch_size = 4;
    int input_w = 64;
    int input_h = 64;
    int precision = 1;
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
    bool logic_defect = false;
    int input_w = 64;
    int input_h = 64;
    int precision = 1;
    bool use_fp16 = false;
    std::string device_mode = "auto";
    int cpu_threads = 0;
};

std::string to_lower_ascii(std::string s) {
    for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}

bool is_draem_architecture(const std::string& arch) {
    return to_lower_ascii(arch) == "draem";
}

std::string canonical_architecture(const std::string& arch) {
    if (is_draem_architecture(arch)) return "draem";
    if (arch.empty()) return "Simple";
    return arch;
}

/// 既有快速重建卷積自編碼器。Simple／autoencoder 較淺，Complex 較深。重建誤差作為異常得分。
struct UnsuperSegNetImpl : torch::nn::Module {
    torch::nn::Conv2d e1{nullptr}, e2{nullptr}, e3{nullptr};
    torch::nn::ConvTranspose2d d1{nullptr}, d2{nullptr}, d3{nullptr};
    bool complex = false;
    int in_ch = 3;

    UnsuperSegNetImpl(int input_channels, const std::string& arch, int precision) {
        in_ch = input_channels;
        complex = arch == "Complex";
        int b = complex ? 24 : 16;
        b = std::clamp(b + std::clamp(precision, 1, 20) / 4, 8, 48);
        e1 = register_module("e1", torch::nn::Conv2d(torch::nn::Conv2dOptions(in_ch, b, 3).stride(2).padding(1)));
        e2 = register_module("e2", torch::nn::Conv2d(torch::nn::Conv2dOptions(b, b * 2, 3).stride(2).padding(1)));
        if (complex)
            e3 = register_module("e3", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 2, b * 2, 3).stride(2).padding(1)));
        int latent = b * 2;
        d1 = register_module("d1", torch::nn::ConvTranspose2d(torch::nn::ConvTranspose2dOptions(latent, b, 4).stride(2).padding(1)));
        d2 = register_module("d2", torch::nn::ConvTranspose2d(torch::nn::ConvTranspose2dOptions(b, in_ch, 4).stride(2).padding(1)));
        if (complex)
            d3 = register_module("d3", torch::nn::ConvTranspose2d(torch::nn::ConvTranspose2dOptions(b * 2, b * 2, 4).stride(2).padding(1)));
    }

    torch::Tensor encode(torch::Tensor x) {
        x = torch::relu(e1(x));
        x = torch::relu(e2(x));
        if (complex) x = torch::relu(e3(x));
        return x;
    }

    torch::Tensor decode(torch::Tensor z, int out_h, int out_w) {
        torch::Tensor x;
        if (complex) {
            x = torch::relu(d3(z));
            x = torch::relu(d1(x));
        } else {
            x = torch::relu(d1(z));
        }
        x = torch::sigmoid(d2(x));
        if (x.size(2) != out_h || x.size(3) != out_w)
            x = torch::nn::functional::interpolate(
                x, torch::nn::functional::InterpolateFuncOptions().size(std::vector<int64_t>{out_h, out_w}).mode(torch::kBilinear).align_corners(false));
        return x;
    }

    torch::Tensor forward(torch::Tensor x) {
        int h = static_cast<int>(x.size(2));
        int w = static_cast<int>(x.size(3));
        return decode(encode(x), h, w);
    }
};
TORCH_MODULE(UnsuperSegNet);

/// 輕量 DRAEM 雙子網路：
/// 1) 重建子網路（無原圖跳接，迫使異常特徵經由瓶頸修復回正常分佈）
/// 2) 判別分割子網路（接收 concat(I_in, I_rec)，以輕量 UNet 輸出正常／異常 2 通道 logits）
struct DraemSegNetImpl : torch::nn::Module {
    // 重建子網路
    torch::nn::Conv2d re1{nullptr}, re2{nullptr}, re3{nullptr}, rb{nullptr};
    torch::nn::Conv2d rd1{nullptr}, rd2{nullptr}, rd3{nullptr}, rout{nullptr};
    torch::nn::BatchNorm2d re1_bn{nullptr}, re2_bn{nullptr}, re3_bn{nullptr}, rb_bn{nullptr};
    torch::nn::BatchNorm2d rd1_bn{nullptr}, rd2_bn{nullptr}, rd3_bn{nullptr};

    // 判別分割子網路
    torch::nn::Conv2d se1{nullptr}, se2{nullptr}, se3{nullptr}, sb{nullptr};
    torch::nn::Conv2d sd1{nullptr}, sd2{nullptr}, sd3{nullptr}, sout{nullptr};
    torch::nn::BatchNorm2d se1_bn{nullptr}, se2_bn{nullptr}, se3_bn{nullptr}, sb_bn{nullptr};
    torch::nn::BatchNorm2d sd1_bn{nullptr}, sd2_bn{nullptr}, sd3_bn{nullptr};

    int in_ch = 3;

    DraemSegNetImpl(int input_channels, int precision) {
        in_ch = input_channels;
        int b = std::clamp(16 + (std::clamp(precision, 1, 20) / 5) * 4, 16, 32);

        // 重建編碼器（H -> H/2 -> H/4 -> H/8）
        re1 = register_module("re1", torch::nn::Conv2d(torch::nn::Conv2dOptions(in_ch, b, 3).stride(2).padding(1).bias(false)));
        re1_bn = register_module("re1_bn", torch::nn::BatchNorm2d(torch::nn::BatchNorm2dOptions(b).momentum(0.2)));
        re2 = register_module("re2", torch::nn::Conv2d(torch::nn::Conv2dOptions(b, b * 2, 3).stride(2).padding(1).bias(false)));
        re2_bn = register_module("re2_bn", torch::nn::BatchNorm2d(torch::nn::BatchNorm2dOptions(b * 2).momentum(0.2)));
        re3 = register_module("re3", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 2, b * 4, 3).stride(2).padding(1).bias(false)));
        re3_bn = register_module("re3_bn", torch::nn::BatchNorm2d(torch::nn::BatchNorm2dOptions(b * 4).momentum(0.2)));
        rb = register_module("rb", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 4, b * 4, 3).stride(1).padding(1).bias(false)));
        rb_bn = register_module("rb_bn", torch::nn::BatchNorm2d(torch::nn::BatchNorm2dOptions(b * 4).momentum(0.2)));

        // 重建解碼器（H/8 -> H/4 -> H/2 -> H）
        rd1 = register_module("rd1", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 4, b * 2, 3).stride(1).padding(1).bias(false)));
        rd1_bn = register_module("rd1_bn", torch::nn::BatchNorm2d(torch::nn::BatchNorm2dOptions(b * 2).momentum(0.2)));
        rd2 = register_module("rd2", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 2, b, 3).stride(1).padding(1).bias(false)));
        rd2_bn = register_module("rd2_bn", torch::nn::BatchNorm2d(torch::nn::BatchNorm2dOptions(b).momentum(0.2)));
        rd3 = register_module("rd3", torch::nn::Conv2d(torch::nn::Conv2dOptions(b, b, 3).stride(1).padding(1).bias(false)));
        rd3_bn = register_module("rd3_bn", torch::nn::BatchNorm2d(torch::nn::BatchNorm2dOptions(b).momentum(0.2)));
        rout = register_module("rout", torch::nn::Conv2d(torch::nn::Conv2dOptions(b, in_ch, 3).stride(1).padding(1)));

        // 判別分割子網路（輸入 concat(I_in, I_rec) = 2 * in_ch）
        se1 = register_module("se1", torch::nn::Conv2d(torch::nn::Conv2dOptions(in_ch * 2, b, 3).stride(1).padding(1).bias(false)));
        se1_bn = register_module("se1_bn", torch::nn::BatchNorm2d(torch::nn::BatchNorm2dOptions(b).momentum(0.2)));
        se2 = register_module("se2", torch::nn::Conv2d(torch::nn::Conv2dOptions(b, b * 2, 3).stride(2).padding(1).bias(false)));
        se2_bn = register_module("se2_bn", torch::nn::BatchNorm2d(torch::nn::BatchNorm2dOptions(b * 2).momentum(0.2)));
        se3 = register_module("se3", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 2, b * 4, 3).stride(2).padding(1).bias(false)));
        se3_bn = register_module("se3_bn", torch::nn::BatchNorm2d(torch::nn::BatchNorm2dOptions(b * 4).momentum(0.2)));
        sb = register_module("sb", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 4, b * 4, 3).stride(2).padding(1).bias(false)));
        sb_bn = register_module("sb_bn", torch::nn::BatchNorm2d(torch::nn::BatchNorm2dOptions(b * 4).momentum(0.2)));

        sd1 = register_module("sd1", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 8, b * 2, 3).stride(1).padding(1).bias(false)));
        sd1_bn = register_module("sd1_bn", torch::nn::BatchNorm2d(torch::nn::BatchNorm2dOptions(b * 2).momentum(0.2)));
        sd2 = register_module("sd2", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 4, b, 3).stride(1).padding(1).bias(false)));
        sd2_bn = register_module("sd2_bn", torch::nn::BatchNorm2d(torch::nn::BatchNorm2dOptions(b).momentum(0.2)));
        sd3 = register_module("sd3", torch::nn::Conv2d(torch::nn::Conv2dOptions(b * 2, b, 3).stride(1).padding(1).bias(false)));
        sd3_bn = register_module("sd3_bn", torch::nn::BatchNorm2d(torch::nn::BatchNorm2dOptions(b).momentum(0.2)));
        sout = register_module("sout", torch::nn::Conv2d(torch::nn::Conv2dOptions(b, 2, 1)));
    }

    static torch::Tensor upsample_to(const torch::Tensor& x, int64_t h, int64_t w) {
        if (x.size(2) == h && x.size(3) == w) return x;
        return torch::nn::functional::interpolate(
            x, torch::nn::functional::InterpolateFuncOptions().size(std::vector<int64_t>{h, w}).mode(torch::kBilinear).align_corners(false));
    }

    // 推論期 Conv+BN 融合：14 組 Conv+BN 的融合偏置，順序固定如下列舉。
    bool bn_fused_ = false;
    torch::Tensor fb_re1_, fb_re2_, fb_re3_, fb_rb_, fb_rd1_, fb_rd2_, fb_rd3_;
    torch::Tensor fb_se1_, fb_se2_, fb_se3_, fb_sb_, fb_sd1_, fb_sd2_, fb_sd3_;

    // 未融合時走原本 conv→bn；融合後只跑含融合偏置的卷積，跳過 BatchNorm。
    torch::Tensor conv_bn(torch::Tensor x, torch::nn::Conv2d& conv, torch::nn::BatchNorm2d& bn, const torch::Tensor& fb) {
        if (bn_fused_) return vz_fusion::fused_conv2d(x, conv, fb);
        return bn(conv(x));
    }

    std::pair<torch::Tensor, torch::Tensor> forward(torch::Tensor x) {
        int64_t h = x.size(2);
        int64_t w = x.size(3);

        // 1. 重建子網路
        auto r1 = torch::relu(conv_bn(x, re1, re1_bn, fb_re1_));
        auto r2 = torch::relu(conv_bn(r1, re2, re2_bn, fb_re2_));
        auto r3 = torch::relu(conv_bn(r2, re3, re3_bn, fb_re3_));
        auto rlat = torch::relu(conv_bn(r3, rb, rb_bn, fb_rb_));

        auto u1 = torch::relu(conv_bn(upsample_to(rlat, r2.size(2), r2.size(3)), rd1, rd1_bn, fb_rd1_));
        auto u2 = torch::relu(conv_bn(upsample_to(u1, r1.size(2), r1.size(3)), rd2, rd2_bn, fb_rd2_));
        auto u3 = torch::relu(conv_bn(upsample_to(u2, h, w), rd3, rd3_bn, fb_rd3_));
        auto recon = torch::sigmoid(rout(u3));

        // 2. 判別分割子網路（concat(I_in, I_rec)）
        auto joined = torch::cat({x, recon}, 1);
        auto s1 = torch::relu(conv_bn(joined, se1, se1_bn, fb_se1_));
        auto s2 = torch::relu(conv_bn(s1, se2, se2_bn, fb_se2_));
        auto s3 = torch::relu(conv_bn(s2, se3, se3_bn, fb_se3_));
        auto slat = torch::relu(conv_bn(s3, sb, sb_bn, fb_sb_));

        auto d1 = torch::relu(conv_bn(torch::cat({upsample_to(slat, s3.size(2), s3.size(3)), s3}, 1), sd1, sd1_bn, fb_sd1_));
        auto d2 = torch::relu(conv_bn(torch::cat({upsample_to(d1, s2.size(2), s2.size(3)), s2}, 1), sd2, sd2_bn, fb_sd2_));
        auto d3 = torch::relu(conv_bn(torch::cat({upsample_to(d2, s1.size(2), s1.size(3)), s1}, 1), sd3, sd3_bn, fb_sd3_));
        auto logits = sout(d3);

        return {recon, logits};
    }

    /// 僅供推論載入後呼叫：折疊重建與判別兩個子網路的全部 Conv+BN（rout、sout 本身沒有 BN）。
    void fuse_for_inference() {
        if (bn_fused_) return;
        struct Pair { torch::nn::Conv2d* conv; torch::nn::BatchNorm2d* bn; torch::Tensor* fb; const char* name; };
        std::vector<Pair> pairs = {
            {&re1, &re1_bn, &fb_re1_, "fused_bias_re1"}, {&re2, &re2_bn, &fb_re2_, "fused_bias_re2"},
            {&re3, &re3_bn, &fb_re3_, "fused_bias_re3"}, {&rb, &rb_bn, &fb_rb_, "fused_bias_rb"},
            {&rd1, &rd1_bn, &fb_rd1_, "fused_bias_rd1"}, {&rd2, &rd2_bn, &fb_rd2_, "fused_bias_rd2"},
            {&rd3, &rd3_bn, &fb_rd3_, "fused_bias_rd3"},
            {&se1, &se1_bn, &fb_se1_, "fused_bias_se1"}, {&se2, &se2_bn, &fb_se2_, "fused_bias_se2"},
            {&se3, &se3_bn, &fb_se3_, "fused_bias_se3"}, {&sb, &sb_bn, &fb_sb_, "fused_bias_sb"},
            {&sd1, &sd1_bn, &fb_sd1_, "fused_bias_sd1"}, {&sd2, &sd2_bn, &fb_sd2_, "fused_bias_sd2"},
            {&sd3, &sd3_bn, &fb_sd3_, "fused_bias_sd3"},
        };
        // 先確認全部 14 組都具備可折疊的權重與 running stats，避免只折疊一部分就中途返回。
        for (auto& pr : pairs) {
            if (pr.conv->is_empty() || pr.bn->is_empty() || !(*pr.bn)->running_mean.defined() || !(*pr.bn)->running_var.defined())
                return;
        }
        std::vector<torch::Tensor> folded;
        for (auto& pr : pairs) {
            auto b = vz_fusion::fold_conv_bn(*pr.conv, *pr.bn);
            if (!b.defined()) return;  // 理論上不會發生（上方已預先檢查）
            folded.push_back(b);
        }
        for (size_t i = 0; i < pairs.size(); ++i)
            *pairs[i].fb = register_buffer(pairs[i].name, folded[i]);
        bn_fused_ = true;
    }
};
TORCH_MODULE(DraemSegNet);

template <typename ModuleHolder>
void save_module(ModuleHolder& model, const std::string& path) {
    model->to(torch::kCPU);
    torch::serialize::OutputArchive archive;
    model->save(archive);
    {
        std::ofstream out(utf8_to_path(path), std::ios::binary);
        if (!out) throw std::runtime_error("無法寫入模型檔：" + path);
        archive.save_to(out);
    }
}

template <typename ModuleHolder>
void load_module(ModuleHolder& model, const std::string& path, const torch::Device& device) {
    torch::serialize::InputArchive archive;
    {
        std::ifstream in(utf8_to_path(path), std::ios::binary);
        if (!in) throw std::runtime_error("無法讀取模型檔：" + path);
        archive.load_from(in, device);
    }
    model->load(archive);
    model->to(device);
}

// ---------- 推論模型 LRU 快取 ----------
constexpr size_t kUnsuperSegCacheCapacity = 4;

struct UnsuperSegCacheEntry {
    std::string path_key;
    uintmax_t file_size = 0;
    int64_t file_mtime = 0;
    std::string architecture;
    std::string channel_mode;
    int precision = 1;
    std::string device_key;
    bool use_fp16 = false;
    bool is_draem = false;
    bool conv_bn_fused = false;  // 此快取模型是否已做 Conv+BN 融合（環境變數切換時需重新載入）
    UnsuperSegNet ae_model{nullptr};
    DraemSegNet draem_model{nullptr};
};

std::mutex g_unsuper_seg_cache_mutex;
// 行程生命期常駐，避免 Windows 結束時靜態解構 CUDA 模組造成 0xC0000409。
std::list<UnsuperSegCacheEntry>& unsuper_seg_cache_storage() {
    static auto* cache = new std::list<UnsuperSegCacheEntry>();
    return *cache;
}
#define g_unsuper_seg_cache (unsuper_seg_cache_storage())

std::string normalize_cache_path(const std::string& path) {
    std::error_code ec;
    auto p = fs::weakly_canonical(utf8_to_path(path), ec);
    std::string s = ec ? path : path_to_utf8(p);
#ifdef _WIN32
    s = to_lower_ascii(s);
#endif
    return s;
}

bool stat_weights_file(const std::string& path, uintmax_t& size_out, int64_t& mtime_out) {
    std::error_code ec;
    auto p = utf8_to_path(path);
    size_out = fs::file_size(p, ec);
    if (ec) return false;
    auto ft = fs::last_write_time(p, ec);
    if (ec) return false;
    mtime_out = ft.time_since_epoch().count();
    return true;
}

void unsuper_seg_cache_erase_path_locked(const std::string& path_key) {
    for (auto it = g_unsuper_seg_cache.begin(); it != g_unsuper_seg_cache.end();) {
        if (it->path_key == path_key) it = g_unsuper_seg_cache.erase(it);
        else ++it;
    }
}

void unsuper_seg_cache_invalidate(const std::string& weights) {
    if (weights.empty()) return;
    std::string key = normalize_cache_path(weights);
    std::lock_guard<std::mutex> lock(g_unsuper_seg_cache_mutex);
    unsuper_seg_cache_erase_path_locked(key);
}

UnsuperSegCacheEntry& unsuper_seg_cache_acquire_locked(
    const InferConfig& cfg,
    const std::string& device_key,
    const torch::Device& device,
    bool use_fp16,
    bool& cache_hit) {
    cache_hit = false;
    std::string key = normalize_cache_path(cfg.weights);
    uintmax_t fsize = 0;
    int64_t fmtime = 0;
    bool has_stat = stat_weights_file(cfg.weights, fsize, fmtime);
    std::string canon_arch = canonical_architecture(cfg.architecture);
    bool draem = is_draem_architecture(canon_arch);
    std::string ch_key = (cfg.channel_mode == "Gray" || cfg.channel_mode == "Grayscale") ? "Gray" : "Color";

    if (has_stat) {
        for (auto it = g_unsuper_seg_cache.begin(); it != g_unsuper_seg_cache.end(); ++it) {
            if (it->path_key == key &&
                it->file_size == fsize &&
                it->file_mtime == fmtime &&
                it->architecture == canon_arch &&
                it->channel_mode == ch_key &&
                it->precision == cfg.precision &&
                it->device_key == device_key &&
                it->use_fp16 == use_fp16 &&
                it->is_draem == draem &&
                it->conv_bn_fused == vz_fusion::conv_bn_fusion_enabled()) {
                g_unsuper_seg_cache.splice(g_unsuper_seg_cache.begin(), g_unsuper_seg_cache, it);
                cache_hit = true;
                return g_unsuper_seg_cache.front();
            }
        }
    }

    unsuper_seg_cache_erase_path_locked(key);
    int in_ch = (ch_key == "Gray") ? 1 : 3;
    UnsuperSegCacheEntry entry;
    entry.path_key = key;
    entry.file_size = fsize;
    entry.file_mtime = fmtime;
    entry.architecture = canon_arch;
    entry.channel_mode = ch_key;
    entry.precision = cfg.precision;
    entry.device_key = device_key;
    entry.use_fp16 = use_fp16;
    entry.is_draem = draem;

    if (draem) {
        entry.draem_model = DraemSegNet(in_ch, cfg.precision);
        load_module(entry.draem_model, cfg.weights, device);
        if (use_fp16) convert_floating_dtype(*entry.draem_model, torch::kFloat16);
        else convert_floating_dtype(*entry.draem_model, torch::kFloat32);
        entry.draem_model->eval();
        // 推論專用：DRAEM 載入並 eval() 後折疊 Conv+BN；訓練／續訓不會經過此快取路徑。
        if (vz_fusion::conv_bn_fusion_enabled()) {
            torch::NoGradGuard no_grad;
            entry.draem_model->fuse_for_inference();
        }
    } else {
        entry.ae_model = UnsuperSegNet(in_ch, canon_arch, cfg.precision);
        load_module(entry.ae_model, cfg.weights, device);
        if (use_fp16) convert_floating_dtype(*entry.ae_model, torch::kFloat16);
        else convert_floating_dtype(*entry.ae_model, torch::kFloat32);
        entry.ae_model->eval();
    }
    // 記錄載入當下的融合開關狀態（自編碼器沒有 BN，但仍須與快取鍵比對一致）。
    entry.conv_bn_fused = vz_fusion::conv_bn_fusion_enabled();

    g_unsuper_seg_cache.push_front(std::move(entry));
    while (g_unsuper_seg_cache.size() > kUnsuperSegCacheCapacity)
        g_unsuper_seg_cache.pop_back();
    return g_unsuper_seg_cache.front();
}

// ---------- 影像前處理與增強 ----------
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
    if (cfg.rot90 && s.width == s.height && coin(rng)) {
        std::vector<uint8_t> dst(s.image.size(), 0);
        for (int y = 0; y < s.height; ++y)
            for (int x = 0; x < s.width; ++x)
                for (int c = 0; c < s.channels; ++c)
                    dst[(x * s.width + (s.height - 1 - y)) * s.channels + c] = s.image[(y * s.width + x) * s.channels + c];
        s.image.swap(dst);
    }
    if (cfg.light > 0 || cfg.contrast > 0 || cfg.noise > 0) {
        std::uniform_real_distribution<double> u(-1.0, 1.0);
        double dl = cfg.light * u(rng) * 32.0;
        double dc = 1.0 + cfg.contrast * u(rng) * 0.25;
        for (size_t i = 0; i < s.image.size(); ++i) {
            double v = (s.image[i] - 128.0) * dc + 128.0 + dl + cfg.noise * u(rng) * 18.0;
            s.image[i] = static_cast<uint8_t>(std::clamp(static_cast<int>(std::lround(v)), 0, 255));
        }
    }
}

// ---------- 純 C++ 2D 多尺度 Perlin 雜訊與 DRAEM 異常合成 ----------
inline float perlin_fade(float t) {
    return t * t * t * (t * (t * 6.f - 15.f) + 10.f);
}

inline float perlin_lerp(float a, float b, float t) {
    return a + t * (b - a);
}

std::vector<float> generate_perlin_octave(int h, int w, int grid_h, int grid_w, std::mt19937& rng) {
    grid_h = std::max(1, grid_h);
    grid_w = std::max(1, grid_w);
    std::uniform_real_distribution<float> angle_dist(0.f, 2.f * kPi);
    std::vector<float> gx(static_cast<size_t>((grid_h + 1) * (grid_w + 1)));
    std::vector<float> gy(static_cast<size_t>((grid_h + 1) * (grid_w + 1)));
    for (size_t i = 0; i < gx.size(); ++i) {
        float a = angle_dist(rng);
        gx[i] = std::cos(a);
        gy[i] = std::sin(a);
    }

    std::vector<float> out(static_cast<size_t>(h * w), 0.f);
    float inv_h = static_cast<float>(grid_h) / static_cast<float>(std::max(1, h));
    float inv_w = static_cast<float>(grid_w) / static_cast<float>(std::max(1, w));
    int stride = grid_w + 1;
    for (int y = 0; y < h; ++y) {
        float fy = (static_cast<float>(y) + 0.5f) * inv_h;
        int y0 = std::min(grid_h - 1, std::max(0, static_cast<int>(std::floor(fy))));
        int y1 = y0 + 1;
        float dy0 = fy - static_cast<float>(y0);
        float dy1 = dy0 - 1.f;
        float v = perlin_fade(std::clamp(dy0, 0.f, 1.f));
        for (int x = 0; x < w; ++x) {
            float fx = (static_cast<float>(x) + 0.5f) * inv_w;
            int x0 = std::min(grid_w - 1, std::max(0, static_cast<int>(std::floor(fx))));
            int x1 = x0 + 1;
            float dx0 = fx - static_cast<float>(x0);
            float dx1 = dx0 - 1.f;
            float u = perlin_fade(std::clamp(dx0, 0.f, 1.f));

            int i00 = y0 * stride + x0;
            int i10 = y0 * stride + x1;
            int i01 = y1 * stride + x0;
            int i11 = y1 * stride + x1;

            float n00 = gx[i00] * dx0 + gy[i00] * dy0;
            float n10 = gx[i10] * dx1 + gy[i10] * dy0;
            float n01 = gx[i01] * dx0 + gy[i01] * dy1;
            float n11 = gx[i11] * dx1 + gy[i11] * dy1;

            float nx0 = perlin_lerp(n00, n10, u);
            float nx1 = perlin_lerp(n01, n11, u);
            out[static_cast<size_t>(y * w + x)] = perlin_lerp(nx0, nx1, v);
        }
    }
    return out;
}

std::vector<float> generate_multiscale_perlin(int h, int w, std::mt19937& rng) {
    std::uniform_int_distribution<int> base_dist(2, 5);
    int g1 = base_dist(rng);
    int g2 = std::min(std::max(g1 * 2, 4), std::max(4, std::min(h, w) / 4));
    int g3 = std::min(std::max(g2 * 2, 8), std::max(8, std::min(h, w) / 2));

    auto p1 = generate_perlin_octave(h, w, g1, g1, rng);
    auto p2 = generate_perlin_octave(h, w, g2, g2, rng);
    auto p3 = generate_perlin_octave(h, w, g3, g3, rng);

    std::vector<float> out(static_cast<size_t>(h * w), 0.f);
    float mn = 1e9f, mx = -1e9f;
    for (size_t i = 0; i < out.size(); ++i) {
        float v = 0.55f * p1[i] + 0.30f * p2[i] + 0.15f * p3[i];
        out[i] = v;
        if (v < mn) mn = v;
        if (v > mx) mx = v;
    }
    float span = std::max(1e-5f, mx - mn);
    for (float& v : out) v = (v - mn) / span;
    return out;
}

struct DraemSynthPair {
    torch::Tensor aug;   // [C, H, W], float32 [0, 1]
    torch::Tensor mask;  // [H, W], float32 {0, 1}
};

DraemSynthPair synthesize_draem_sample(
    const torch::Tensor& clean_chw,
    const torch::Tensor& donor_chw,
    std::mt19937& rng) {
    auto clean_cpu = clean_chw.contiguous();
    auto donor_cpu = donor_chw.contiguous();
    int c = static_cast<int>(clean_cpu.size(0));
    int h = static_cast<int>(clean_cpu.size(1));
    int w = static_cast<int>(clean_cpu.size(2));
    int hw = h * w;

    std::uniform_real_distribution<float> u01(0.f, 1.f);
    // 保留 25% 乾淨正常負樣本，避免判別子網路對正常 OK 圖過度敏感
    if (u01(rng) < 0.25f) {
        return {clean_cpu.clone(), torch::zeros({h, w}, torch::kFloat32)};
    }

    const float* clean_ptr = clean_cpu.data_ptr<float>();
    const float* donor_ptr = donor_cpu.data_ptr<float>();

    // 偵測有效非純黑前景區（最大通道 > 12/255），若佔比足夠則限制只在前景區合成異常
    std::vector<uint8_t> fg(static_cast<size_t>(hw), 0);
    int fg_count = 0;
    const float fg_thr = 12.f / 255.f;
    for (int i = 0; i < hw; ++i) {
        float m = 0.f;
        for (int ch = 0; ch < c; ++ch) m = std::max(m, clean_ptr[ch * hw + i]);
        if (m > fg_thr) {
            fg[static_cast<size_t>(i)] = 1;
            ++fg_count;
        }
    }
    bool use_fg = fg_count >= std::max(16, hw * 15 / 100);
    if (!use_fg) {
        std::fill(fg.begin(), fg.end(), static_cast<uint8_t>(1));
        fg_count = hw;
    }

    auto perlin_mask_field = generate_multiscale_perlin(h, w, rng);
    std::vector<uint8_t> mask_bin(static_cast<size_t>(hw), 0);

    if (u01(rng) < 0.75f) {
        // 多尺度 Perlin 雜訊分位閾值二值化，控制異常面積比例在 3%..24% 前景區
        std::vector<float> fg_vals;
        fg_vals.reserve(static_cast<size_t>(fg_count));
        for (int i = 0; i < hw; ++i) {
            if (fg[static_cast<size_t>(i)]) fg_vals.push_back(perlin_mask_field[static_cast<size_t>(i)]);
        }
        float frac = 0.03f + u01(rng) * 0.21f;
        size_t keep = std::clamp<size_t>(static_cast<size_t>(fg_vals.size() * frac), 4, fg_vals.size() - 1);
        size_t thr_idx = fg_vals.size() - keep;
        std::nth_element(fg_vals.begin(), fg_vals.begin() + static_cast<std::ptrdiff_t>(thr_idx), fg_vals.end());
        float thr = fg_vals[thr_idx];
        for (int i = 0; i < hw; ++i) {
            if (fg[static_cast<size_t>(i)] && perlin_mask_field[static_cast<size_t>(i)] >= thr) {
                mask_bin[static_cast<size_t>(i)] = 1;
            }
        }
    } else {
        // 局部緊湊點斑／橢圓／細刮痕異常，強化對微小瑕疵的定位銳利度
        std::vector<int> fg_indices;
        fg_indices.reserve(static_cast<size_t>(fg_count));
        for (int i = 0; i < hw; ++i) if (fg[static_cast<size_t>(i)]) fg_indices.push_back(i);
        std::uniform_int_distribution<size_t> pick_idx(0, fg_indices.size() - 1);
        int center_idx = fg_indices[pick_idx(rng)];
        int cy = center_idx / w;
        int cx = center_idx % w;
        int min_dim = std::min(h, w);
        float rx = std::max(2.f, min_dim * (0.04f + u01(rng) * 0.14f));
        float ry = std::max(2.f, min_dim * (0.04f + u01(rng) * 0.14f));
        float ang = u01(rng) * kPi;
        float ca = std::cos(ang), sa = std::sin(ang);
        for (int y = 0; y < h; ++y) {
            for (int x = 0; x < w; ++x) {
                int idx = y * w + x;
                if (!fg[static_cast<size_t>(idx)]) continue;
                float dx = static_cast<float>(x - cx);
                float dy = static_cast<float>(y - cy);
                float xr = (dx * ca + dy * sa) / rx;
                float yr = (-dx * sa + dy * ca) / ry;
                float jitter = 0.75f + 0.5f * perlin_mask_field[static_cast<size_t>(idx)];
                if (xr * xr + yr * yr <= jitter) {
                    mask_bin[static_cast<size_t>(idx)] = 1;
                }
            }
        }
    }

    // 準備多樣擾動紋理與混合強度 beta in [0.25, 0.85]
    float beta = 0.25f + u01(rng) * 0.60f;
    std::uniform_int_distribution<int> mode_dist(0, 4);
    int mode = mode_dist(rng);

    auto perlin_tex = generate_multiscale_perlin(h, w, rng);
    float tint[3] = {u01(rng), u01(rng), u01(rng)};
    bool darken = u01(rng) < 0.55f;
    float dark_scale = 0.10f + u01(rng) * 0.35f;
    float bright_val = 0.68f + u01(rng) * 0.32f;
    float stripe_ang = u01(rng) * kPi;
    float stripe_ca = std::cos(stripe_ang), stripe_sa = std::sin(stripe_ang);
    float stripe_freq = 0.25f + u01(rng) * 0.90f;
    float stripe_phase = u01(rng) * 2.f * kPi;
    std::uniform_int_distribution<int> shift_x_dist(0, std::max(0, w - 1));
    std::uniform_int_distribution<int> shift_y_dist(0, std::max(0, h - 1));
    int cut_ox = shift_x_dist(rng);
    int cut_oy = shift_y_dist(rng);
    bool cut_flip = u01(rng) < 0.5f;
    float cut_gain = 0.65f + u01(rng) * 0.75f;
    float cut_bias = (u01(rng) - 0.5f) * 0.25f;

    auto aug = clean_cpu.clone();
    float* aug_ptr = aug.data_ptr<float>();
    auto mask_t = torch::zeros({h, w}, torch::kFloat32);
    float* mask_ptr = mask_t.data_ptr<float>();

    for (int y = 0; y < h; ++y) {
        for (int x = 0; x < w; ++x) {
            int idx = y * w + x;
            if (!mask_bin[static_cast<size_t>(idx)]) continue;
            mask_ptr[idx] = 1.f;
            float pval = perlin_tex[static_cast<size_t>(idx)];
            for (int ch = 0; ch < c; ++ch) {
                float orig = clean_ptr[ch * hw + idx];
                float tex = orig;
                if (mode == 0) {
                    // 隨機色偏／銹漬／污漬
                    tex = std::clamp(tint[ch % 3] * (0.55f + 0.75f * pval), 0.f, 1.f);
                } else if (mode == 1) {
                    // 暗斑／燒灼或亮點刮傷
                    if (darken) tex = orig * (dark_scale * (0.5f + 0.8f * pval));
                    else tex = std::clamp(orig + (bright_val - orig) * (0.6f + 0.4f * pval), 0.f, 1.f);
                } else if (mode == 2) {
                    // 高對比方向性條紋
                    float s = 0.5f + 0.5f * std::sin((x * stripe_ca + y * stripe_sa) * stripe_freq + stripe_phase);
                    tex = (s > 0.5f) ? std::min(1.f, tint[ch % 3] * 0.4f + 0.6f) : (tint[ch % 3] * 0.25f);
                } else if (mode == 3) {
                    // 高頻隨機雜訊
                    tex = u01(rng);
                } else {
                    // CutPaste：從同圖／同批次他處裁剪紋理並做亮度微調
                    int sx = (x + cut_ox) % w;
                    int sy = (y + cut_oy) % h;
                    if (cut_flip) sx = (w - 1) - sx;
                    float dv = donor_ptr[ch * hw + (sy * w + sx)];
                    tex = std::clamp(dv * cut_gain + cut_bias, 0.f, 1.f);
                }
                aug_ptr[ch * hw + idx] = std::clamp((1.f - beta) * orig + beta * tex, 0.f, 1.f);
            }
        }
    }

    return {aug, mask_t};
}

// ---------- JSON 解析與輔助 ----------
bool load_sample(const Json& item, Sample& out, std::string& err) {
    out.width = item.get_int("width");
    out.height = item.get_int("height");
    out.channels = item.get_int("channels", 3);
    if (out.width <= 0 || out.height <= 0 || (out.channels != 1 && out.channels != 3)) {
        err = "非監督分割訓練樣本尺寸無效。";
        return false;
    }
    if (!vz::load_u8_image(item, "imagePtr", "imageStride", "imagePath", out.width, out.height, out.channels, out.image, err)) {
        err = "找不到非監督分割訓練影像檔：" + item.get_string("imagePath");
        return false;
    }
    return true;
}

TrainConfig parse_train(const Json& j) {
    TrainConfig c;
    c.architecture = canonical_architecture(j.get_string("architecture", "Simple"));
    c.channel_mode = j.get_string("channelMode", "Color");
    c.resume = j.get_bool("resume", false) || j.get_string("trainMode") == "Resume";
    c.incremental = j.get_string("trainMode") == "Incremental";
    c.logic_defect = j.get_bool("logicDefect", false);
    c.tile_train = j.get_bool("tileTrain", false);
    c.epochs = std::clamp(j.get_int("epochs", 10), 1, 20000);
    c.batch_size = std::clamp(j.get_int("batchSize", 4), 1, 512);
    c.input_w = std::clamp(j.get_int("inputWidth", 64), 32, 10240);
    c.input_h = std::clamp(j.get_int("inputHeight", 64), 32, 10240);
    c.precision = std::clamp(j.get_int("maxPrecision", 1), 1, 20);
    c.seed = j.get_int("seed", 0);
    c.device_mode = j.get_string("deviceMode", "auto");
    c.cpu_threads = j.get_int("cpuThreads", 0);
    c.weights_out = j.get_string("weightsOut");
    c.optimizer_out = j.get_string("optimizerOut");
    if (j.has("geometry")) {
        const Json& g = j.get("geometry");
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
    }
    if (j.has("preprocess")) {
        const Json& p = j.get("preprocess");
        c.light = p.get_number("lighting");
        c.contrast = p.get_number("contrast");
        c.noise = p.get_number("noise");
        c.sharpen = p.get_number("sharpen");
        c.color_filter = p.get_number("colorFilter");
        c.light_grad = p.get_number("lightingGradient");
    }
    return c;
}

int read_completed_epochs(const std::string& output_dir) {
    std::ifstream in(utf8_to_path(output_dir) / "resume-meta.json");
    if (!in) return 0;
    std::string s((std::istreambuf_iterator<char>(in)), {});
    std::string err;
    Json j = Json::parse(s, err);
    return err.empty() ? std::max(0, j.get_int("completedEpochs", 0)) : 0;
}

std::string previous_curves_json(const std::string& output_dir) {
    std::ifstream in(utf8_to_path(output_dir) / "resume-meta.json");
    if (!in) return "[]";
    std::string s((std::istreambuf_iterator<char>(in)), {});
    auto pos = s.find("\"curves\"");
    if (pos == std::string::npos) return "[]";
    auto lb = s.find('[', pos);
    auto rb = s.rfind(']');
    if (lb == std::string::npos || rb == std::string::npos || rb <= lb) return "[]";
    return s.substr(lb, rb - lb + 1);
}

float global_structure_error(const torch::Tensor& input, const torch::Tensor& recon) {
    auto in_mean = input.mean();
    auto rec_mean = recon.mean();
    auto in_std = input.std();
    auto rec_std = recon.std();
    auto pooled_in = torch::nn::functional::avg_pool2d(input, torch::nn::functional::AvgPool2dFuncOptions(4).stride(4));
    auto pooled_re = torch::nn::functional::avg_pool2d(recon, torch::nn::functional::AvgPool2dFuncOptions(4).stride(4));
    float struct_l1 = torch::l1_loss(pooled_in, pooled_re).item<float>();
    float mean_d = std::abs(in_mean.item<float>() - rec_mean.item<float>());
    float std_d = std::abs(in_std.item<float>() - rec_std.item<float>());
    return std::clamp(struct_l1 * 2.f + mean_d + std_d, 0.f, 1.f);
}

torch::Tensor compute_draem_loss(
    const torch::Tensor& recon,
    const torch::Tensor& clean,
    const torch::Tensor& seg_logits,
    const torch::Tensor& mask_f,
    bool logic_defect) {
    // 1. 重建損失：L1 + 局部水平／垂直梯度差（保留邊緣結構）
    auto l1 = torch::l1_loss(recon, clean);
    auto dx_r = recon.slice(3, 1) - recon.slice(3, 0, recon.size(3) - 1);
    auto dx_c = clean.slice(3, 1) - clean.slice(3, 0, clean.size(3) - 1);
    auto dy_r = recon.slice(2, 1) - recon.slice(2, 0, recon.size(2) - 1);
    auto dy_c = clean.slice(2, 1) - clean.slice(2, 0, clean.size(2) - 1);
    auto l_grad = torch::l1_loss(dx_r, dx_c) + torch::l1_loss(dy_r, dy_c);
    auto l_rec = l1 + 0.5 * l_grad;
    if (logic_defect) {
        auto pooled_c = torch::nn::functional::avg_pool2d(clean, torch::nn::functional::AvgPool2dFuncOptions(4).stride(4));
        auto pooled_r = torch::nn::functional::avg_pool2d(recon, torch::nn::functional::AvgPool2dFuncOptions(4).stride(4));
        l_rec = l_rec + 0.35 * torch::l1_loss(pooled_r, pooled_c);
    }

    // 2. 判別分割損失：平衡 Focal CE (gamma=2) + Soft Dice（避免對乾淨 OK 區過度敏感）
    auto log_p = torch::log_softmax(seg_logits, 1);
    auto p = torch::exp(log_p);
    auto target_idx = mask_f.to(torch::kLong).unsqueeze(1);
    auto log_pt = log_p.gather(1, target_idx).squeeze(1);
    auto pt = p.gather(1, target_idx).squeeze(1);
    auto l_focal = (-torch::pow(1.0 - pt, 2.0) * log_pt).mean();

    auto p_fg = p.select(1, 1);
    auto inter = (p_fg * mask_f).sum();
    auto l_dice = 1.0 - (2.0 * inter + 1.0) / (p_fg.sum() + mask_f.sum() + 1.0);

    return l_rec + l_focal + 0.25 * l_dice;
}

}  // namespace

void release_unsuper_seg_infer_cache(const std::string& weights) {
    unsuper_seg_cache_invalidate(weights);
}

EngineResult train_unsuper_seg(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user) {
    EngineResult result;
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) { result.code = 1; result.error = "非監督分割訓練組態 JSON 無效：" + err; return result; }
    Json smj = Json::parse(samples_json, err);
    if (!err.empty()) { result.code = 1; result.error = "非監督分割樣本 JSON 無效：" + err; return result; }
    if (patchcore::requested(cfgj)) return patchcore::train(cfgj, smj, output_dir, stop_flag, progress, user, false);
    if (efficientad::requested(cfgj)) return efficientad::train(cfgj, smj, output_dir, stop_flag, progress, user, false);
    TrainConfig cfg = parse_train(cfgj);
    if (cfg.weights_out.empty()) cfg.weights_out = path_to_utf8(utf8_to_path(output_dir) / "model.vzuseg.pt");
    if (cfg.optimizer_out.empty()) cfg.optimizer_out = path_to_utf8(utf8_to_path(output_dir) / "optim.vzuseg.pt");

    std::vector<Sample> samples;
    const Json& arr = smj.has("samples") ? smj.get("samples") : smj;
    if (arr.type != Json::Type::Array || arr.a.empty()) {
        result.code = 1; result.error = "非監督分割訓練樣本不可為空，且只能使用 OK 圖。"; return result;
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
        bool use_draem = is_draem_architecture(cfg.architecture);
        std::string ch_meta = (in_ch == 1) ? "Gray" : "Color";

        // 先固定 LibTorch 亂數種子，確保相同 Seed 的權重初始化與增強／異常合成皆可重現。
        unsigned seed = cfg.seed == 0 ? 17u : static_cast<unsigned>(cfg.seed);
        apply_training_seed(static_cast<uint64_t>(seed));

        UnsuperSegNet ae_model{nullptr};
        DraemSegNet draem_model{nullptr};
        std::unique_ptr<torch::optim::Adam> optimizer;

        if (use_draem) {
            draem_model = DraemSegNet(in_ch, cfg.precision);
            draem_model->to(choice.device);
            convert_floating_dtype(*draem_model, torch::kFloat32);
            optimizer = std::make_unique<torch::optim::Adam>(draem_model->parameters(), torch::optim::AdamOptions(2e-3));
        } else {
            ae_model = UnsuperSegNet(in_ch, cfg.architecture, cfg.precision);
            ae_model->to(choice.device);
            convert_floating_dtype(*ae_model, torch::kFloat32);
            optimizer = std::make_unique<torch::optim::Adam>(ae_model->parameters(), torch::optim::AdamOptions(1e-3));
        }

        int start_epoch = 0;
        if (cfg.incremental && !cfg.resume) {
            if (!fs::exists(utf8_to_path(cfg.weights_out))) {
                result.code = 1; result.error = "找不到非監督分割預訓練權重：" + cfg.weights_out; return result;
            }
            if (use_draem) load_module(draem_model, cfg.weights_out, choice.device);
            else load_module(ae_model, cfg.weights_out, choice.device);
        } else if (cfg.resume) {
            if (!fs::exists(utf8_to_path(cfg.weights_out)) || !fs::exists(utf8_to_path(cfg.optimizer_out))) {
                result.code = 1; result.error = "找不到非監督分割續訓檢查點。"; return result;
            }
            if (use_draem) load_module(draem_model, cfg.weights_out, choice.device);
            else load_module(ae_model, cfg.weights_out, choice.device);
            {
                std::ifstream in(utf8_to_path(cfg.optimizer_out), std::ios::binary);
                if (!in) throw std::runtime_error(std::string("無法讀取最佳化器：") + cfg.optimizer_out);
                torch::load(*optimizer, in);
            }
            start_epoch = read_completed_epochs(output_dir);
        }

        if (use_draem) draem_model->train();
        else ae_model->train();

        std::mt19937 rng(seed + static_cast<unsigned>(start_epoch * 997));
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
                size_t end = std::min(samples.size(), i + static_cast<size_t>(cfg.batch_size));
                std::vector<torch::Tensor> clean_batch;
                clean_batch.reserve(end - i);
                for (size_t k = i; k < end; ++k) {
                    Sample aug = samples[k];
                    apply_aug(aug, cfg, rng);
                    clean_batch.push_back(sample_to_input(aug, cfg.input_w, cfg.input_h));
                }

                optimizer->zero_grad();
                torch::Tensor loss;
                if (use_draem) {
                    std::vector<torch::Tensor> aug_batch;
                    std::vector<torch::Tensor> mask_batch;
                    aug_batch.reserve(clean_batch.size());
                    mask_batch.reserve(clean_batch.size());
                    for (size_t b_idx = 0; b_idx < clean_batch.size(); ++b_idx) {
                        size_t donor_idx = (clean_batch.size() > 1) ? ((b_idx + 1) % clean_batch.size()) : b_idx;
                        auto pair = synthesize_draem_sample(clean_batch[b_idx], clean_batch[donor_idx], rng);
                        aug_batch.push_back(std::move(pair.aug));
                        mask_batch.push_back(std::move(pair.mask));
                    }
                    auto clean_t = torch::stack(clean_batch).to(choice.device);
                    auto aug_t = torch::stack(aug_batch).to(choice.device);
                    auto mask_t = torch::stack(mask_batch).to(choice.device);
                    auto out = draem_model->forward(aug_t);
                    loss = compute_draem_loss(out.first, clean_t, out.second, mask_t, cfg.logic_defect);
                    loss.backward();
                    torch::nn::utils::clip_grad_norm_(draem_model->parameters(), 5.0);
                    optimizer->step();
                } else {
                    auto input = torch::stack(clean_batch).to(choice.device);
                    auto recon = ae_model->forward(input);
                    loss = torch::mse_loss(recon, input);
                    if (cfg.logic_defect) {
                        auto pooled_in = torch::nn::functional::avg_pool2d(input, torch::nn::functional::AvgPool2dFuncOptions(4).stride(4));
                        auto pooled_re = torch::nn::functional::avg_pool2d(recon, torch::nn::functional::AvgPool2dFuncOptions(4).stride(4));
                        loss = loss + 0.35 * torch::mse_loss(pooled_re, pooled_in);
                    }
                    loss.backward();
                    optimizer->step();
                }

                double step_loss = loss.item<double>();
                if (!std::isfinite(step_loss)) {
                    throw std::runtime_error("訓練損失出現非有限數值（NaN/Inf）。");
                }
                epoch_loss += step_loss;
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
            if (use_draem) save_module(draem_model, cfg.weights_out);
            else save_module(ae_model, cfg.weights_out);
            patchcore::refresh_stale_best(cfg.weights_out);
            efficientad::refresh_stale_best(cfg.weights_out);
            unsuper_seg_cache_invalidate(cfg.weights_out);
            {
                std::ofstream out(utf8_to_path(cfg.optimizer_out), std::ios::binary);
                if (!out) throw std::runtime_error(std::string("無法寫入最佳化器：") + cfg.optimizer_out);
                torch::save(*optimizer, out);
            }
            std::ostringstream resume;
            resume << "{\"format\":\"vzresume\",\"completedEpochs\":" << finished << ",\"targetEpochs\":" << target
                   << ",\"seed\":" << cfg.seed << ",\"device\":\"" << json_escape(device_name(choice.device))
                   << "\",\"architecture\":\"" << json_escape(cfg.architecture)
                   << "\",\"weightsFile\":\"model.vzuseg.pt\",\"optimizerFile\":\"optim.vzuseg.pt\",\"curves\":" << curve.str() << "}";
            { std::ofstream rf(utf8_to_path(output_dir) / "resume-meta.json"); rf << json_finite(resume.str()); }
            std::ostringstream meta;
            meta << "{\"format\":\"vzmodel\",\"architecture\":\"" << json_escape(cfg.architecture)
                 << "\",\"channelMode\":\"" << ch_meta
                 << "\",\"logicDefect\":" << (cfg.logic_defect ? "true" : "false")
                 << ",\"inputWidth\":" << cfg.input_w << ",\"inputHeight\":" << cfg.input_h
                 << ",\"maxPrecision\":" << cfg.precision << ",\"scoreMax\":" << (cfg.logic_defect ? 2 : 1)
                 << ",\"weightsFile\":\"model.vzuseg.pt\"}";
            { std::ofstream mf(utf8_to_path(output_dir) / "model-meta.json"); mf << json_finite(meta.str()); }
        }
        std::ostringstream os;
        os << "{\"ok\":true,\"stopped\":" << ((stop_flag && *stop_flag) ? "true" : "false")
           << ",\"savedCheckpoint\":" << (saved_checkpoint ? "true" : "false")
           << ",\"architecture\":\"" << json_escape(cfg.architecture)
           << "\",\"epochsFinished\":" << finished << ",\"targetEpochs\":" << target
           << ",\"lastLoss\":" << last_loss << ",\"scoreMax\":" << (cfg.logic_defect ? 2 : 1)
           << ",\"totalMs\":" << total_ms << ",\"device\":\"" << json_escape(device_name(choice.device))
           << "\",\"fp16\":false,\"curves\":" << curve.str() << "}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("LibTorch 非監督分割訓練失敗：") + ex.what();
        return result;
    }
}

EngineResult infer_unsuper_seg(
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
    if (!err.empty()) { result.code = 1; result.error = "非監督分割推理組態 JSON 無效：" + err; return result; }
    if (patchcore::requested(cfgj) || patchcore::is_model_file(cfgj.get_string("weights")))
        return patchcore::infer(cfgj, image, width, height, channels, out_score, out_score_len, false);
    if (efficientad::requested(cfgj) || efficientad::is_model_file(cfgj.get_string("weights")))
        return efficientad::infer(cfgj, image, width, height, channels, out_score, out_score_len, false);
    InferConfig cfg;
    cfg.weights = cfgj.get_string("weights");
    cfg.architecture = canonical_architecture(cfgj.get_string("architecture", "Simple"));
    cfg.channel_mode = cfgj.get_string("channelMode", "Color");
    cfg.logic_defect = cfgj.get_bool("logicDefect", false);
    cfg.input_w = std::clamp(cfgj.get_int("inputWidth", 64), 32, 10240);
    cfg.input_h = std::clamp(cfgj.get_int("inputHeight", 64), 32, 10240);
    cfg.precision = std::clamp(cfgj.get_int("maxPrecision", 1), 1, 20);
    cfg.device_mode = cfgj.get_string("deviceMode", "auto");
    cfg.cpu_threads = cfgj.get_int("cpuThreads", 0);
    cfg.use_fp16 = cfgj.get_bool("useFp16", false);
    if (!image || !out_score || width <= 0 || height <= 0 || out_score_len < width * height) {
        result.code = 1; result.error = "非監督分割推理輸出緩衝區無效。"; return result;
    }
    if (!fs::exists(utf8_to_path(cfg.weights))) {
        result.code = 1; result.error = "找不到非監督分割權重檔：" + cfg.weights; return result;
    }

    try {
        auto t0 = std::chrono::steady_clock::now();
        auto choice = resolve_device(cfg.device_mode, cfg.device_mode != "cpu", cfg.use_fp16, cfg.cpu_threads);
        if (!choice.ok) { result.code = 1; result.error = choice.error; return result; }
        bool actual_fp16 = cfg.use_fp16 && choice.use_cuda;

        Sample s;
        s.width = width; s.height = height; s.channels = channels;
        s.image.assign(image, image + width * height * channels);
        if (cfg.channel_mode == "Gray" || cfg.channel_mode == "Grayscale") to_gray(s);

        c10::InferenceMode infer_guard;
        auto input = sample_to_input(s, cfg.input_w, cfg.input_h).unsqueeze(0).to(choice.device);
        if (actual_fp16) input = input.to(torch::kFloat16);
        else input = input.to(torch::kFloat32);

        bool model_cache_hit = false;
        torch::Tensor score_2d;
        float gscore = 0.f;
        bool use_draem = is_draem_architecture(cfg.architecture);
        {
            std::unique_lock<std::mutex> cache_lock(g_unsuper_seg_cache_mutex);
            auto& cached = unsuper_seg_cache_acquire_locked(cfg, choice.resolved, choice.device, actual_fp16, model_cache_hit);
            if (cached.is_draem) {
                auto out = cached.draem_model->forward(input);
                auto recon_f = out.first.to(torch::kFloat32);
                auto input_f = input.to(torch::kFloat32);
                auto seg_logits_f = out.second.to(torch::kFloat32);
                auto p_anom = torch::softmax(seg_logits_f, 1).select(1, 1).squeeze(0);
                auto rec_err = (recon_f - input_f).abs().mean(1).squeeze(0);
                auto rec_norm = torch::clamp(rec_err / 0.25f, 0.0f, 1.0f);
                // 融合判別子網路前景異常機率（0.80）與重建殘差（0.20），並做 3x3 平滑抑制單點邊緣雜訊
                auto raw_map = torch::clamp(0.80f * p_anom + 0.20f * rec_norm, 0.0f, 1.0f);
                score_2d = torch::nn::functional::avg_pool2d(
                    raw_map.unsqueeze(0).unsqueeze(0),
                    torch::nn::functional::AvgPool2dFuncOptions(3).stride(1).padding(1)).squeeze(0).squeeze(0);
                if (cfg.logic_defect) gscore = global_structure_error(input_f, recon_f);
            } else {
                auto recon = cached.ae_model->forward(input);
                auto recon_f = recon.to(torch::kFloat32);
                auto input_f = input.to(torch::kFloat32);
                score_2d = (recon_f - input_f).abs().mean(1).squeeze(0);
                if (cfg.logic_defect) gscore = global_structure_error(input_f, recon_f);
            }
        }

        auto up = torch::nn::functional::interpolate(
            score_2d.unsqueeze(0).unsqueeze(0),
            torch::nn::functional::InterpolateFuncOptions().size(std::vector<int64_t>{height, width}).mode(torch::kBilinear).align_corners(false));
        auto cpu = up.squeeze().to(torch::kCPU).contiguous();
        auto acc = cpu.accessor<float, 2>();

        double image_score = 0;
        if (use_draem) {
            for (int y = 0; y < height; ++y) {
                for (int x = 0; x < width; ++x) {
                    float local = std::clamp(acc[y][x], 0.f, 1.f);
                    float fused = cfg.logic_defect ? std::clamp(local + gscore, 0.f, 2.f) : local;
                    out_score[y * width + x] = fused;
                    image_score = std::max(image_score, static_cast<double>(fused));
                }
            }
        } else {
            float max_local = 1e-6f;
            for (int y = 0; y < height; ++y)
                for (int x = 0; x < width; ++x)
                    max_local = std::max(max_local, acc[y][x]);
            for (int y = 0; y < height; ++y) {
                for (int x = 0; x < width; ++x) {
                    float local = std::clamp(acc[y][x] / std::max(0.15f, max_local), 0.f, 1.f);
                    float fused = cfg.logic_defect ? std::clamp(local + gscore, 0.f, 2.f) : local;
                    out_score[y * width + x] = fused;
                    image_score = std::max(image_score, static_cast<double>(fused));
                }
            }
        }

        auto t1 = std::chrono::steady_clock::now();
        double ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        std::ostringstream os;
        os << "{\"ok\":true,\"architecture\":\"" << json_escape(cfg.architecture)
           << "\",\"device\":\"" << json_escape(device_name(choice.device))
           << "\",\"fp16\":" << (actual_fp16 ? "true" : "false")
           << ",\"modelCacheHit\":" << (model_cache_hit ? "true" : "false")
           << ",\"elapsedMs\":" << ms << ",\"imageScore\":" << image_score
           << ",\"scoreMax\":" << (cfg.logic_defect ? 2 : 1) << "}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("LibTorch 非監督分割推理失敗：") + ex.what();
        return result;
    }
}


EngineResult run_unsuper_seg_self_test(const std::string& work_dir_or_json) {
    EngineResult result;
    try {
        std::string work_dir = work_dir_or_json;
        std::string device_mode = "auto";
        if (!work_dir_or_json.empty() && work_dir_or_json.front() == '{') {
            std::string perr;
            Json js = Json::parse(work_dir_or_json, perr);
            if (!perr.empty()) { result.code = 1; result.error = "非監督分割自我測試 JSON 無效：" + perr; return result; }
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
            std::vector<uint8_t> img(W * H * 3, 90);
            for (int i = 0; i < W * H; ++i) {
                img[i * 3] = static_cast<uint8_t>(80 + (n * 3 + i) % 20);
                img[i * 3 + 1] = static_cast<uint8_t>(88 + (n + i) % 16);
                img[i * 3 + 2] = static_cast<uint8_t>(84 + (i / W) % 12);
            }
            auto ip = utf8_to_path(work_dir) / ("u" + std::to_string(n) + ".rgb");
            write_raw(ip, img);
            if (n) samples << ",";
            samples << "{\"width\":32,\"height\":32,\"channels\":3,\"imagePath\":\"" << json_escape(path_to_utf8(ip)) << "\"}";
        }
        samples << "]}";
        auto weights = path_to_utf8(utf8_to_path(work_dir) / "model.vzuseg.pt");
        auto optim = path_to_utf8(utf8_to_path(work_dir) / "optim.vzuseg.pt");
        std::ostringstream cfg;
        cfg << "{\"architecture\":\"Simple\",\"channelMode\":\"Color\",\"epochs\":5,\"batchSize\":4,"
            << "\"inputWidth\":32,\"inputHeight\":32,\"maxPrecision\":2,\"logicDefect\":true,\"seed\":7,"
            << "\"deviceMode\":\"" << json_escape(choice.requested) << "\","
            << "\"weightsOut\":\"" << json_escape(weights) << "\",\"optimizerOut\":\"" << json_escape(optim) << "\"}";
        auto trained = train_unsuper_seg(cfg.str(), samples.str(), work_dir, nullptr, nullptr, nullptr);
        if (trained.code != 0) return trained;
        Json tj = Json::parse(trained.json, result.error);
        double last_loss = tj.get_number("lastLoss", 1e9);
        double first_loss = last_loss;
        if (tj.has("curves") && !tj.get("curves").a.empty())
            first_loss = tj.get("curves").a.front().get_number("loss", last_loss);
        if (!(last_loss <= first_loss + 1e-4)) {
            result.code = 4; result.error = "非監督分割自我測試失敗：訓練 loss 沒有下降。"; return result;
        }
        std::vector<uint8_t> probe(W * H * 3, 90);
        std::vector<float> score(W * H, 0.f);
        std::ostringstream icfg;
        icfg << "{\"weights\":\"" << json_escape(weights) << "\",\"architecture\":\"Simple\",\"channelMode\":\"Color\","
             << "\"logicDefect\":true,\"inputWidth\":32,\"inputHeight\":32,\"maxPrecision\":2,\"deviceMode\":\""
             << json_escape(choice.requested) << "\"}";
        auto inferred = infer_unsuper_seg(icfg.str(), probe.data(), W, H, 3, score.data(), static_cast<int>(score.size()));
        if (inferred.code != 0) return inferred;
        float smax = *std::max_element(score.begin(), score.end());
        if (!(smax >= 0.f && smax <= 2.01f)) {
            result.code = 4; result.error = "非監督分割自我測試失敗：邏輯類缺陷得分超出 0..2。"; return result;
        }
        std::ostringstream rcfg;
        rcfg << "{\"architecture\":\"Simple\",\"trainMode\":\"Resume\",\"resume\":true,\"epochs\":1,\"batchSize\":4,"
             << "\"inputWidth\":32,\"inputHeight\":32,\"maxPrecision\":2,\"logicDefect\":true,\"deviceMode\":\""
             << json_escape(choice.requested) << "\",\"weightsOut\":\"" << json_escape(weights)
             << "\",\"optimizerOut\":\"" << json_escape(optim) << "\"}";
        auto resumed = train_unsuper_seg(rcfg.str(), samples.str(), work_dir, nullptr, nullptr, nullptr);
        if (resumed.code != 0) return resumed;
        std::vector<float> cpu_score(W * H, 0.f);
        std::ostringstream cpu_icfg;
        cpu_icfg << "{\"weights\":\"" << json_escape(weights) << "\",\"architecture\":\"Simple\",\"logicDefect\":true,"
                 << "\"inputWidth\":32,\"inputHeight\":32,\"maxPrecision\":2,\"deviceMode\":\"cpu\"}";
        auto cpu_inferred = infer_unsuper_seg(cpu_icfg.str(), probe.data(), W, H, 3, cpu_score.data(), static_cast<int>(cpu_score.size()));
        if (cpu_inferred.code != 0) return cpu_inferred;
        std::ostringstream os;
        os << "{\"ok\":true,\"hasLibTorch\":true,\"firstLoss\":" << first_loss << ",\"lossAfterTrain\":" << last_loss
           << ",\"scoreMaxObserved\":" << smax << ",\"resumeOk\":true,\"cpuReloadOk\":true,\"train\":" << trained.json
           << ",\"infer\":" << inferred.json << "}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("非監督分割自我測試失敗：") + ex.what();
        return result;
    }
}

}  // namespace vz


