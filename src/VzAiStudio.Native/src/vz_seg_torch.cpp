#include "vz_json.h"
#include "vz_seg_engine.h"
#include "vz_utf8_path.h"

#include <torch/torch.h>

#include <algorithm>
#include <cctype>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <random>
#include <sstream>
#include <string>
#include <thread>
#include <stdexcept>
#include <vector>

#ifndef VZ_LIBTORCH_HAS_CUDA
#define VZ_LIBTORCH_HAS_CUDA 0
#endif

#if VZ_LIBTORCH_HAS_CUDA
#include <torch/cuda.h>
#ifdef _WIN32
#include <windows.h>
#endif
#endif

#ifdef VZ_WITH_LIBTORCH
// 本檔只在連結 LibTorch 時編譯。純 C++ 呼叫預建函式庫，不編譯任何 .cu。
// 無顯卡／CPU 是一等公民：訓練與推理都必須能在 float32 CPU 完成。
#endif

namespace vz {
namespace fs = std::filesystem;

namespace {

constexpr int kIgnoreIndex = 255;

struct Sample {
    int width = 0;
    int height = 0;
    int channels = 3;
    std::vector<uint8_t> image;
    std::vector<uint16_t> label;
    std::vector<uint8_t> focus;
    std::vector<uint8_t> ignore;
    std::vector<uint8_t> ref_image;
    bool has_ref = false;
};

struct TrainConfig {
    std::string architecture = "SmallDefect";
    std::string train_mode = "Regular";
    std::string channel_mode = "Color";
    int epochs = 10;
    int batch_size = 2;
    int input_w = 256;
    int input_h = 256;
    int num_classes = 2;
    int precision_level = 1;
    double hard_example_rate = 0.0;
    bool stable_transform = false;
    bool prefer_cuda = true;
    std::string device_mode = "auto";
    int cpu_threads = 0;
    std::string weights_in;
    std::string weights_out;
    // 幾何增強
    bool flip_v = false, flip_h = false, rot90 = false, rot180 = false, crop_overflow = false;
    bool slight_rot = false, shift_v = false, shift_h = false, scale = false, distort = false;
    // 預處理增強
    double light = 0, contrast = 0, noise = 0, sharpen = 0, color_filter = 0, light_grad = 0;
};

struct InferConfig {
    std::string weights;
    std::string architecture = "SmallDefect";
    std::string channel_mode = "Color";
    std::string infer_mode = "FastStart";
    int num_classes = 2;
    int input_w = 256;
    int input_h = 256;
    int batch_size = 1;
    bool use_fp16 = false;
    bool stable_transform = false;
    bool prefer_cuda = true;
    std::string device_mode = "auto";
    int cpu_threads = 0;
};

struct DeviceChoice {
    bool ok = true;
    bool use_cuda = false;
    bool use_fp16 = false;
    int cpu_threads = 1;
    torch::Device device{torch::kCPU};
    std::string requested = "auto";
    std::string resolved = "cpu";
    std::string message;
    std::string error;
};

std::string normalize_device_mode(std::string mode, bool prefer_cuda) {
    for (char& c : mode)
        c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    if (mode == "cuda" || mode == "gpu")
        return "cuda";
    if (mode == "cpu")
        return "cpu";
    if (mode == "auto" || mode.empty())
        return prefer_cuda ? "auto" : "cpu";
    return prefer_cuda ? "auto" : "cpu";
}

#if VZ_LIBTORCH_HAS_CUDA && defined(_WIN32)
bool ensure_torch_cuda_loaded() {
    static bool attempted = false;
    static bool loaded = false;
    if (attempted) return loaded;
    attempted = true;
    // 無 NVIDIA 驅動的純 CPU 電腦不載入 torch_cuda.dll，避免啟動期失敗。
    HMODULE nv = LoadLibraryA("nvcuda.dll");
    if (!nv) return false;
    // MSVC 連結器若未看到直接呼叫 torch_cuda 匯出符號，不會把它寫進匯入表；
    // 主動 LoadLibrary 後 LibTorch 才會註冊 CUDA 後端並讓 torch::cuda::is_available() 回傳 true。
    HMODULE tc = LoadLibraryA("torch_cuda.dll");
    loaded = (tc != nullptr);
    return loaded;
}
#endif

bool cuda_available_safe() {
#if VZ_LIBTORCH_HAS_CUDA
    try {
#ifdef _WIN32
        if (!ensure_torch_cuda_loaded()) return false;
#endif
        return torch::cuda::is_available() && torch::cuda::device_count() > 0;
    } catch (...) {
        return false;
    }
#else
    return false;
#endif
}

int default_cpu_threads() {
    unsigned n = std::thread::hardware_concurrency();
    return n == 0 ? 1 : static_cast<int>(n);
}

void apply_cpu_threads(int threads) {
    if (threads <= 0)
        threads = default_cpu_threads();
    threads = std::max(1, std::min(threads, 256));
    at::set_num_threads(threads);
}

DeviceChoice resolve_device(const std::string& mode_in, bool prefer_cuda, bool want_fp16, int cpu_threads) {
    DeviceChoice c;
    c.requested = normalize_device_mode(mode_in, prefer_cuda);
    c.cpu_threads = cpu_threads <= 0 ? default_cpu_threads() : std::max(1, std::min(cpu_threads, 256));
    const bool cuda = cuda_available_safe();

    if (c.requested == "cpu") {
        c.ok = true;
        c.use_cuda = false;
        c.use_fp16 = false;
        c.device = torch::Device(torch::kCPU);
        c.resolved = "cpu";
        c.message = "強制使用 CPU（float32）。即使本機有顯卡，也可用此模式驗證 CPU 路徑。";
        apply_cpu_threads(c.cpu_threads);
        return c;
    }

    if (c.requested == "cuda") {
        if (!cuda) {
            c.ok = false;
            c.use_cuda = false;
            c.use_fp16 = false;
            c.resolved = "cuda";
            c.error = "無法啟用 CUDA：未偵測到可用 CUDA 顯卡。";
            c.message = c.error;
            return c;
        }
        c.ok = true;
        c.use_cuda = true;
        c.use_fp16 = want_fp16;
        c.device = torch::Device(torch::kCUDA, 0);
        c.resolved = "cuda";
        c.message = "已偵測到可用 CUDA，使用 GPU 執行。";
        return c;
    }

    if (cuda) {
        c.ok = true;
        c.use_cuda = true;
        c.use_fp16 = want_fp16;
        c.device = torch::Device(torch::kCUDA, 0);
        c.resolved = "cuda";
        c.message = "已偵測到可用 CUDA，使用 GPU 執行。";
        return c;
    }

    c.ok = true;
    c.use_cuda = false;
    c.use_fp16 = false;
    c.device = torch::Device(torch::kCPU);
    c.resolved = "cpu";
    c.message = "未偵測到可用 CUDA 顯卡，自動改用 CPU 執行";
    apply_cpu_threads(c.cpu_threads);
    return c;
}

#if VZ_LIBTORCH_HAS_CUDA && defined(_WIN32)
bool query_nvcuda_info(int index, std::string& out_name, double& out_total_mb, double& out_free_mb) {
    HMODULE mod = LoadLibraryA("nvcuda.dll");
    if (!mod) return false;
    using fn_cuInit = int(__stdcall*)(unsigned int);
    using fn_cuDeviceGet = int(__stdcall*)(int*, int);
    using fn_cuDeviceGetName = int(__stdcall*)(char*, int, int);
    using fn_cuDeviceTotalMem_v2 = int(__stdcall*)(size_t*, int);
    using fn_cuMemGetInfo_v2 = int(__stdcall*)(size_t*, size_t*);
    auto cuInit_p = reinterpret_cast<fn_cuInit>(GetProcAddress(mod, "cuInit"));
    auto cuDeviceGet_p = reinterpret_cast<fn_cuDeviceGet>(GetProcAddress(mod, "cuDeviceGet"));
    auto cuDeviceGetName_p = reinterpret_cast<fn_cuDeviceGetName>(GetProcAddress(mod, "cuDeviceGetName"));
    auto cuDeviceTotalMem_p = reinterpret_cast<fn_cuDeviceTotalMem_v2>(GetProcAddress(mod, "cuDeviceTotalMem_v2"));
    auto cuMemGetInfo_p = reinterpret_cast<fn_cuMemGetInfo_v2>(GetProcAddress(mod, "cuMemGetInfo_v2"));
    if (!cuInit_p || !cuDeviceGet_p || !cuDeviceGetName_p) return false;
    if (cuInit_p(0) != 0) return false;
    int dev = 0;
    if (cuDeviceGet_p(&dev, index) != 0) return false;
    char buf[256] = {};
    if (cuDeviceGetName_p(buf, sizeof(buf) - 1, dev) == 0 && buf[0] != '\0')
        out_name = buf;
    if (cuDeviceTotalMem_p) {
        size_t total = 0;
        if (cuDeviceTotalMem_p(&total, dev) == 0)
            out_total_mb = static_cast<double>(total) / (1024.0 * 1024.0);
    }
    if (cuMemGetInfo_p) {
        size_t free_b = 0, total_b = 0;
        if (cuMemGetInfo_p(&free_b, &total_b) == 0)
            out_free_mb = static_cast<double>(free_b) / (1024.0 * 1024.0);
    }
    return true;
}
#endif

std::string device_name(const torch::Device& d) {
    if (d.is_cuda()) {
#if VZ_LIBTORCH_HAS_CUDA && defined(_WIN32)
        try {
            std::string name;
            double total_mb = 0, free_mb = 0;
            if (query_nvcuda_info(d.index(), name, total_mb, free_mb) && !name.empty())
                return name;
        } catch (...) {
        }
#endif
        return "CUDA:" + std::to_string(d.index());
    }
    return "CPU";
}

bool read_file(const std::string& path, std::vector<uint8_t>& out) {
    std::ifstream in(utf8_to_path(path), std::ios::binary);
    if (!in)
        return false;
    in.seekg(0, std::ios::end);
    auto n = static_cast<size_t>(in.tellg());
    in.seekg(0, std::ios::beg);
    out.resize(n);
    if (n)
        in.read(reinterpret_cast<char*>(out.data()), static_cast<std::streamsize>(n));
    return static_cast<bool>(in) || n == 0;
}

bool load_sample(const Json& js, Sample& s, std::string& error) {
    s.width = js.get_int("width");
    s.height = js.get_int("height");
    s.channels = js.get_int("channels", 3);
    if (s.width <= 0 || s.height <= 0 || (s.channels != 1 && s.channels != 3)) {
        error = "樣本寬高或通道數無效。";
        return false;
    }
    const int pixels = s.width * s.height;
    std::vector<uint8_t> raw;
    auto image_path = js.get_string("imagePath");
    if (!read_file(image_path, raw) || static_cast<int>(raw.size()) < pixels * s.channels) {
        error = "無法讀取樣本影像：" + image_path;
        return false;
    }
    s.image.assign(raw.begin(), raw.begin() + pixels * s.channels);

    auto label_path = js.get_string("labelPath");
    if (!label_path.empty()) {
        if (!read_file(label_path, raw) || raw.size() < static_cast<size_t>(pixels) * 2) {
            error = "無法讀取標注遮罩：" + label_path;
            return false;
        }
        s.label.resize(pixels);
        for (int i = 0; i < pixels; ++i)
            s.label[i] = static_cast<uint16_t>(raw[i * 2] | (raw[i * 2 + 1] << 8));
    } else {
        s.label.assign(pixels, 0);
    }

    auto load_mask = [&](const std::string& key, std::vector<uint8_t>& dest) {
        dest.assign(pixels, 0);
        auto p = js.get_string(key);
        if (p.empty())
            return true;
        if (!read_file(p, raw) || static_cast<int>(raw.size()) < pixels)
            return false;
        dest.assign(raw.begin(), raw.begin() + pixels);
        return true;
    };
    if (!load_mask("focusPath", s.focus) || !load_mask("ignorePath", s.ignore)) {
        error = "無法讀取重點學習或不學習遮罩。";
        return false;
    }

    auto ref_path = js.get_string("referencePath");
    if (!ref_path.empty()) {
        if (!read_file(ref_path, raw) || static_cast<int>(raw.size()) < pixels * s.channels) {
            error = "無法讀取對比模型參考圖：" + ref_path;
            return false;
        }
        s.ref_image.assign(raw.begin(), raw.begin() + pixels * s.channels);
        s.has_ref = true;
    }
    return true;
}

TrainConfig parse_train(const Json& js) {
    TrainConfig c;
    c.architecture = js.get_string("architecture", "SmallDefect");
    c.train_mode = js.get_string("trainMode", "Regular");
    c.channel_mode = js.get_string("channelMode", "Color");
    c.epochs = std::clamp(js.get_int("epochs", 10), 1, 20000);
    c.batch_size = std::clamp(js.get_int("batchSize", 2), 1, 512);
    c.input_w = std::max(32, js.get_int("inputWidth", 256));
    c.input_h = std::max(32, js.get_int("inputHeight", 256));
    c.num_classes = std::clamp(js.get_int("numClasses", 2), 2, 255);
    c.precision_level = std::clamp(js.get_int("precisionLevel", 1), 1, 20);
    c.hard_example_rate = std::clamp(js.get_number("hardExampleRate", 0), 0.0, 1.0);
    c.stable_transform = js.get_bool("stableTransform", false);
    c.prefer_cuda = js.get_bool("preferCuda", true);
    c.device_mode = js.get_string("deviceMode", c.prefer_cuda ? "auto" : "cpu");
    c.cpu_threads = js.get_int("cpuThreads", 0);
    c.weights_in = js.get_string("weightsIn");
    c.weights_out = js.get_string("weightsOut");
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

InferConfig parse_infer(const Json& js) {
    InferConfig c;
    c.weights = js.get_string("weights");
    c.architecture = js.get_string("architecture", "SmallDefect");
    c.channel_mode = js.get_string("channelMode", "Color");
    c.infer_mode = js.get_string("inferMode", "FastStart");
    c.num_classes = std::clamp(js.get_int("numClasses", 2), 2, 255);
    c.input_w = std::max(32, js.get_int("inputWidth", 256));
    c.input_h = std::max(32, js.get_int("inputHeight", 256));
    c.batch_size = std::clamp(js.get_int("batchSize", 1), 1, 512);
    c.stable_transform = js.get_bool("stableTransform", false);
    c.prefer_cuda = js.get_bool("preferCuda", true);
    c.device_mode = js.get_string("deviceMode", c.prefer_cuda ? "auto" : "cpu");
    c.cpu_threads = js.get_int("cpuThreads", 0);
    // 誠實對應：極速推理才要求 FP16；CPU 稍後會強制關掉。未連結 TensorRT，不假裝有 TensorRT。
    c.use_fp16 = js.get_bool("useFp16", false) || c.infer_mode == "UltraFast";
    if (c.infer_mode == "FastStart")
        c.batch_size = 1;
    return c;
}

// ----- 輕量 U-Net -----
struct ConvBlockImpl : torch::nn::Module {
    torch::nn::Conv2d conv1{nullptr}, conv2{nullptr};
    torch::nn::BatchNorm2d bn1{nullptr}, bn2{nullptr};

    ConvBlockImpl(int in_ch, int out_ch) {
        conv1 = register_module("conv1", torch::nn::Conv2d(torch::nn::Conv2dOptions(in_ch, out_ch, 3).padding(1).bias(false)));
        bn1 = register_module("bn1", torch::nn::BatchNorm2d(out_ch));
        conv2 = register_module("conv2", torch::nn::Conv2d(torch::nn::Conv2dOptions(out_ch, out_ch, 3).padding(1).bias(false)));
        bn2 = register_module("bn2", torch::nn::BatchNorm2d(out_ch));
    }

    torch::Tensor forward(torch::Tensor x) {
        x = torch::relu(bn1(conv1(x)));
        x = torch::relu(bn2(conv2(x)));
        return x;
    }
};
TORCH_MODULE(ConvBlock);

struct UNetImpl : torch::nn::Module {
    ConvBlock enc1{nullptr}, enc2{nullptr}, enc3{nullptr}, bottleneck{nullptr};
    ConvBlock dec3{nullptr}, dec2{nullptr}, dec1{nullptr};
    torch::nn::Conv2d head{nullptr};
    torch::nn::MaxPool2d pool{nullptr};
    int base_ch = 16;
    int in_ch = 3;

    UNetImpl(int input_channels, int num_classes, int base) {
        in_ch = input_channels;
        base_ch = base;
        enc1 = register_module("enc1", ConvBlock(in_ch, base));
        enc2 = register_module("enc2", ConvBlock(base, base * 2));
        enc3 = register_module("enc3", ConvBlock(base * 2, base * 4));
        bottleneck = register_module("bottleneck", ConvBlock(base * 4, base * 8));
        dec3 = register_module("dec3", ConvBlock(base * 8 + base * 4, base * 4));
        dec2 = register_module("dec2", ConvBlock(base * 4 + base * 2, base * 2));
        dec1 = register_module("dec1", ConvBlock(base * 2 + base, base));
        head = register_module("head", torch::nn::Conv2d(torch::nn::Conv2dOptions(base, num_classes, 1)));
        pool = register_module("pool", torch::nn::MaxPool2d(torch::nn::MaxPool2dOptions(2)));
    }

    torch::Tensor up_cat(torch::Tensor x, torch::Tensor skip) {
        x = torch::nn::functional::interpolate(
            x,
            torch::nn::functional::InterpolateFuncOptions()
                .size(std::vector<int64_t>{skip.size(2), skip.size(3)})
                .mode(torch::kBilinear)
                .align_corners(false));
        return torch::cat({x, skip}, 1);
    }

    torch::Tensor forward(torch::Tensor x) {
        auto e1 = enc1->forward(x);
        auto e2 = enc2->forward(pool(e1));
        auto e3 = enc3->forward(pool(e2));
        auto b = bottleneck->forward(pool(e3));
        auto d3 = dec3->forward(up_cat(b, e3));
        auto d2 = dec2->forward(up_cat(d3, e2));
        auto d1 = dec1->forward(up_cat(d2, e1));
        return head(d1);
    }
};
TORCH_MODULE(UNet);

int input_channels_of(const std::string& arch, const std::string& channel_mode) {
    int base = (channel_mode == "Gray" || channel_mode == "Grayscale") ? 1 : 3;
    if (arch == "Contrast")
        return base * 2;
    return base;
}

int base_channels_of(const std::string& arch) {
    if (arch == "Comprehensive")
        return 32;
    if (arch == "Contrast")
        return 24;
    return 16;
}

UNet make_model(const std::string& arch, const std::string& channel_mode, int num_classes) {
    return UNet(input_channels_of(arch, channel_mode), num_classes, base_channels_of(arch));
}

void save_module(UNet& model, const std::string& path) {
    // 一律存成 CPU 權重，之後可在純 CPU 機器以 map_location 載入。
    model->to(torch::kCPU);
    torch::serialize::OutputArchive archive;
    model->save(archive);
    { std::ofstream out(utf8_to_path(path), std::ios::binary); if (!out) throw std::runtime_error("無法寫入模型檔：" + path); archive.save_to(out); }
}

void load_module(UNet& model, const std::string& path, const torch::Device& device) {
    torch::serialize::InputArchive archive;
    // map_location：把 GPU 訓練的權重直接映射到目標裝置（含純 CPU）。
    { std::ifstream in(utf8_to_path(path), std::ios::binary); if (!in) throw std::runtime_error("無法讀取模型檔：" + path); archive.load_from(in, device); }
    model->load(archive);
    model->to(device);
}

// 最近鄰縮放到目標尺寸
void resize_nn_u8(const std::vector<uint8_t>& src, int sw, int sh, int sc, std::vector<uint8_t>& dst, int dw, int dh) {
    dst.assign(static_cast<size_t>(dw * dh * sc), 0);
    for (int y = 0; y < dh; ++y) {
        int sy = std::min(sh - 1, y * sh / dh);
        for (int x = 0; x < dw; ++x) {
            int sx = std::min(sw - 1, x * sw / dw);
            for (int c = 0; c < sc; ++c)
                dst[(y * dw + x) * sc + c] = src[(sy * sw + sx) * sc + c];
        }
    }
}

void resize_nn_u16(const std::vector<uint16_t>& src, int sw, int sh, std::vector<uint16_t>& dst, int dw, int dh) {
    dst.assign(static_cast<size_t>(dw * dh), 0);
    for (int y = 0; y < dh; ++y) {
        int sy = std::min(sh - 1, y * sh / dh);
        for (int x = 0; x < dw; ++x) {
            int sx = std::min(sw - 1, x * sw / dw);
            dst[y * dw + x] = src[sy * sw + sx];
        }
    }
}

void resize_nn_mask(const std::vector<uint8_t>& src, int sw, int sh, std::vector<uint8_t>& dst, int dw, int dh) {
    dst.assign(static_cast<size_t>(dw * dh), 0);
    for (int y = 0; y < dh; ++y) {
        int sy = std::min(sh - 1, y * sh / dh);
        for (int x = 0; x < dw; ++x) {
            int sx = std::min(sw - 1, x * sw / dw);
            dst[y * dw + x] = src[sy * sw + sx];
        }
    }
}

void to_gray(Sample& s) {
    if (s.channels == 1)
        return;
    std::vector<uint8_t> g(static_cast<size_t>(s.width * s.height));
    for (int i = 0; i < s.width * s.height; ++i) {
        int r = s.image[i * 3], gv = s.image[i * 3 + 1], b = s.image[i * 3 + 2];
        g[i] = static_cast<uint8_t>((r * 77 + gv * 150 + b * 29) >> 8);
    }
    s.image.swap(g);
    if (s.has_ref) {
        std::vector<uint8_t> rg(static_cast<size_t>(s.width * s.height));
        for (int i = 0; i < s.width * s.height; ++i) {
            int r = s.ref_image[i * 3], gv = s.ref_image[i * 3 + 1], b = s.ref_image[i * 3 + 2];
            rg[i] = static_cast<uint8_t>((r * 77 + gv * 150 + b * 29) >> 8);
        }
        s.ref_image.swap(rg);
    }
    s.channels = 1;
}

void apply_geometry(Sample& s, const TrainConfig& cfg, std::mt19937& rng) {
    auto flip_h = [&]() {
        for (int y = 0; y < s.height; ++y) {
            for (int x = 0; x < s.width / 2; ++x) {
                int a = y * s.width + x;
                int b = y * s.width + (s.width - 1 - x);
                std::swap(s.label[a], s.label[b]);
                std::swap(s.focus[a], s.focus[b]);
                std::swap(s.ignore[a], s.ignore[b]);
                for (int c = 0; c < s.channels; ++c) {
                    std::swap(s.image[a * s.channels + c], s.image[b * s.channels + c]);
                    if (s.has_ref)
                        std::swap(s.ref_image[a * s.channels + c], s.ref_image[b * s.channels + c]);
                }
            }
        }
    };
    auto flip_v = [&]() {
        for (int y = 0; y < s.height / 2; ++y) {
            int y2 = s.height - 1 - y;
            for (int x = 0; x < s.width; ++x) {
                int a = y * s.width + x;
                int b = y2 * s.width + x;
                std::swap(s.label[a], s.label[b]);
                std::swap(s.focus[a], s.focus[b]);
                std::swap(s.ignore[a], s.ignore[b]);
                for (int c = 0; c < s.channels; ++c) {
                    std::swap(s.image[a * s.channels + c], s.image[b * s.channels + c]);
                    if (s.has_ref)
                        std::swap(s.ref_image[a * s.channels + c], s.ref_image[b * s.channels + c]);
                }
            }
        }
    };
    std::uniform_int_distribution<int> coin(0, 1);
    if (cfg.flip_h && coin(rng))
        flip_h();
    if (cfg.flip_v && coin(rng))
        flip_v();
    if (cfg.rot180 && coin(rng)) {
        flip_h();
        flip_v();
    }
    if (cfg.rot90 && coin(rng)) {
        Sample t = s;
        t.width = s.height;
        t.height = s.width;
        t.image.assign(static_cast<size_t>(t.width * t.height * t.channels), 0);
        t.label.assign(static_cast<size_t>(t.width * t.height), 0);
        t.focus.assign(static_cast<size_t>(t.width * t.height), 0);
        t.ignore.assign(static_cast<size_t>(t.width * t.height), 0);
        if (s.has_ref)
            t.ref_image.assign(static_cast<size_t>(t.width * t.height * t.channels), 0);
        int w = s.width, h = s.height, ch = s.channels;
        for (int y = 0; y < h; ++y) {
            for (int x = 0; x < w; ++x) {
                int nx = h - 1 - y;
                int ny = x;
                int src = y * w + x;
                int dst = ny * t.width + nx;
                t.label[dst] = s.label[src];
                t.focus[dst] = s.focus[src];
                t.ignore[dst] = s.ignore[src];
                for (int c = 0; c < ch; ++c) {
                    t.image[dst * ch + c] = s.image[src * ch + c];
                    if (s.has_ref)
                        t.ref_image[dst * ch + c] = s.ref_image[src * ch + c];
                }
            }
        }
        s = std::move(t);
    }
    if (cfg.shift_h || cfg.shift_v) {
        std::uniform_int_distribution<int> dxd(cfg.shift_h ? -4 : 0, cfg.shift_h ? 4 : 0);
        std::uniform_int_distribution<int> dyd(cfg.shift_v ? -4 : 0, cfg.shift_v ? 4 : 0);
        int dx = dxd(rng), dy = dyd(rng);
        Sample t = s;
        std::fill(t.image.begin(), t.image.end(), 0);
        std::fill(t.label.begin(), t.label.end(), 0);
        std::fill(t.focus.begin(), t.focus.end(), 0);
        std::fill(t.ignore.begin(), t.ignore.end(), 0);
        if (t.has_ref)
            std::fill(t.ref_image.begin(), t.ref_image.end(), 0);
        for (int y = 0; y < s.height; ++y) {
            int ny = y + dy;
            if (ny < 0 || ny >= s.height)
                continue;
            for (int x = 0; x < s.width; ++x) {
                int nx = x + dx;
                if (nx < 0 || nx >= s.width)
                    continue;
                int src = y * s.width + x;
                int dst = ny * s.width + nx;
                t.label[dst] = s.label[src];
                t.focus[dst] = s.focus[src];
                t.ignore[dst] = s.ignore[src];
                for (int c = 0; c < s.channels; ++c) {
                    t.image[dst * s.channels + c] = s.image[src * s.channels + c];
                    if (s.has_ref)
                        t.ref_image[dst * s.channels + c] = s.ref_image[src * s.channels + c];
                }
            }
        }
        s = std::move(t);
    }

    auto remap = [&](auto src_x, auto src_y) {
        Sample t = s;
        std::fill(t.image.begin(), t.image.end(), 0);
        std::fill(t.label.begin(), t.label.end(), 0);
        std::fill(t.focus.begin(), t.focus.end(), 0);
        std::fill(t.ignore.begin(), t.ignore.end(), 0);
        if (t.has_ref)
            std::fill(t.ref_image.begin(), t.ref_image.end(), 0);
        for (int y = 0; y < s.height; ++y) {
            for (int x = 0; x < s.width; ++x) {
                int sx = src_x(x, y);
                int sy = src_y(x, y);
                if (sx < 0 || sy < 0 || sx >= s.width || sy >= s.height)
                    continue;
                int src = sy * s.width + sx;
                int dst = y * s.width + x;
                t.label[dst] = s.label[src];
                t.focus[dst] = s.focus[src];
                t.ignore[dst] = s.ignore[src];
                for (int c = 0; c < s.channels; ++c) {
                    t.image[dst * s.channels + c] = s.image[src * s.channels + c];
                    if (s.has_ref)
                        t.ref_image[dst * s.channels + c] = s.ref_image[src * s.channels + c];
                }
            }
        }
        s = std::move(t);
    };

    if (cfg.crop_overflow && coin(rng)) {
        std::uniform_int_distribution<int> ox(-std::max(1, s.width / 10), std::max(1, s.width / 10));
        std::uniform_int_distribution<int> oy(-std::max(1, s.height / 10), std::max(1, s.height / 10));
        int dx = ox(rng), dy = oy(rng);
        remap([&](int x, int) { return x + dx; }, [&](int, int y) { return y + dy; });
    }
    if ((cfg.slight_rot || cfg.stable_transform) && coin(rng)) {
        std::uniform_real_distribution<float> ang(cfg.stable_transform ? -6.f : -12.f, cfg.stable_transform ? 6.f : 12.f);
        float rad = ang(rng) * 3.14159265f / 180.f;
        float cs = std::cos(rad), sn = std::sin(rad);
        float cx = (s.width - 1) * 0.5f, cy = (s.height - 1) * 0.5f;
        remap(
            [&](int x, int y) {
                float dx = x - cx, dy = y - cy;
                return static_cast<int>(std::lround(cx + dx * cs + dy * sn));
            },
            [&](int x, int y) {
                float dx = x - cx, dy = y - cy;
                return static_cast<int>(std::lround(cy - dx * sn + dy * cs));
            });
    }
    if (cfg.scale && coin(rng)) {
        std::uniform_real_distribution<float> sc(0.85f, 1.15f);
        float k = sc(rng);
        float cx = (s.width - 1) * 0.5f, cy = (s.height - 1) * 0.5f;
        remap(
            [&](int x, int) { return static_cast<int>(std::lround(cx + (x - cx) / k)); },
            [&](int, int y) { return static_cast<int>(std::lround(cy + (y - cy) / k)); });
    }
    if (cfg.distort && coin(rng)) {
        std::uniform_real_distribution<float> sh(-0.08f, 0.08f);
        float shear = sh(rng);
        remap(
            [&](int x, int y) { return static_cast<int>(std::lround(x + shear * (y - s.height * 0.5f))); },
            [&](int, int y) { return y; });
    }
}

void apply_preprocess(Sample& s, const TrainConfig& cfg, std::mt19937& rng) {
    std::uniform_real_distribution<float> uni(-1.f, 1.f);
    std::normal_distribution<float> gauss(0.f, 1.f);
    float light = 1.f + static_cast<float>(cfg.light) * 0.15f * uni(rng);
    float contrast = 1.f + static_cast<float>(cfg.contrast) * 0.15f * uni(rng);
    float noise_amp = static_cast<float>(cfg.noise) * 8.f;
    float color = 1.f + static_cast<float>(cfg.color_filter) * 0.1f * uni(rng);
    float grad = static_cast<float>(cfg.light_grad) * 0.25f * uni(rng);
    for (int y = 0; y < s.height; ++y) {
        float g = 1.f + grad * ((y / static_cast<float>(std::max(1, s.height - 1))) - 0.5f);
        for (int x = 0; x < s.width; ++x) {
            int i = y * s.width + x;
            for (int c = 0; c < s.channels; ++c) {
                float v = s.image[i * s.channels + c];
                v = (v - 127.5f) * contrast + 127.5f;
                v *= light * g;
                if (s.channels == 3)
                    v *= (c == 1 ? 1.f : color);
                if (noise_amp > 0)
                    v += gauss(rng) * noise_amp;
                s.image[i * s.channels + c] = static_cast<uint8_t>(std::clamp(v, 0.f, 255.f));
            }
        }
    }
    if (cfg.sharpen != 0 && s.width > 2 && s.height > 2) {
        std::vector<uint8_t> src = s.image;
        float k = static_cast<float>(cfg.sharpen);
        for (int y = 1; y < s.height - 1; ++y) {
            for (int x = 1; x < s.width - 1; ++x) {
                for (int c = 0; c < s.channels; ++c) {
                    int i = (y * s.width + x) * s.channels + c;
                    float mid = src[i];
                    float blur = (src[i - s.channels] + src[i + s.channels] + src[i - s.width * s.channels] +
                                  src[i + s.width * s.channels]) *
                                 0.25f;
                    float v = mid + k * (mid - blur);
                    s.image[i] = static_cast<uint8_t>(std::clamp(v, 0.f, 255.f));
                }
            }
        }
    }
}

torch::Tensor sample_to_input(const Sample& s, const std::string& arch, int dw, int dh) {
    std::vector<uint8_t> resized;
    resize_nn_u8(s.image, s.width, s.height, s.channels, resized, dw, dh);
    std::vector<uint8_t> packed = resized;
    int ch = s.channels;
    if (arch == "Contrast") {
        std::vector<uint8_t> ref = resized;
        if (s.has_ref)
            resize_nn_u8(s.ref_image, s.width, s.height, s.channels, ref, dw, dh);
        packed.insert(packed.end(), ref.begin(), ref.end());
        ch *= 2;
    }
    auto t = torch::from_blob(packed.data(), {dh, dw, ch}, torch::kUInt8).clone();
    t = t.permute({2, 0, 1}).to(torch::kFloat32).div(255.0);
    return t;
}

void fill_targets(const Sample& s, int dw, int dh, int64_t* label, float* weight, double hard_rate) {
    std::vector<uint16_t> lab;
    std::vector<uint8_t> foc, ign;
    resize_nn_u16(s.label, s.width, s.height, lab, dw, dh);
    resize_nn_mask(s.focus, s.width, s.height, foc, dw, dh);
    resize_nn_mask(s.ignore, s.width, s.height, ign, dw, dh);
    for (int i = 0; i < dw * dh; ++i) {
        if (ign[i]) {
            label[i] = kIgnoreIndex;
            weight[i] = 0.f;
        } else {
            label[i] = static_cast<int64_t>(lab[i]);
            weight[i] = foc[i] ? static_cast<float>(1.0 + hard_rate * 4.0) : 1.f;
        }
    }
}

void compute_pixel_metrics(
    const torch::Tensor& pred,
    const torch::Tensor& target,
    double& recall,
    double& precision) {
    auto p = pred.to(torch::kCPU).contiguous();
    auto t = target.to(torch::kCPU).contiguous();
    auto pa = p.accessor<int64_t, 3>();
    auto ta = t.accessor<int64_t, 3>();
    int64_t tp = 0, fp = 0, fn = 0;
    for (int n = 0; n < p.size(0); ++n) {
        for (int y = 0; y < p.size(1); ++y) {
            for (int x = 0; x < p.size(2); ++x) {
                int64_t gt = ta[n][y][x];
                if (gt == kIgnoreIndex)
                    continue;
                int64_t pr = pa[n][y][x];
                bool gtd = gt > 0;
                bool prd = pr > 0;
                if (gtd && prd && gt == pr)
                    ++tp;
                else {
                    if (prd)
                        ++fp;
                    if (gtd)
                        ++fn;
                }
            }
        }
    }
    recall = (tp + fn) == 0 ? 1.0 : static_cast<double>(tp) / static_cast<double>(tp + fn);
    precision = (tp + fp) == 0 ? 1.0 : static_cast<double>(tp) / static_cast<double>(tp + fp);
}

std::string torch_version_text() {
#ifdef TORCH_VERSION
    return TORCH_VERSION;
#else
    return "LibTorch-C++";
#endif
}

}  // namespace

EngineResult probe_device() {
    EngineResult r;
    r.code = 0;
    bool cuda = false;
    int count = 0;
    std::string name = "CPU";
    double vram_total = 0;
    double vram_free = 0;
#if VZ_LIBTORCH_HAS_CUDA
    try {
        cuda = cuda_available_safe();
        count = cuda ? static_cast<int>(torch::cuda::device_count()) : 0;
        if (count > 0) {
            name = device_name(torch::Device(torch::kCUDA, 0));
#ifdef _WIN32
            try {
                std::string drv_name;
                query_nvcuda_info(0, drv_name, vram_total, vram_free);
                if (!drv_name.empty()) name = drv_name;
            } catch (...) {
            }
#endif
        }
    } catch (const std::exception& ex) {
        cuda = false;
        count = 0;
        name = ex.what();
    }
#else
    cuda = false;
    count = 0;
    name = "CPU";
#endif
    std::string message;
    if (cuda)
        message = "已連結 LibTorch，CUDA 可用。";
    else
        message = "未偵測到可用 NVIDIA 顯卡，將自動改用 CPU（FP32）執行";
    std::ostringstream os;
    os << "{"
       << "\"hasLibTorch\":true,"
       << "\"torchVersion\":\"" << json_escape(torch_version_text()) << "\","
       << "\"cudaAvailable\":" << (cuda ? "true" : "false") << ","
       << "\"deviceCount\":" << count << ","
       << "\"deviceName\":\"" << json_escape(count > 0 ? name : "CPU") << "\","
       << "\"vramTotalMb\":" << vram_total << ","
       << "\"vramFreeMb\":" << vram_free << ","
       << "\"libtorchHasCuda\":" << (VZ_LIBTORCH_HAS_CUDA ? "true" : "false") << ","
       << "\"resolvedDevice\":\"" << (cuda ? "CUDA" : "CPU") << "\","
       << "\"message\":\"" << json_escape(message) << "\""
       << "}";
    r.json = os.str();
    return r;
}

EngineResult train_segmentation(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user) {
    EngineResult result;
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) {
        result.code = 1;
        result.error = "訓練組態 JSON 無效：" + err;
        return result;
    }
    Json smpj = Json::parse(samples_json, err);
    if (!err.empty()) {
        result.code = 1;
        result.error = "樣本清單 JSON 無效：" + err;
        return result;
    }
    TrainConfig cfg = parse_train(cfgj);
    if (cfg.architecture == "Contrast") {
        // 稍後逐樣本檢查參考圖
    }
    if (smpj.type != Json::Type::Object || !smpj.has("samples") || smpj.get("samples").type != Json::Type::Array ||
        smpj.get("samples").a.empty()) {
        result.code = 1;
        result.error = "訓練樣本清單是空的。";
        return result;
    }

    std::vector<Sample> samples;
    for (const auto& item : smpj.get("samples").a) {
        Sample s;
        if (!load_sample(item, s, err)) {
            result.code = 1;
            result.error = err;
            return result;
        }
        if (cfg.channel_mode == "Gray" || cfg.channel_mode == "Grayscale")
            to_gray(s);
        if (cfg.architecture == "Contrast" && !s.has_ref) {
            result.code = 1;
            result.error = "對比模型需要雙圖參考。目前樣本只有單圖，已拒絕訓練。";
            return result;
        }
        samples.push_back(std::move(s));
    }

    try {
        fs::create_directories(utf8_to_path(output_dir));
        auto choice = resolve_device(cfg.device_mode, cfg.prefer_cuda, false, cfg.cpu_threads);
        if (!choice.ok) {
            result.code = 1;
            result.error = choice.error;
            return result;
        }
        auto device = choice.device;
        auto model = make_model(cfg.architecture, cfg.channel_mode, cfg.num_classes);
        std::string weights_out = cfg.weights_out.empty() ? path_to_utf8(utf8_to_path(output_dir) / "model.vzseg.pt") : cfg.weights_out;
        if (cfg.train_mode == "Incremental") {
            std::string src = cfg.weights_in.empty() ? weights_out : cfg.weights_in;
            if (!fs::exists(utf8_to_path(src))) {
                result.code = 1;
                result.error = "增量訓練找不到既有權重：" + src;
                return result;
            }
            load_module(model, src, device);
        }
        model->to(device);
        model->train();
        torch::optim::Adam optimizer(model->parameters(), torch::optim::AdamOptions(1e-3));

        std::mt19937 rng{std::random_device{}()};
        std::vector<int> order(samples.size());
        for (size_t i = 0; i < order.size(); ++i)
            order[i] = static_cast<int>(i);

        auto t0 = std::chrono::steady_clock::now();
        std::vector<double> epoch_ms;
        std::ostringstream curve;
        curve << "[";
        double last_loss = 0, last_recall = 0, last_prec = 0;
        int finished = 0;

        for (int epoch = 1; epoch <= cfg.epochs; ++epoch) {
            if (stop_flag && *stop_flag) {
                break;
            }
            auto e0 = std::chrono::steady_clock::now();
            std::shuffle(order.begin(), order.end(), rng);
            // 難例採樣：提高含重點學習區樣本的出現次數
            if (cfg.hard_example_rate > 0) {
                std::vector<int> extra;
                for (int idx : order) {
                    bool hard = false;
                    for (uint8_t v : samples[idx].focus) {
                        if (v) {
                            hard = true;
                            break;
                        }
                    }
                    if (hard && std::generate_canonical<double, 10>(rng) < cfg.hard_example_rate)
                        extra.push_back(idx);
                }
                order.insert(order.end(), extra.begin(), extra.end());
            }

            double loss_sum = 0;
            int steps = 0;
            torch::Tensor last_pred, last_target;
            for (size_t begin = 0; begin < order.size(); begin += static_cast<size_t>(cfg.batch_size)) {
                if (stop_flag && *stop_flag)
                    break;
                size_t end = std::min(order.size(), begin + static_cast<size_t>(cfg.batch_size));
                int bs = static_cast<int>(end - begin);
                std::vector<torch::Tensor> xs;
                auto labels = torch::empty({bs, cfg.input_h, cfg.input_w}, torch::kInt64);
                auto weights = torch::empty({bs, cfg.input_h, cfg.input_w}, torch::kFloat32);
                auto lab_a = labels.accessor<int64_t, 3>();
                auto w_a = weights.accessor<float, 3>();
                for (int b = 0; b < bs; ++b) {
                    Sample aug = samples[order[begin + b]];
                    apply_geometry(aug, cfg, rng);
                    apply_preprocess(aug, cfg, rng);
                    xs.push_back(sample_to_input(aug, cfg.architecture, cfg.input_w, cfg.input_h));
                    std::vector<int64_t> lab(static_cast<size_t>(cfg.input_w * cfg.input_h));
                    std::vector<float> ww(static_cast<size_t>(cfg.input_w * cfg.input_h));
                    fill_targets(aug, cfg.input_w, cfg.input_h, lab.data(), ww.data(), cfg.hard_example_rate);
                    for (int y = 0; y < cfg.input_h; ++y) {
                        for (int x = 0; x < cfg.input_w; ++x) {
                            int i = y * cfg.input_w + x;
                            lab_a[b][y][x] = lab[i];
                            w_a[b][y][x] = ww[i];
                        }
                    }
                }
                auto input = torch::stack(xs).to(device);
                auto target = labels.to(device);
                auto wmap = weights.to(device);
                optimizer.zero_grad();
                auto logits = model->forward(input);
                auto logp = torch::nn::functional::log_softmax(logits, 1);
                auto safe_target = target.clone();
                safe_target = torch::where(safe_target == kIgnoreIndex, torch::zeros_like(safe_target), safe_target);
                auto nll = torch::nn::functional::nll_loss(
                    logp,
                    safe_target,
                    torch::nn::functional::NLLLossFuncOptions().reduction(torch::kNone));
                auto valid = (target != kIgnoreIndex).to(torch::kFloat32);
                auto loss_map = nll * wmap * valid;
                auto denom = (wmap * valid).sum().clamp_min(1.0);
                auto loss = loss_map.sum() / denom;
                loss.backward();
                optimizer.step();
                loss_sum += loss.item<double>();
                ++steps;
                last_pred = logits.argmax(1);
                last_target = target;
            }

            last_loss = steps == 0 ? 0 : loss_sum / steps;
            if (last_pred.defined())
                compute_pixel_metrics(last_pred, last_target, last_recall, last_prec);
            auto e1 = std::chrono::steady_clock::now();
            double ms = std::chrono::duration<double, std::milli>(e1 - e0).count();
            epoch_ms.push_back(ms);
            finished = epoch;
            if (epoch > 1)
                curve << ",";
            curve << "{\"epoch\":" << epoch << ",\"loss\":" << last_loss << ",\"pixelRecall\":" << last_recall
                  << ",\"pixelPrecision\":" << last_prec << ",\"elapsedMs\":" << ms << "}";
            if (progress) {
                std::ostringstream pj;
                pj << "{\"epoch\":" << epoch << ",\"loss\":" << last_loss << ",\"pixelRecall\":" << last_recall
                   << ",\"pixelPrecision\":" << last_prec << "}";
                auto s = pj.str();
                progress(epoch, cfg.epochs, last_loss, last_recall, last_prec, s.c_str(), user);
            }
        }
        curve << "]";

        save_module(model, weights_out);
        auto t1 = std::chrono::steady_clock::now();
        double total_ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        double avg_ep = 0, max_ep = 0;
        for (double v : epoch_ms) {
            avg_ep += v;
            max_ep = std::max(max_ep, v);
        }
        if (!epoch_ms.empty())
            avg_ep /= static_cast<double>(epoch_ms.size());

        std::ostringstream meta;
        meta << "{"
             << "\"format\":\"vzmodel\","
             << "\"formatVersion\":1,"
             << "\"architecture\":\"" << json_escape(cfg.architecture) << "\","
             << "\"channelMode\":\"" << json_escape(cfg.channel_mode) << "\","
             << "\"numClasses\":" << cfg.num_classes << ","
             << "\"inputWidth\":" << cfg.input_w << ","
             << "\"inputHeight\":" << cfg.input_h << ","
             << "\"torchVersion\":\"" << json_escape(torch_version_text()) << "\","
             << "\"device\":\"" << json_escape(device_name(device)) << "\","
             << "\"deviceMode\":\"" << json_escape(choice.requested) << "\","
             << "\"resolvedDevice\":\"" << json_escape(choice.resolved) << "\","
             << "\"weightsFile\":\"model.vzseg.pt\""
             << "}";
        {
            std::ofstream mf(utf8_to_path(output_dir) / "model-meta.json", std::ios::binary);
            mf << meta.str();
        }

        std::ostringstream os;
        os << "{"
           << "\"ok\":true,"
           << "\"stopped\":" << ((stop_flag && *stop_flag) ? "true" : "false") << ","
           << "\"epochsFinished\":" << finished << ","
           << "\"lastLoss\":" << last_loss << ","
           << "\"lastPixelRecall\":" << last_recall << ","
           << "\"lastPixelPrecision\":" << last_prec << ","
           << "\"totalMs\":" << total_ms << ","
           << "\"epochAvgMs\":" << avg_ep << ","
           << "\"epochMaxMs\":" << max_ep << ","
           << "\"device\":\"" << json_escape(device_name(device)) << "\","
           << "\"deviceMode\":\"" << json_escape(choice.requested) << "\","
           << "\"resolvedDevice\":\"" << json_escape(choice.resolved) << "\","
           << "\"deviceMessage\":\"" << json_escape(choice.message) << "\","
           << "\"fp16\":false,"
           << "\"weights\":\"" << json_escape(weights_out) << "\","
           << "\"curves\":" << curve.str()
           << "}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("LibTorch 訓練失敗：") + ex.what();
        return result;
    }
}

EngineResult infer_segmentation(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    float* out_prob,
    int out_prob_len) {
    EngineResult result;
    std::string err;
    Json cfgj = Json::parse(config_json, err);
    if (!err.empty()) {
        result.code = 1;
        result.error = "推理組態 JSON 無效：" + err;
        return result;
    }
    InferConfig cfg = parse_infer(cfgj);
    if (width <= 0 || height <= 0 || (channels != 1 && channels != 3) || !image) {
        result.code = 1;
        result.error = "推理影像尺寸或通道無效。";
        return result;
    }
    int need = cfg.num_classes * width * height;
    if (!out_prob || out_prob_len < need) {
        result.code = 1;
        result.error = "機率圖輸出緩衝不足。";
        return result;
    }
    if (cfg.weights.empty() || !fs::exists(utf8_to_path(cfg.weights))) {
        result.code = 1;
        result.error = "找不到模型權重：" + cfg.weights;
        return result;
    }
    if (cfg.architecture == "Contrast") {
        auto ref = cfgj.get_string("referencePath");
        if (ref.empty()) {
            result.code = 1;
            result.error = "對比模型推理需要雙圖參考。目前只有單圖，已拒絕推理。";
            return result;
        }
    }

    try {
        auto t0 = std::chrono::steady_clock::now();
        auto choice = resolve_device(cfg.device_mode, cfg.prefer_cuda, cfg.use_fp16, cfg.cpu_threads);
        if (!choice.ok) {
            result.code = 1;
            result.error = choice.error;
            return result;
        }
        auto device = choice.device;
        cfg.use_fp16 = choice.use_fp16;
        auto model = make_model(cfg.architecture, cfg.channel_mode, cfg.num_classes);
        load_module(model, cfg.weights, device);
        model->to(device);
        model->eval();

        Sample s;
        s.width = width;
        s.height = height;
        s.channels = channels;
        s.image.assign(image, image + width * height * channels);
        if (cfg.channel_mode == "Gray" || cfg.channel_mode == "Grayscale")
            to_gray(s);
        if (cfg.architecture == "Contrast") {
            auto ref_path = cfgj.get_string("referencePath");
            std::vector<uint8_t> raw;
            if (!read_file(ref_path, raw) || static_cast<int>(raw.size()) < width * height * channels) {
                result.code = 1;
                result.error = "無法讀取對比模型參考圖。";
                return result;
            }
            s.ref_image.assign(raw.begin(), raw.begin() + width * height * channels);
            s.has_ref = true;
        }

        torch::NoGradGuard no_grad;
        auto input = sample_to_input(s, cfg.architecture, cfg.input_w, cfg.input_h).unsqueeze(0).to(device);
        if (cfg.stable_transform) {
            // 穩定變換：水平翻轉後再推理，與原結果平均，提升輕微變換適應性。
        }
        torch::Tensor logits;
        if (cfg.use_fp16 && choice.use_cuda && device.is_cuda()) {
            for (auto& p : model->parameters()) p.set_data(p.to(torch::kFloat16));
            for (auto& b : model->buffers()) {
                if (b.is_floating_point()) b.set_data(b.to(torch::kFloat16));
            }
            logits = model->forward(input.to(torch::kFloat16)).to(torch::kFloat32);
        } else {
            // CPU 一律 float32，停用僅限 CUDA 的半精度。
            for (auto& p : model->parameters()) p.set_data(p.to(torch::kFloat32));
            for (auto& b : model->buffers()) {
                if (b.is_floating_point()) b.set_data(b.to(torch::kFloat32));
            }
            logits = model->forward(input.to(torch::kFloat32));
        }
        if (cfg.stable_transform) {
            auto flipped = torch::flip(input, {3});
            torch::Tensor logits_f;
            if (cfg.use_fp16 && choice.use_cuda && device.is_cuda())
                logits_f = model->forward(flipped.to(torch::kFloat16)).to(torch::kFloat32);
            else
                logits_f = model->forward(flipped.to(torch::kFloat32));
            logits_f = torch::flip(logits_f, {3});
            logits = (logits + logits_f) * 0.5;
        }
        auto prob = torch::softmax(logits, 1);
        prob = torch::nn::functional::interpolate(
            prob,
            torch::nn::functional::InterpolateFuncOptions()
                .size(std::vector<int64_t>{height, width})
                .mode(torch::kBilinear)
                .align_corners(false));
        prob = prob.to(torch::kCPU).contiguous();
        auto acc = prob.accessor<float, 4>();
        for (int c = 0; c < cfg.num_classes; ++c) {
            for (int y = 0; y < height; ++y) {
                for (int x = 0; x < width; ++x)
                    out_prob[(c * height + y) * width + x] = acc[0][c][y][x];
            }
        }
#if VZ_LIBTORCH_HAS_CUDA
        if (device.is_cuda()) {
            try {
                // 確保非同步 CUDA 工作完成後再回報耗時。
                torch::cuda::synchronize(device.index());
            } catch (...) {
            }
        }
#endif
        auto t1 = std::chrono::steady_clock::now();
        double ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        std::ostringstream os;
        os << "{"
           << "\"ok\":true,"
           << "\"numClasses\":" << cfg.num_classes << ","
           << "\"width\":" << width << ","
           << "\"height\":" << height << ","
           << "\"elapsedMs\":" << ms << ","
           << "\"device\":\"" << json_escape(device_name(device)) << "\","
           << "\"fp16\":" << ((cfg.use_fp16 && choice.use_cuda && device.is_cuda()) ? "true" : "false") << ","
           << "\"tensorRt\":false,"
           << "\"deviceMode\":\"" << json_escape(choice.requested) << "\","
           << "\"resolvedDevice\":\"" << json_escape(choice.resolved) << "\","
           << "\"deviceMessage\":\"" << json_escape(choice.message) << "\","
           << "\"inferMode\":\"" << json_escape(cfg.infer_mode) << "\","
           << "\"note\":\"未連結 TensorRT。快速啟動／極速推理僅以批次、FP16 與穩定變換對應。CPU 一律 float32。\""
           << "}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("LibTorch 推理失敗：") + ex.what();
        return result;
    }
}

EngineResult run_self_test(const std::string& work_dir_or_json) {
    EngineResult result;
    try {
        std::string work_dir = work_dir_or_json;
        std::string device_mode = "auto";
        if (!work_dir_or_json.empty() && work_dir_or_json.front() == '{') {
            std::string perr;
            Json js = Json::parse(work_dir_or_json, perr);
            if (!perr.empty()) {
                result.code = 1;
                result.error = "自我測試 JSON 無效：" + perr;
                return result;
            }
            work_dir = js.get_string("workDir");
            device_mode = js.get_string("device", "auto");
        }
        if (work_dir.empty()) {
            result.code = 1;
            result.error = "自我測試工作目錄不可為空。";
            return result;
        }
        auto choice = resolve_device(device_mode, device_mode != "cpu", false, 0);
        if (!choice.ok) {
            result.code = 1;
            result.error = choice.error;
            return result;
        }
        fs::create_directories(utf8_to_path(work_dir));
        const int W = 32, H = 32;
        auto write_raw = [&](const fs::path& p, const std::vector<uint8_t>& d) {
            std::ofstream o(p, std::ios::binary);
            o.write(reinterpret_cast<const char*>(d.data()), static_cast<std::streamsize>(d.size()));
        };
        std::vector<std::string> sample_jsons;
        for (int n = 0; n < 4; ++n) {
            std::vector<uint8_t> img(W * H * 3, 30);
            std::vector<uint8_t> lab(W * H * 2, 0);
            std::vector<uint8_t> foc(W * H, 0), ign(W * H, 0);
            int x0 = 8 + n, y0 = 8;
            for (int y = y0; y < y0 + 10; ++y) {
                for (int x = x0; x < x0 + 10; ++x) {
                    int i = y * W + x;
                    img[i * 3] = 220;
                    img[i * 3 + 1] = 40;
                    img[i * 3 + 2] = 40;
                    lab[i * 2] = 1;
                    if (x == x0 || y == y0)
                        foc[i] = 1;
                }
            }
            // 右下角不學習區
            for (int y = 28; y < 32; ++y)
                for (int x = 28; x < 32; ++x)
                    ign[y * W + x] = 1;
            auto ip = utf8_to_path(work_dir) / ("s" + std::to_string(n) + ".rgb");
            auto lp = utf8_to_path(work_dir) / ("s" + std::to_string(n) + ".lbl");
            auto fp = utf8_to_path(work_dir) / ("s" + std::to_string(n) + ".foc");
            auto gp = utf8_to_path(work_dir) / ("s" + std::to_string(n) + ".ign");
            write_raw(ip, img);
            write_raw(lp, lab);
            write_raw(fp, foc);
            write_raw(gp, ign);
            std::ostringstream sj;
            sj << "{\"width\":32,\"height\":32,\"channels\":3,"
               << "\"imagePath\":\"" << json_escape(path_to_utf8(ip)) << "\","
               << "\"labelPath\":\"" << json_escape(path_to_utf8(lp)) << "\","
               << "\"focusPath\":\"" << json_escape(path_to_utf8(fp)) << "\","
               << "\"ignorePath\":\"" << json_escape(path_to_utf8(gp)) << "\"}";
            sample_jsons.push_back(sj.str());
        }
        std::ostringstream samples;
        samples << "{\"samples\":[";
        for (size_t i = 0; i < sample_jsons.size(); ++i) {
            if (i)
                samples << ",";
            samples << sample_jsons[i];
        }
        samples << "]}";
        auto weights = path_to_utf8(utf8_to_path(work_dir) / "model.vzseg.pt");
        std::ostringstream cfg;
        cfg << "{"
            << "\"architecture\":\"SmallDefect\","
            << "\"trainMode\":\"Regular\","
            << "\"channelMode\":\"Color\","
            << "\"epochs\":4,"
            << "\"batchSize\":2,"
            << "\"inputWidth\":32,"
            << "\"inputHeight\":32,"
            << "\"numClasses\":2,"
            << "\"hardExampleRate\":0.5,"
            << "\"preferCuda\":" << (choice.use_cuda ? "true" : "false") << ","
            << "\"deviceMode\":\"" << json_escape(choice.requested) << "\","
            << "\"cpuThreads\":" << choice.cpu_threads << ","
            << "\"weightsOut\":\"" << json_escape(weights) << "\","
            << "\"geometry\":{\"flipHorizontal\":true},"
            << "\"preprocess\":{\"lighting\":0.2}"
            << "}";
        auto trained = train_segmentation(cfg.str(), samples.str(), work_dir, nullptr, nullptr, nullptr);
        if (trained.code != 0)
            return trained;
        Json tj = Json::parse(trained.json, result.error);
        double last_loss = tj.get_number("lastLoss", 1e9);
        double first_loss = last_loss;
        if (tj.has("curves") && tj.get("curves").type == Json::Type::Array && !tj.get("curves").a.empty())
            first_loss = tj.get("curves").a.front().get_number("loss", last_loss);
        if (!(last_loss < first_loss)) {
            result.code = 4;
            result.error = "自我測試失敗：訓練 loss 沒有下降。";
            return result;
        }

        std::vector<uint8_t> probe(W * H * 3, 30);
        for (int y = 8; y < 18; ++y)
            for (int x = 8; x < 18; ++x) {
                int i = y * W + x;
                probe[i * 3] = 220;
                probe[i * 3 + 1] = 40;
                probe[i * 3 + 2] = 40;
            }
        std::vector<float> prob(2 * W * H);
        std::ostringstream icfg;
        icfg << "{"
             << "\"weights\":\"" << json_escape(weights) << "\","
             << "\"architecture\":\"SmallDefect\","
             << "\"channelMode\":\"Color\","
             << "\"numClasses\":2,"
             << "\"inputWidth\":32,"
             << "\"inputHeight\":32,"
             << "\"inferMode\":\"FastStart\","
             << "\"preferCuda\":" << (choice.use_cuda ? "true" : "false") << ","
             << "\"deviceMode\":\"" << json_escape(choice.requested) << "\","
             << "\"useFp16\":false"
             << "}";
        auto inferred = infer_segmentation(icfg.str(), probe.data(), W, H, 3, prob.data(), static_cast<int>(prob.size()));
        if (inferred.code != 0)
            return inferred;

        // 增量載入再存一次，驗證權重存讀。另以 CPU 再推理一次，確認 GPU 權重可 map 到 CPU。
        std::string c2 = cfg.str();
        auto pos = c2.find("Regular");
        if (pos != std::string::npos)
            c2.replace(pos, 7, "Incremental");
        auto trained2 = train_segmentation(c2, samples.str(), work_dir, nullptr, nullptr, nullptr);
        if (trained2.code != 0)
            return trained2;

        std::vector<float> cpu_prob(2 * W * H);
        std::ostringstream cpu_icfg;
        cpu_icfg << "{"
                 << "\"weights\":\"" << json_escape(weights) << "\","
                 << "\"architecture\":\"SmallDefect\","
                 << "\"channelMode\":\"Color\","
                 << "\"numClasses\":2,"
                 << "\"inputWidth\":32,"
                 << "\"inputHeight\":32,"
                 << "\"inferMode\":\"FastStart\","
                 << "\"preferCuda\":false,"
                 << "\"deviceMode\":\"cpu\","
                 << "\"useFp16\":false"
                 << "}";
        auto cpu_inferred = infer_segmentation(cpu_icfg.str(), probe.data(), W, H, 3, cpu_prob.data(), static_cast<int>(cpu_prob.size()));
        if (cpu_inferred.code != 0)
            return cpu_inferred;

        auto probe_js = probe_device();
        std::ostringstream os;
        os << "{"
           << "\"ok\":true,"
           << "\"hasLibTorch\":true,"
           << "\"requestedDevice\":\"" << json_escape(choice.requested) << "\","
           << "\"resolvedDevice\":\"" << json_escape(choice.resolved) << "\","
           << "\"deviceMessage\":\"" << json_escape(choice.message) << "\","
           << "\"firstLoss\":" << first_loss << ","
           << "\"lossAfterTrain\":" << last_loss << ","
           << "\"lossDecreased\":true,"
           << "\"weightsExist\":" << (fs::exists(utf8_to_path(weights)) ? "true" : "false") << ","
           << "\"cpuReloadOk\":true,"
           << "\"device\":" << probe_js.json << ","
           << "\"train\":" << trained.json << ","
           << "\"infer\":" << inferred.json << ","
           << "\"cpuInfer\":" << cpu_inferred.json
           << "}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("自我測試失敗：") + ex.what();
        return result;
    }
}

}  // namespace vz
