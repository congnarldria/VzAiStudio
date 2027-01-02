#include "vz_json.h"
#include "vz_pixel_load.h"
#include "vz_seg_engine.h"
#include "vz_utf8_path.h"
#include "vz_conv_bn_fusion.h"
#include "vz_reparam_conv.h"
#include "vz_partial_load.h"
#include "vz_yolo_torch.h"
#include "vz_detr_seg_torch.h"
#include "vz_cpu_share.h"
#include "vz_infer_diag.h"

#include <torch/torch.h>
#include <ATen/Parallel.h>

#include <algorithm>
#include <cctype>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <random>
#include <limits>
#include <list>
#include <atomic>
#include <mutex>
#include <sstream>
#include <string>
#include <thread>
#include <stdexcept>
#include <vector>

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#endif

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

// 分割引擎有自己的裝置解析；cuDNN 與 JIT 設定仍走 vz_torch_runtime，避免各檔各自開關。
void configure_infer_runtime_once();
void pin_libtorch_cuda_search();
bool cuda_visible_devices_allow_runtime();
void restore_cpu_ieee_fp_mode();
std::string cpu_ieee_fp_mode_text();
bool gpufix_diag_enabled();
void gpufix_diag(const std::string& line);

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
    torch::Tensor gpu_image;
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
    bool keep_uint8_on_gpu = false;
    bool resume = false;
    int seed = 0;
    std::string weights_in;
    std::string weights_out;
    std::string optimizer_out;
    // 幾何增強
    bool flip_v = false, flip_h = false, rot90 = false, rot180 = false, crop_overflow = false;
    bool slight_rot = false, shift_v = false, shift_h = false, scale = false, distort = false;
    // 預處理增強
    double light = 0, contrast = 0, noise = 0, sharpen = 0, color_filter = 0, light_grad = 0;
    // P0-5：EMA 權重平滑與驗證集最佳檢查點保留
    bool use_ema = true;
    double ema_decay = 0.995;
    bool keep_best_val = true;
    // P1-1：可選 Tversky 損失與像素級困難樣本挖掘（OHEM）；預設值完全維持既有 Focal + Dice 行為
    bool use_focal_tversky = false;
    double tversky_alpha = 0.3;
    double tversky_beta = 0.7;
    bool use_pixel_ohem = false;
    double ohem_top_k_ratio = 0.25;
    // 類別權重與可選 loss：缺欄位時維持舊版 focal_dice + 資料集頻率權重
    std::string loss_mode = "focal_dice";
    std::string class_weight_mode = "legacy";
    std::vector<double> class_weights;
    std::vector<double> focal_alphas;
    double focal_gamma = 2.0;
    double class_weight_cap = 10.0;
    double dice_mix = 0.5;
    bool compute_gradients = false;
    // P2-3：基礎學習率（預設 1e-3，與舊版固定值相同；自動參數搜尋可指定其他值）
    double learning_rate = 1e-3;
    // 學習率排程（"cosine_annealing" 餘弦退火／"constant" 固定學習率）
    std::string lr_schedule_mode = "cosine_annealing";
    bool lr_schedule_specified = false;
    int warmup_epochs = 0;
    bool warmup_specified = false;
    double min_lr_ratio = 0.05;
    bool min_lr_ratio_specified = false;
    // P2-6：可重參數化骨幹（"unet" 預設標準 UNet，"repvgg" RepVGG，"repvgg_narrow" 輕量 0.5x 窄版 RepVGG）
    std::string backbone = "unet";
    bool backbone_specified = false;
    double width_multiplier = 1.0;
    // 母模型微調：允許通道數／類別數不一致時部分載入
    bool partial_load = false;
    std::string pretrained_channel_mode;
    int pretrained_num_classes = 0;
    std::string pretrained_architecture;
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
    // 精度模式：""（沿用 useFp16/inferMode）、"auto"（CUDA 自動 FP16、CPU 自動 FP32）、"fp16"、"fp32"
    std::string precision_mode;
    bool fast_decision = false;
    double pixel_threshold = 0.5;
    int min_defect_area = 1;
    bool stable_transform = false;
    bool prefer_cuda = true;
    std::string device_mode = "auto";
    int cpu_threads = 0;
    // P2-6：留空時自動從權重同目錄的 model-meta.json 讀取，舊模型預設 "unet"
    std::string backbone;
    double width_multiplier = 1.0;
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
    // CUDA_VISIBLE_DEVICES=-1 時同樣不可載入 nvcuda，否則探測失敗後仍會在行程結束踩到已卸載的驅動 DLL。
    if (!cuda_visible_devices_allow_runtime())
        return false;
    pin_libtorch_cuda_search();
    HMODULE nv = LoadLibraryA("nvcuda.dll");
    if (!nv) return false;
    // MSVC 連結器若未看到直接呼叫 torch_cuda 匯出符號，不會把它寫進匯入表；
    // 主動 LoadLibrary 後 LibTorch 才會註冊 CUDA 後端並讓 torch::cuda::is_available() 回傳 true。
    // 搜尋路徑已釘在 LibTorch lib，不可再從 sam-cuda 載入另一套 CUDA 執行期。
    HMODULE tc = LoadLibraryA("torch_cuda.dll");
    loaded = (tc != nullptr);
    return loaded;
}
#endif

bool cuda_available_safe() {
#if VZ_LIBTORCH_HAS_CUDA
    try {
        if (!cuda_visible_devices_allow_runtime())
            return false;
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

void apply_cpu_threads(int threads) {
    cpu_share_ensure_init();
    cpu_share_pin_interop_once();
    // 呼叫端明確指定執行緒數時必須遵守，即使機器已設定 OMP_NUM_THREADS。
    // 否則短訓練要求單執行緒時仍可能開多核，少數類 IoU 會在負載下掉成 0。
    if (threads > 0) {
        threads = std::max(1, std::min(threads, 256));
        cpu_share_set_this_thread_threads(threads);
        return;
    }
    cpu_share_apply_infer_threads();
}

DeviceChoice resolve_device(const std::string& mode_in, bool prefer_cuda, bool want_fp16, int cpu_threads) {
    configure_infer_runtime_once();
    DeviceChoice c;
    c.requested = normalize_device_mode(mode_in, prefer_cuda);
    c.cpu_threads = cpu_threads <= 0 ? 0 : std::max(1, std::min(cpu_threads, 256));

    if (c.requested == "cpu") {
        // 強制 CPU 時不要初始化 CUDA。測試若先探測過 GPU，這裡仍會把 MXCSR 恢復成 IEEE。
        restore_cpu_ieee_fp_mode();
        c.ok = true;
        c.use_cuda = false;
        c.use_fp16 = false;
        c.device = torch::Device(torch::kCPU);
        c.resolved = "cpu";
        c.message = "強制使用 CPU（float32）。即使本機有顯卡，也可用此模式驗證 CPU 路徑。";
        apply_cpu_threads(c.cpu_threads);
        return c;
    }

    const bool cuda = cuda_available_safe();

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
    restore_cpu_ieee_fp_mode();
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
    using fn_cuCtxGetCurrent = int(__stdcall*)(void**);
    using fn_cuDevicePrimaryCtxRetain = int(__stdcall*)(void**, int);
    using fn_cuCtxSetCurrent = int(__stdcall*)(void*);
    using fn_cuDevicePrimaryCtxRelease = int(__stdcall*)(int);
    auto cuInit_p = reinterpret_cast<fn_cuInit>(GetProcAddress(mod, "cuInit"));
    auto cuDeviceGet_p = reinterpret_cast<fn_cuDeviceGet>(GetProcAddress(mod, "cuDeviceGet"));
    auto cuDeviceGetName_p = reinterpret_cast<fn_cuDeviceGetName>(GetProcAddress(mod, "cuDeviceGetName"));
    auto cuDeviceTotalMem_p = reinterpret_cast<fn_cuDeviceTotalMem_v2>(GetProcAddress(mod, "cuDeviceTotalMem_v2"));
    auto cuMemGetInfo_p = reinterpret_cast<fn_cuMemGetInfo_v2>(GetProcAddress(mod, "cuMemGetInfo_v2"));
    auto cuCtxGetCurrent_p = reinterpret_cast<fn_cuCtxGetCurrent>(GetProcAddress(mod, "cuCtxGetCurrent"));
    auto cuDevicePrimaryCtxRetain_p = reinterpret_cast<fn_cuDevicePrimaryCtxRetain>(GetProcAddress(mod, "cuDevicePrimaryCtxRetain"));
    auto cuCtxSetCurrent_p = reinterpret_cast<fn_cuCtxSetCurrent>(GetProcAddress(mod, "cuCtxSetCurrent"));
    auto cuDevicePrimaryCtxRelease_p = reinterpret_cast<fn_cuDevicePrimaryCtxRelease>(GetProcAddress(mod, "cuDevicePrimaryCtxRelease_v2"));
    if (!cuDevicePrimaryCtxRelease_p)
        cuDevicePrimaryCtxRelease_p = reinterpret_cast<fn_cuDevicePrimaryCtxRelease>(GetProcAddress(mod, "cuDevicePrimaryCtxRelease"));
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
        // cuMemGetInfo 需要目前 CUDA 內容。探測當下若還沒建立內容，舊碼會失敗並把剩餘記憶體記成 0。
        void* prev_ctx = nullptr;
        bool retained = false;
        if (cuCtxGetCurrent_p)
            cuCtxGetCurrent_p(&prev_ctx);
        if (!prev_ctx && cuDevicePrimaryCtxRetain_p && cuCtxSetCurrent_p) {
            void* primary = nullptr;
            if (cuDevicePrimaryCtxRetain_p(&primary, dev) == 0 && primary) {
                cuCtxSetCurrent_p(primary);
                retained = true;
            }
        }
        size_t free_b = 0, total_b = 0;
        if (cuMemGetInfo_p(&free_b, &total_b) == 0) {
            out_free_mb = static_cast<double>(free_b) / (1024.0 * 1024.0);
            if (out_total_mb <= 0.0 && total_b > 0)
                out_total_mb = static_cast<double>(total_b) / (1024.0 * 1024.0);
        }
        if (retained) {
            if (cuCtxSetCurrent_p)
                cuCtxSetCurrent_p(prev_ctx);
            if (cuDevicePrimaryCtxRelease_p)
                cuDevicePrimaryCtxRelease_p(dev);
        }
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
    if (!vz::load_u8_image(js, "imagePtr", "imageStride", "imagePath", s.width, s.height, s.channels, s.image, error))
        return false;
    if (!vz::load_u16_label(js, s.width, s.height, s.label, error, true))
        return false;
    if (!vz::load_u8_mask(js, "focusPtr", "focusStride", "focusPath", s.width, s.height, s.focus, error, true) ||
        !vz::load_u8_mask(js, "ignorePtr", "ignoreStride", "ignorePath", s.width, s.height, s.ignore, error, true)) {
        if (error.empty())
            error = "無法讀取重點學習或不學習遮罩。";
        return false;
    }

    uintptr_t ref_ptr = 0;
    auto ref_path = js.get_string("referencePath");
    if (vz::parse_ptr_field(js, "referencePtr", ref_ptr) || !ref_path.empty()) {
        if (!vz::load_u8_image(js, "referencePtr", "referenceStride", "referencePath", s.width, s.height, s.channels, s.ref_image, error)) {
            error = "無法讀取對比模型參考圖：" + ref_path;
            return false;
        }
        s.has_ref = true;
    }
    return true;
}

std::string normalize_backbone(std::string s) {
    for (char& ch : s)
        ch = static_cast<char>(std::tolower(static_cast<unsigned char>(ch)));
    while (!s.empty() && (s.back() == ' ' || s.back() == '\r' || s.back() == '\n'))
        s.pop_back();
    if (s == "repvgg_narrow" || s == "repvgg-narrow" || s == "repvggnarrow" || s == "narrow_repvgg" || s == "repvgg0.5")
        return "repvgg_narrow";
    if (s == "repvgg" || s == "repvgg_unet" || s == "reparam")
        return "repvgg";
    return "unet";
}

bool is_repvgg_backbone(const std::string& b) {
    return b == "repvgg" || b == "repvgg_narrow";
}

std::string normalize_precision_mode(std::string s) {
    for (char& ch : s)
        ch = static_cast<char>(std::tolower(static_cast<unsigned char>(ch)));
    while (!s.empty() && (s.back() == ' ' || s.back() == '\r' || s.back() == '\n'))
        s.pop_back();
    if (s == "auto" || s == "fp16" || s == "fp32")
        return s;
    return "";
}

void enable_cudnn_benchmark_once() {
    // 舊呼叫點保留，實際開關改由 vz_torch_runtime 統一處理。
    configure_infer_runtime_once();
}

std::string read_backbone_from_meta(const fs::path& meta_path) {
    try {
        if (!fs::exists(meta_path)) return "";
        std::ifstream in(meta_path, std::ios::binary);
        if (!in) return "";
        std::string txt((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
        std::string perr;
        Json j = Json::parse(txt, perr);
        if (!perr.empty()) return "";
        std::string b = j.get_string("backbone", "");
        return b.empty() ? "" : normalize_backbone(b);
    } catch (...) {
        return "";
    }
}

std::string resolve_infer_backbone(const InferConfig& cfg) {
    if (!cfg.backbone.empty())
        return normalize_backbone(cfg.backbone);
    if (!cfg.weights.empty()) {
        auto meta_path = utf8_to_path(cfg.weights).parent_path() / "model-meta.json";
        auto from_meta = read_backbone_from_meta(meta_path);
        if (!from_meta.empty())
            return from_meta;
    }
    return "unet";
}

TrainConfig parse_train(const Json& js) {
    TrainConfig c;
    c.architecture = js.get_string("architecture", "SmallDefect");
    std::string raw_backbone = js.get_string("backbone", "");
    if (!raw_backbone.empty()) {
        c.backbone = normalize_backbone(raw_backbone);
        c.backbone_specified = true;
    }
    double raw_wm = js.get_number("widthMultiplier", (c.backbone == "repvgg_narrow") ? 0.5 : 1.0);
    if (!std::isfinite(raw_wm) || raw_wm <= 0.0)
        raw_wm = (c.backbone == "repvgg_narrow") ? 0.5 : 1.0;
    c.width_multiplier = std::clamp(raw_wm, 0.25, 2.0);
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
    c.keep_uint8_on_gpu = js.get_bool("keepUint8DatasetOnGpu", false);
    c.resume = js.get_bool("resume", false) || c.train_mode == "Resume";
    c.seed = js.get_int("seed", 0);
    // P2-3：可選基礎學習率；未指定、非有限值或非正數時沿用預設 1e-3，確保舊呼叫行為不變。
    {
        double raw_lr = js.get_number("learningRate", 1e-3);  // 預設與 kBaseLearningRate 相同
        if (!std::isfinite(raw_lr) || raw_lr <= 0.0) raw_lr = 1e-3;
        c.learning_rate = std::clamp(raw_lr, 1e-6, 1.0);
    }
    // 學習率排程：支援 cosine_annealing（預設）與 constant，含可選線性暖身與最低學習率比例。
    {
        std::string raw_sched = js.get_string("lrScheduleMode", "");
        if (!raw_sched.empty()) {
            c.lr_schedule_specified = true;
            std::string lower;
            lower.reserve(raw_sched.size());
            for (unsigned char ch : raw_sched) lower.push_back(static_cast<char>(std::tolower(ch)));
            if (lower == "constant" || lower == "fixed" || lower == "none")
                c.lr_schedule_mode = "constant";
            else
                c.lr_schedule_mode = "cosine_annealing";
        }
        if (js.has("warmupEpochs")) {
            c.warmup_specified = true;
            c.warmup_epochs = std::clamp(js.get_int("warmupEpochs", 0), 0, 10000);
        }
        if (js.has("minLrRatio")) {
            c.min_lr_ratio_specified = true;
            double raw_ratio = js.get_number("minLrRatio", 0.05);
            if (!std::isfinite(raw_ratio)) raw_ratio = 0.05;
            c.min_lr_ratio = std::clamp(raw_ratio, 0.0, 1.0);
        }
    }
    c.weights_in = js.get_string("weightsIn");
    c.weights_out = js.get_string("weightsOut");
    c.optimizer_out = js.get_string("optimizerOut");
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
    c.use_ema = js.get_bool("useEma", true);
    double raw_decay = js.get_number("emaDecay", 0.995);
    if (!std::isfinite(raw_decay)) raw_decay = 0.995;
    c.ema_decay = std::clamp(raw_decay, 0.5, 0.9999);
    c.keep_best_val = js.get_bool("keepBestValidationCheckpoint", true);
    // 損失模式；省略或未知字串一律回退 focal_dice（與舊版行為 100% 相同）
    {
        std::string mode = js.get_string("lossMode", "focal_dice");
        std::string lower;
        lower.reserve(mode.size());
        for (unsigned char ch : mode) lower.push_back(static_cast<char>(std::tolower(ch)));
        c.loss_mode = lower.empty() ? "focal_dice" : lower;
        c.use_focal_tversky = (c.loss_mode == "focal_tversky");
        if (c.loss_mode != "focal_dice" && c.loss_mode != "focal_tversky" &&
            c.loss_mode != "ce" && c.loss_mode != "cross_entropy" &&
            c.loss_mode != "focal" && c.loss_mode != "dice" &&
            c.loss_mode != "ce_dice" && c.loss_mode != "focal_dice_mix") {
            c.loss_mode = "focal_dice";
        }
        if (c.loss_mode == "cross_entropy")
            c.loss_mode = "ce";
    }
    {
        std::string mode = js.get_string("classWeightMode", "legacy");
        std::string lower;
        lower.reserve(mode.size());
        for (unsigned char ch : mode) lower.push_back(static_cast<char>(std::tolower(ch)));
        if (lower == "manual" || lower == "explicit" || lower == "user")
            c.class_weight_mode = "manual";
        else if (lower == "median_frequency" || lower == "median" || lower == "mfb")
            c.class_weight_mode = "median_frequency";
        else if (lower == "inverse_sqrt" || lower == "inv_sqrt" || lower == "sqrt_inverse")
            c.class_weight_mode = "inverse_sqrt";
        else
            c.class_weight_mode = "legacy";
    }
    auto read_num_array = [](const Json& obj, const char* key) {
        std::vector<double> out;
        if (!obj.has(key) || obj.get(key).type != Json::Type::Array)
            return out;
        for (const auto& v : obj.get(key).a) {
            if (v.type == Json::Type::Number && std::isfinite(v.n))
                out.push_back(v.n);
            else
                out.push_back(1.0);
        }
        return out;
    };
    c.class_weights = read_num_array(js, "classWeights");
    c.focal_alphas = read_num_array(js, "focalAlphas");
    double raw_gamma = js.get_number("focalGamma", 2.0);
    if (!std::isfinite(raw_gamma)) raw_gamma = 2.0;
    c.focal_gamma = std::clamp(raw_gamma, 0.0, 8.0);
    double raw_cap = js.get_number("classWeightCap", 10.0);
    if (!std::isfinite(raw_cap) || raw_cap <= 0.0) raw_cap = 10.0;
    c.class_weight_cap = std::clamp(raw_cap, 1.0, 100.0);
    double raw_mix = js.get_number("diceMix", 0.5);
    if (!std::isfinite(raw_mix)) raw_mix = 0.5;
    c.dice_mix = std::clamp(raw_mix, 0.0, 1.0);
    c.compute_gradients = js.get_bool("computeGradients", false);
    double raw_alpha = js.get_number("tverskyAlpha", 0.3);
    if (!std::isfinite(raw_alpha)) raw_alpha = 0.3;
    c.tversky_alpha = std::clamp(raw_alpha, 0.05, 0.95);
    double raw_beta = js.get_number("tverskyBeta", 0.7);
    if (!std::isfinite(raw_beta)) raw_beta = 0.7;
    c.tversky_beta = std::clamp(raw_beta, 0.05, 0.95);
    c.use_pixel_ohem = js.get_bool("usePixelOhem", false);
    double raw_ratio = js.get_number("ohemTopKRatio", 0.25);
    if (!std::isfinite(raw_ratio)) raw_ratio = 0.25;
    c.ohem_top_k_ratio = std::clamp(raw_ratio, 0.05, 1.0);
    return c;
}

InferConfig parse_infer(const Json& js) {
    InferConfig c;
    c.weights = js.get_string("weights");
    c.architecture = js.get_string("architecture", "SmallDefect");
    c.backbone = js.get_string("backbone", "");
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
    c.precision_mode = normalize_precision_mode(js.get_string("precisionMode", ""));
    // 精度模式：
    // - "fp32"：強制 FP32
    // - "fp16" 或 "auto"：在 CUDA 上請求 FP16（CPU 端稍後會由 resolve_device 強制回退 FP32）
    // - 空值：維持既有 useFp16 / UltraFast 行為（100% 向後相容）
    if (c.precision_mode == "fp32") {
        c.use_fp16 = false;
    } else if (c.precision_mode == "fp16" || c.precision_mode == "auto") {
        c.use_fp16 = true;
    } else {
        c.use_fp16 = js.get_bool("useFp16", false) || c.infer_mode == "UltraFast";
    }
    c.fast_decision = js.get_bool("fastDecision", false);
    double raw_thr = js.get_number("pixelThreshold", 0.5);
    c.pixel_threshold = std::isfinite(raw_thr) ? std::clamp(raw_thr, 0.0, 1.0) : 0.5;
    c.min_defect_area = std::max(1, js.get_int("minDefectArea", 1));
    double raw_wm = js.get_number("widthMultiplier", 0.0);
    if (std::isfinite(raw_wm) && raw_wm > 0.0) {
        c.width_multiplier = std::clamp(raw_wm, 0.25, 2.0);
    } else {
        c.width_multiplier = (normalize_backbone(c.backbone) == "repvgg_narrow") ? 0.5 : 1.0;
    }
    if (c.infer_mode == "FastStart" && !js.has("batchSize"))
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

    // 推論期 Conv+BN 融合狀態：融合後偏置登記為 buffer，確保 FP16 暫時轉型時一併轉換。
    bool bn_fused_ = false;
    torch::Tensor fused_bias1_;
    torch::Tensor fused_bias2_;

    torch::Tensor forward(torch::Tensor x) {
        if (bn_fused_) {
            // 已折疊：只跑卷積（含融合偏置），跳過 BatchNorm，省下一次完整特徵圖讀寫。
            x = torch::relu(vz_fusion::fused_conv2d(x, conv1, fused_bias1_));
            x = torch::relu(vz_fusion::fused_conv2d(x, conv2, fused_bias2_));
            return x;
        }
        x = torch::relu(bn1(conv1(x)));
        x = torch::relu(bn2(conv2(x)));
        return x;
    }

    /// 僅供推論載入後呼叫：把 conv1+bn1、conv2+bn2 折疊成單一含偏置卷積。
    void fuse_for_inference() {
        if (bn_fused_) return;
        auto b1 = vz_fusion::fold_conv_bn(conv1, bn1);
        auto b2 = vz_fusion::fold_conv_bn(conv2, bn2);
        if (!b1.defined() || !b2.defined()) return;  // 無法融合時維持原本 conv→bn 路徑
        fused_bias1_ = register_buffer("fused_bias1", b1);
        fused_bias2_ = register_buffer("fused_bias2", b2);
        bn_fused_ = true;
    }
};
TORCH_MODULE(ConvBlock);

// P2-6：由兩個串接 RepConvBlock 組成的編碼／解碼階段區塊（第 2 層因輸入輸出通道相等自動啟用三分支 Identity BN）
struct RepStageBlockImpl : torch::nn::Module {
    vz_reparam::RepConvBlock rep1{nullptr};
    vz_reparam::RepConvBlock rep2{nullptr};

    RepStageBlockImpl(int in_ch, int out_ch) {
        rep1 = register_module("rep1", vz_reparam::RepConvBlock(in_ch, out_ch, 1));
        rep2 = register_module("rep2", vz_reparam::RepConvBlock(out_ch, out_ch, 1));
    }

    torch::Tensor forward(torch::Tensor x) {
        x = rep1->forward(x);
        x = rep2->forward(x);
        return x;
    }

    void switch_to_deploy() {
        if (!rep1.is_empty()) rep1->switch_to_deploy();
        if (!rep2.is_empty()) rep2->switch_to_deploy();
    }
};
TORCH_MODULE(RepStageBlock);

struct UNetImpl : torch::nn::Module {
    ConvBlock enc1{nullptr}, enc2{nullptr}, enc3{nullptr}, bottleneck{nullptr};
    ConvBlock dec3{nullptr}, dec2{nullptr}, dec1{nullptr};
    RepStageBlock rep_enc1{nullptr}, rep_enc2{nullptr}, rep_enc3{nullptr}, rep_bottleneck{nullptr};
    RepStageBlock rep_dec3{nullptr}, rep_dec2{nullptr}, rep_dec1{nullptr};
    torch::nn::Conv2d head{nullptr};
    torch::nn::MaxPool2d pool{nullptr};
    int base_ch = 16;
    int in_ch = 3;
    std::string backbone_ = "unet";
    bool reparam_fused_ = false;

    UNetImpl(int input_channels, int num_classes, int base, const std::string& backbone = "unet") {
        in_ch = input_channels;
        base_ch = base;
        backbone_ = normalize_backbone(backbone);
        if (is_repvgg_backbone(backbone_)) {
            rep_enc1 = register_module("rep_enc1", RepStageBlock(in_ch, base));
            rep_enc2 = register_module("rep_enc2", RepStageBlock(base, base * 2));
            rep_enc3 = register_module("rep_enc3", RepStageBlock(base * 2, base * 4));
            rep_bottleneck = register_module("rep_bottleneck", RepStageBlock(base * 4, base * 8));
            rep_dec3 = register_module("rep_dec3", RepStageBlock(base * 8 + base * 4, base * 4));
            rep_dec2 = register_module("rep_dec2", RepStageBlock(base * 4 + base * 2, base * 2));
            rep_dec1 = register_module("rep_dec1", RepStageBlock(base * 2 + base, base));
        } else {
            enc1 = register_module("enc1", ConvBlock(in_ch, base));
            enc2 = register_module("enc2", ConvBlock(base, base * 2));
            enc3 = register_module("enc3", ConvBlock(base * 2, base * 4));
            bottleneck = register_module("bottleneck", ConvBlock(base * 4, base * 8));
            dec3 = register_module("dec3", ConvBlock(base * 8 + base * 4, base * 4));
            dec2 = register_module("dec2", ConvBlock(base * 4 + base * 2, base * 2));
            dec1 = register_module("dec1", ConvBlock(base * 2 + base, base));
        }
        head = register_module("head", torch::nn::Conv2d(torch::nn::Conv2dOptions(base, num_classes, 1)));
        pool = register_module("pool", torch::nn::MaxPool2d(torch::nn::MaxPool2dOptions(2)));
    }

    bool is_repvgg() const { return is_repvgg_backbone(backbone_); }
    bool is_reparam_fused() const { return reparam_fused_; }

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
        if (is_repvgg_backbone(backbone_)) {
            auto e1 = rep_enc1->forward(x);
            auto e2 = rep_enc2->forward(pool(e1));
            auto e3 = rep_enc3->forward(pool(e2));
            auto b = rep_bottleneck->forward(pool(e3));
            auto d3 = rep_dec3->forward(up_cat(b, e3));
            auto d2 = rep_dec2->forward(up_cat(d3, e2));
            auto d1 = rep_dec1->forward(up_cat(d2, e1));
            return head(d1);
        }
        auto e1 = enc1->forward(x);
        auto e2 = enc2->forward(pool(e1));
        auto e3 = enc3->forward(pool(e2));
        auto b = bottleneck->forward(pool(e3));
        auto d3 = dec3->forward(up_cat(b, e3));
        auto d2 = dec2->forward(up_cat(d3, e2));
        auto d1 = dec1->forward(up_cat(d2, e1));
        return head(d1);
    }

    /// 僅供推論載入後呼叫：標準 UNet 做 Conv+BN 融合；RepVGG 做多分支代數重參數化折疊。
    void fuse_for_inference() {
        if (is_repvgg_backbone(backbone_)) {
            if (!rep_enc1.is_empty()) rep_enc1->switch_to_deploy();
            if (!rep_enc2.is_empty()) rep_enc2->switch_to_deploy();
            if (!rep_enc3.is_empty()) rep_enc3->switch_to_deploy();
            if (!rep_bottleneck.is_empty()) rep_bottleneck->switch_to_deploy();
            if (!rep_dec3.is_empty()) rep_dec3->switch_to_deploy();
            if (!rep_dec2.is_empty()) rep_dec2->switch_to_deploy();
            if (!rep_dec1.is_empty()) rep_dec1->switch_to_deploy();
            reparam_fused_ = true;
            return;
        }
        if (!enc1.is_empty()) enc1->fuse_for_inference();
        if (!enc2.is_empty()) enc2->fuse_for_inference();
        if (!enc3.is_empty()) enc3->fuse_for_inference();
        if (!bottleneck.is_empty()) bottleneck->fuse_for_inference();
        if (!dec3.is_empty()) dec3->fuse_for_inference();
        if (!dec2.is_empty()) dec2->fuse_for_inference();
        if (!dec1.is_empty()) dec1->fuse_for_inference();
    }
};
TORCH_MODULE(UNet);

int input_channels_of(const std::string& arch, const std::string& channel_mode) {
    int base = (channel_mode == "Gray" || channel_mode == "Grayscale") ? 1 : 3;
    if (arch == "Contrast")
        return base * 2;
    return base;
}

int base_channels_of(const std::string& arch, const std::string& backbone = "unet", double width_multiplier = 1.0) {
    int base = 16;
    if (arch == "Comprehensive")
        base = 32;
    else if (arch == "Contrast")
        base = 24;
    double wm = width_multiplier;
    if (backbone == "repvgg_narrow" && std::abs(wm - 1.0) < 1e-6)
        wm = 0.5;
    wm = std::clamp(wm, 0.25, 2.0);
    return std::max(4, static_cast<int>(std::lround(base * wm)));
}

UNet make_model(
    const std::string& arch,
    const std::string& channel_mode,
    int num_classes,
    const std::string& backbone = "unet",
    double width_multiplier = 1.0) {
    return UNet(input_channels_of(arch, channel_mode), num_classes, base_channels_of(arch, backbone, width_multiplier), backbone);
}

void save_optimizer(torch::optim::Adam& optimizer, const std::string& path) {
    fs::create_directories(utf8_to_path(path).parent_path());
    auto tmp = utf8_to_path(path + ".tmp");
    {
        std::ofstream out(tmp, std::ios::binary);
        if (!out) throw std::runtime_error(std::string("無法寫入最佳化器：") + path);
        torch::save(optimizer, out);
    }
    std::error_code ec;
    fs::rename(tmp, utf8_to_path(path), ec);
    if (ec) { fs::remove(utf8_to_path(path), ec); fs::rename(tmp, utf8_to_path(path)); }
}

void load_optimizer(torch::optim::Adam& optimizer, const std::string& path) {
    std::ifstream in(utf8_to_path(path), std::ios::binary);
    if (!in) throw std::runtime_error(std::string("無法讀取最佳化器：") + path);
    torch::load(optimizer, in);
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

int read_target_epochs(const std::string& output_dir) {
    auto path = utf8_to_path(output_dir) / "resume-meta.json";
    if (!fs::exists(path)) return 0;
    std::ifstream in(path);
    std::stringstream ss; ss << in.rdbuf();
    std::string err;
    Json js = Json::parse(ss.str(), err);
    return err.empty() ? js.get_int("targetEpochs", 0) : 0;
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

bool try_load_unet(UNet& model, const std::string& path, const torch::Device& device) {
    try {
        load_module(model, path, device);
        return true;
    } catch (...) {
        return false;
    }
}

/// 微調時先嘗試整份載入；失敗則依母模型通道／類別重建來源網路，只複製對得上的層。
PartialLoadReport load_pretrained_unet(UNet& dest, const TrainConfig& cfg, const std::string& path, const torch::Device& device) {
    PartialLoadReport report;
    if (try_load_unet(dest, path, device)) {
        report.full_load = true;
        report.summary_zh = "母模型結構完全相符，已整份載入。";
        return report;
    }
    if (!cfg.partial_load) {
        throw std::runtime_error("無法整份載入預訓練權重，且未啟用部分載入：" + path);
    }

    const std::string src_arch = cfg.pretrained_architecture.empty() ? cfg.architecture : cfg.pretrained_architecture;
    std::vector<std::string> channels;
    if (!cfg.pretrained_channel_mode.empty()) channels.push_back(cfg.pretrained_channel_mode);
    channels.push_back(cfg.channel_mode);
    channels.push_back("Gray");
    channels.push_back("Color");
    std::vector<int> class_try;
    if (cfg.pretrained_num_classes >= 2) class_try.push_back(cfg.pretrained_num_classes);
    class_try.push_back(cfg.num_classes);
    for (int c = 2; c <= 32; ++c) class_try.push_back(c);

    UNet src{nullptr};
    bool loaded = false;
    for (const auto& ch : channels) {
        for (int classes : class_try) {
            try {
                src = make_model(src_arch, ch, classes, cfg.backbone, cfg.width_multiplier);
            } catch (...) {
                continue;
            }
            if (try_load_unet(src, path, device)) {
                loaded = true;
                break;
            }
        }
        if (loaded) break;
    }
    if (!loaded) {
        throw std::runtime_error("無法讀取母模型權重，部分載入失敗：" + path);
    }
    report = transfer_matching_state(dest, src);
    dest->to(device);
    return report;
}

struct ResumeExtraState {
    int64_t ema_steps = 0;
    int best_epoch = 0;
    bool has_best_val = false;
    double best_val_loss = 0.0;
    double best_val_dice = 0.0;
    std::string best_source;
    std::string lr_schedule_mode;
    bool has_warmup_epochs = false;
    int warmup_epochs = 0;
    bool has_min_lr_ratio = false;
    double min_lr_ratio = 0.05;
};

ResumeExtraState read_resume_extra(const std::string& output_dir) {
    ResumeExtraState st;
    auto path = utf8_to_path(output_dir) / "resume-meta.json";
    if (!fs::exists(path)) return st;
    std::ifstream in(path);
    std::stringstream ss; ss << in.rdbuf();
    std::string err;
    Json js = Json::parse(ss.str(), err);
    if (!err.empty() || js.type != Json::Type::Object) return st;
    st.ema_steps = std::max<int64_t>(0, static_cast<int64_t>(js.get_int("emaSteps", 0)));
    st.best_epoch = std::max(0, js.get_int("bestEpoch", 0));
    if (js.has("bestValLoss") && js.get("bestValLoss").type == Json::Type::Number) {
        double v = js.get("bestValLoss").n;
        if (std::isfinite(v)) {
            st.has_best_val = true;
            st.best_val_loss = v;
        }
    }
    if (js.has("bestValDice") && js.get("bestValDice").type == Json::Type::Number) {
        double d = js.get("bestValDice").n;
        if (std::isfinite(d)) st.best_val_dice = d;
    }
    st.best_source = js.get_string("bestWeightSource", "");
    st.lr_schedule_mode = js.get_string("lrScheduleMode", "");
    if (js.has("warmupEpochs")) {
        st.has_warmup_epochs = true;
        st.warmup_epochs = std::clamp(js.get_int("warmupEpochs", 0), 0, 10000);
    }
    if (js.has("minLrRatio") && js.get("minLrRatio").type == Json::Type::Number) {
        double r = js.get("minLrRatio").n;
        if (std::isfinite(r)) {
            st.has_min_lr_ratio = true;
            st.min_lr_ratio = std::clamp(r, 0.0, 1.0);
        }
    }
    return st;
}

// 複製整個 UNet 的參數與 buffers（例如 BatchNorm 的 running_mean / running_var）到目標模型。
void copy_module_state(UNet& dst, UNet& src, const torch::Device& dst_device) {
    torch::NoGradGuard no_grad;
    dst->to(dst_device);
    auto dp = dst->parameters();
    auto sp = src->parameters();
    for (size_t i = 0; i < dp.size() && i < sp.size(); ++i)
        dp[i].copy_(sp[i].detach().to(dst_device));
    auto db = dst->buffers();
    auto sb = src->buffers();
    for (size_t i = 0; i < db.size() && i < sb.size(); ++i)
        db[i].copy_(sb[i].detach().to(dst_device));
}

// 每步 optimizer.step() 後以暖身衰減更新 EMA 權重，並同步複製主模型 buffers。
// 暖身公式：eff_decay = min(decay, (1 + step) / (10 + step))，避免小樣本初期被隨機初始權重拖慢收斂。
void update_ema_module(UNet& ema, UNet& src, double decay, int64_t step) {
    torch::NoGradGuard no_grad;
    double s = static_cast<double>(std::max<int64_t>(1, step));
    double eff_decay = std::min(decay, (1.0 + s) / (10.0 + s));
    double one_minus = 1.0 - eff_decay;
    auto ep = ema->parameters();
    auto sp = src->parameters();
    for (size_t i = 0; i < ep.size() && i < sp.size(); ++i) {
        if (ep[i].is_floating_point()) {
            ep[i].mul_(eff_decay).add_(sp[i].detach(), one_minus);
        } else {
            ep[i].copy_(sp[i].detach());
        }
    }
    auto eb = ema->buffers();
    auto sb = src->buffers();
    for (size_t i = 0; i < eb.size() && i < sb.size(); ++i)
        eb[i].copy_(sb[i].detach());
}

// ---------------------------------------------------------------------------
// 監督分割推理模型常駐記憶體快取（VZA-30）
// 過去每次 infer_segmentation 都會重新建立 UNet 並從硬碟 torch::load 權重，
// 單張推理因此多出大量重複的磁碟讀取與模型建構開銷。
// 這裡以「正規化權重路徑＋最後修改時間＋檔案大小＋裝置＋類別數＋輸入通道＋架構＋通道模式」
// 作為快取鍵，最多保留 kSegModelCacheCapacity 個已載入且設為 eval() 的模型（LRU 淘汰）。
// 權重檔被重訓覆寫時，修改時間或檔案大小會改變，快取鍵自然不同而自動失效；
// 另外 train_segmentation 成功存檔後也會主動清除同一路徑的舊條目（雙重保險）。
// 快取結構由 g_seg_model_cache_mutex 保護。權重路徑正規化與檔案戳記必須在鎖外完成，
// 避免兩個模型在熱路徑上互相等待磁碟或防毒掃描。取得 eval 模型後立刻放鎖，forward 不持鎖。
// ---------------------------------------------------------------------------
constexpr size_t kSegModelCacheCapacity = 32;

struct SegModelCacheEntry {
    std::string path_key;       // 正規化後的權重路徑（Windows 不分大小寫，統一轉小寫）
    long long mtime_ticks = 0;  // 權重檔最後修改時間
    std::uintmax_t file_size = 0;
    std::string resolved_device;
    int device_index = -1;
    int num_classes = 0;
    int in_channels = 0;
    int base_channels = 16;
    std::string arch;
    std::string backbone = "unet";
    std::string channel_mode;
    UNet model{nullptr};
    bool conv_bn_fused = false;  // 此快取模型是否已做 Conv+BN 融合（環境變數切換時需重新載入）
    bool reparam_fused = false;  // 此快取模型是否已做 RepVGG 重參數化折疊（環境變數切換時需重新載入）
    bool is_fp16 = false;        // 此快取模型權重與緩衝是否已轉為 CUDA FP16（避免每次推理重複轉型）
};

std::mutex g_seg_model_cache_mutex;
// 前端為最近使用（LRU）。
// 使用行程生命期常駐指標，避免 Windows 行程結束時 DllMain(DLL_PROCESS_DETACH)
// 在 torch_cuda.dll 已先卸載後才解構 CUDA Tensor 造成 0xC0000409 異常。
std::list<SegModelCacheEntry>& seg_model_cache_storage() {
    static auto* cache = new std::list<SegModelCacheEntry>();
    return *cache;
}
#define g_seg_model_cache (seg_model_cache_storage())

// 取得正規化權重路徑鍵值；失敗時退回絕對路徑。
std::string seg_weights_path_key(const std::string& weights) {
    std::error_code ec;
    fs::path p = utf8_to_path(weights);
    fs::path c = fs::weakly_canonical(p, ec);
    if (ec)
        c = fs::absolute(p, ec);
    if (ec)
        c = p;
    std::string key = path_to_utf8(c.lexically_normal());
#ifdef _WIN32
    for (char& ch : key) {
        if (ch == '/') ch = '\\';
        ch = static_cast<char>(std::tolower(static_cast<unsigned char>(ch)));
    }
#endif
    return key;
}

// 讀取權重檔的修改時間與大小，作為判斷是否被重訓覆寫的依據。
bool seg_weights_stamp(const std::string& weights, long long& mtime_ticks, std::uintmax_t& file_size) {
    std::error_code ec;
    auto p = utf8_to_path(weights);
    auto t = fs::last_write_time(p, ec);
    if (ec) return false;
    auto sz = fs::file_size(p, ec);
    if (ec) return false;
    mtime_ticks = static_cast<long long>(t.time_since_epoch().count());
    file_size = sz;
    return true;
}

// 清除指定權重路徑的所有快取條目（呼叫端須已持有 g_seg_model_cache_mutex）。
void seg_model_cache_erase_path_locked(const std::string& path_key) {
    for (auto it = g_seg_model_cache.begin(); it != g_seg_model_cache.end();) {
        if (it->path_key == path_key)
            it = g_seg_model_cache.erase(it);
        else
            ++it;
    }
}

// 訓練成功寫出權重後主動失效同一路徑的常駐模型。
void seg_model_cache_invalidate(const std::string& weights) {
    if (weights.empty()) return;
    std::string key = seg_weights_path_key(weights);
    std::lock_guard<std::mutex> lock(g_seg_model_cache_mutex);
    seg_model_cache_erase_path_locked(key);
}

// 取得可推理的模型：快取命中時直接重用，未命中時建立並載入後放入快取。
// 回傳的模型已移到目標裝置並設為 eval()。呼叫端須已持有 g_seg_model_cache_mutex。
UNet seg_model_cache_acquire_locked(
    const std::string& weights,
    const std::string& key,
    bool stamped,
    long long mtime,
    std::uintmax_t size,
    const std::string& arch,
    const std::string& backbone_in,
    const std::string& channel_mode,
    int num_classes,
    const std::string& resolved_device,
    const torch::Device& device,
    bool want_fp16_in,
    double width_multiplier,
    bool& cache_hit) {
    cache_hit = false;
    const std::string backbone = normalize_backbone(backbone_in);
    const bool is_repvgg = is_repvgg_backbone(backbone);
    const bool want_conv_bn = is_repvgg ? vz_reparam::reparam_fusion_enabled() : vz_fusion::conv_bn_fusion_enabled();
    const bool want_reparam = is_repvgg && vz_reparam::reparam_fusion_enabled();
    // CPU 嚴格維持 float32，絕不啟用 FP16。
    const bool want_fp16 = want_fp16_in && device.is_cuda();

    int in_ch = input_channels_of(arch, channel_mode);
    int base_ch = base_channels_of(arch, backbone, width_multiplier);
    int dev_index = device.has_index() ? device.index() : -1;

    if (stamped) {
        for (auto it = g_seg_model_cache.begin(); it != g_seg_model_cache.end(); ++it) {
            if (it->path_key == key && it->mtime_ticks == mtime && it->file_size == size &&
                it->resolved_device == resolved_device && it->device_index == dev_index &&
                it->num_classes == num_classes && it->in_channels == in_ch && it->base_channels == base_ch &&
                it->arch == arch && it->backbone == backbone && it->channel_mode == channel_mode &&
                it->model && it->conv_bn_fused == want_conv_bn && it->reparam_fused == want_reparam &&
                it->is_fp16 == want_fp16) {
                g_seg_model_cache.splice(g_seg_model_cache.begin(), g_seg_model_cache, it);
                cache_hit = true;
                return g_seg_model_cache.front().model;
            }
        }
    }

    // 同一路徑若檔案時間戳已變動（重訓覆寫），清除過期條目；但允許同一權重同時常駐 FP32 與 FP16 或不同裝置條目。
    if (stamped) {
        for (auto it = g_seg_model_cache.begin(); it != g_seg_model_cache.end();) {
            if (it->path_key == key && (it->mtime_ticks != mtime || it->file_size != size))
                it = g_seg_model_cache.erase(it);
            else
                ++it;
        }
    }

    auto model = make_model(arch, channel_mode, num_classes, backbone, width_multiplier);
    load_module(model, weights, device);
    model->to(device);
    model->eval();
    // 推論專用：載入完成並 eval() 後、放入 LRU 快取前，依骨幹執行 Conv+BN 折疊或 RepVGG 多分支重參數化。
    const bool do_fuse = is_repvgg ? want_reparam : want_conv_bn;
    if (do_fuse) {
        torch::NoGradGuard no_grad;
        model->fuse_for_inference();
    }
    // 一次性於快取建置階段將權重與緩衝轉為目標精度（CUDA FP16 或 FP32），後續推理零轉型開銷。
    {
        torch::NoGradGuard no_grad;
        auto dtype = want_fp16 ? torch::kFloat16 : torch::kFloat32;
        for (auto& p : model->parameters()) {
            if (p.is_floating_point() && p.scalar_type() != dtype)
                p.set_data(p.to(dtype));
        }
        for (auto& b : model->buffers()) {
            if (b.is_floating_point() && b.scalar_type() != dtype)
                b.set_data(b.to(dtype));
        }
    }

    if (stamped) {
        SegModelCacheEntry e;
        e.path_key = key;
        e.mtime_ticks = mtime;
        e.file_size = size;
        e.resolved_device = resolved_device;
        e.device_index = dev_index;
        e.num_classes = num_classes;
        e.in_channels = in_ch;
        e.base_channels = base_ch;
        e.arch = arch;
        e.backbone = backbone;
        e.channel_mode = channel_mode;
        e.model = model;
        e.conv_bn_fused = want_conv_bn;
        e.reparam_fused = want_reparam;
        e.is_fp16 = want_fp16;
        g_seg_model_cache.push_front(std::move(e));
        while (g_seg_model_cache.size() > kSegModelCacheCapacity)
            g_seg_model_cache.pop_back();
    }
    return model;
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

// 跨平台一致的洗牌：std::shuffle 的實作由各家標準函式庫自訂，MSVC 與 libstdc++ 對同一個
// mt19937 種子會排出不同順序，導致同一個 Seed 在 Windows 與 Linux 的訓練結果不同。
// 這裡只用 mt19937 的原始 32 位元輸出做 Fisher-Yates，並以拒絕取樣避免偏差。
static uint32_t portable_bounded(std::mt19937& rng, uint32_t bound) {
    if (bound <= 1) return 0;
    const uint32_t limit = static_cast<uint32_t>(0x100000000ull - (0x100000000ull % bound));
    for (;;) {
        const uint32_t v = static_cast<uint32_t>(rng());
        if (limit == 0 || v < limit) return v % bound;
    }
}

static void portable_shuffle(std::vector<int>& v, std::mt19937& rng) {
    for (size_t i = v.size(); i > 1; --i) {
        const size_t j = portable_bounded(rng, static_cast<uint32_t>(i));
        std::swap(v[i - 1], v[j]);
    }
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
    std::vector<uint8_t> host = s.image;
    if (s.gpu_image.defined()) {
        auto cpu = s.gpu_image.to(torch::kCPU).contiguous();
        host.assign(cpu.data_ptr<uint8_t>(), cpu.data_ptr<uint8_t>() + cpu.numel());
    }
    std::vector<uint8_t> resized;
    resize_nn_u8(host, s.width, s.height, s.channels, resized, dw, dh);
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
    // permute 後步長不連續。訓練雖然會 stack，仍先收成連續 NCHW，避免 CUDA 版 LibTorch 的 CPU 核對小圖讀錯。
    return t.contiguous();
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

// ---------------------------------------------------------------------------
// 小缺陷複合損失（VZA-32）：加權 Focal 交叉熵 + 前景 Soft Dice
//
// 1) 加權 Focal 交叉熵（逐像素）：
//      L_focal(i) = - alpha_{y_i} * (1 - p_{y_i})^gamma * log(p_{y_i})
//    gamma = 2.0：容易分對的背景像素 (1 - p)^2 會被大幅壓低，
//    難分辨像素（缺陷邊界、細小鏽點、易誤報的金屬反光）保留較大梯度。
//    alpha_c 為類別權重，用來避免 99.5% 以上的背景像素淹沒前景：
//      以「整個訓練資料集」的有效像素類別頻率計算
//      alpha_c = clamp(sqrt(freq_背景 / freq_c), 1, 4)，背景固定為 1。
//    使用資料集層級（而非 batch 層級）頻率，讓每個 batch 的損失尺度一致。
//
// 2) 前景 Soft Dice（對每個前景類別 c = 1..C-1）：
//      Dice_c = (2 * sum_i m_i * p_{i,c} * y_{i,c} + s) / (sum_i m_i * p_{i,c} + sum_i m_i * y_{i,c} + s)
//      L_dice = 平均_c (1 - Dice_c)，s = 1.0
//    Dice 以重疊比例計算，與缺陷面積大小無關，因此極小缺陷不會被背景稀釋。
//    平滑項 s 讓「整批都是全 OK 無缺陷圖」時分母不為零；
//    此時若模型誤報，Dice 會下降而產生懲罰，若完全沒誤報則 L_dice = 0。
//
// 遮罩：m_i = valid_i * w_i
//    valid_i = 0 代表 ignore（不學習區）或標籤超出類別範圍，完全不計入梯度；
//    w_i 為 focus（重點學習區）加權 1 + hard_example_rate * 4，其餘為 1。
//
// 總損失：L = L_focal + lambda_dice * L_dice，lambda_dice = 1.0
// 全部以 float32 張量運算，CPU 與 CUDA 共用同一條路徑。
// ---------------------------------------------------------------------------
constexpr double kFocalGamma = 2.0;
constexpr double kDiceSmooth = 1.0;
constexpr double kDiceLambda = 1.0;
constexpr double kMaxForegroundClassWeight = 4.0;
constexpr double kBaseLearningRate = 1e-3;
constexpr double kMinLearningRateRatio = 0.05;

std::vector<double> count_class_pixels(const std::vector<Sample>& samples, int num_classes) {
    std::vector<double> counts(static_cast<size_t>(std::max(num_classes, 1)), 0.0);
    for (const auto& s : samples) {
        size_t n = s.label.size();
        for (size_t i = 0; i < n; ++i) {
            if (i < s.ignore.size() && s.ignore[i])
                continue;
            int c = static_cast<int>(s.label[i]);
            if (c >= 0 && c < num_classes)
                counts[static_cast<size_t>(c)] += 1.0;
        }
    }
    return counts;
}

double clamp_class_weight(double w) {
    if (!std::isfinite(w))
        return 1.0;
    return std::clamp(w, 0.0, 100.0);
}

// 舊版：背景固定 1，前景 alpha_c = clamp(sqrt(n_背景 / n_c), 1, 4)。
std::vector<float> compute_legacy_class_weights(const std::vector<double>& counts, int num_classes) {
    std::vector<float> alpha(static_cast<size_t>(std::max(num_classes, 1)), 1.f);
    double bg = counts.empty() ? 0.0 : counts[0];
    for (int c = 1; c < num_classes; ++c) {
        double fg = (c < static_cast<int>(counts.size())) ? counts[static_cast<size_t>(c)] : 0.0;
        if (fg > 0.0 && bg > 0.0) {
            double w = std::sqrt(bg / fg);
            alpha[static_cast<size_t>(c)] = static_cast<float>(std::clamp(w, 1.0, kMaxForegroundClassWeight));
        }
    }
    return alpha;
}

// 中位頻率：f_c = n_c / N，m = median({f_c | n_c > 0})，w_c = min(cap, m / f_c)。
std::vector<float> compute_median_frequency_weights(const std::vector<double>& counts, int num_classes, double cap) {
    std::vector<float> alpha(static_cast<size_t>(std::max(num_classes, 1)), 1.f);
    double total = 0.0;
    for (double v : counts) total += v;
    if (total <= 0.0)
        return alpha;
    std::vector<double> freqs;
    for (int c = 0; c < num_classes; ++c) {
        double nc = (c < static_cast<int>(counts.size())) ? counts[static_cast<size_t>(c)] : 0.0;
        if (nc > 0.0)
            freqs.push_back(nc / total);
    }
    if (freqs.empty())
        return alpha;
    std::sort(freqs.begin(), freqs.end());
    double median = (freqs.size() % 2 == 1)
        ? freqs[freqs.size() / 2]
        : 0.5 * (freqs[freqs.size() / 2 - 1] + freqs[freqs.size() / 2]);
    for (int c = 0; c < num_classes; ++c) {
        double nc = (c < static_cast<int>(counts.size())) ? counts[static_cast<size_t>(c)] : 0.0;
        if (nc <= 0.0) {
            alpha[static_cast<size_t>(c)] = 1.f;
            continue;
        }
        double w = median / (nc / total);
        alpha[static_cast<size_t>(c)] = static_cast<float>(std::min(cap, w));
    }
    return alpha;
}

// 反平方根：f_c = n_c / N，w_c = min(cap, 1 / sqrt(f_c))。
std::vector<float> compute_inverse_sqrt_weights(const std::vector<double>& counts, int num_classes, double cap) {
    std::vector<float> alpha(static_cast<size_t>(std::max(num_classes, 1)), 1.f);
    double total = 0.0;
    for (double v : counts) total += v;
    if (total <= 0.0)
        return alpha;
    for (int c = 0; c < num_classes; ++c) {
        double nc = (c < static_cast<int>(counts.size())) ? counts[static_cast<size_t>(c)] : 0.0;
        if (nc <= 0.0) {
            alpha[static_cast<size_t>(c)] = 1.f;
            continue;
        }
        double w = 1.0 / std::sqrt(nc / total);
        alpha[static_cast<size_t>(c)] = static_cast<float>(std::min(cap, w));
    }
    return alpha;
}

std::vector<float> resolve_class_weights(const TrainConfig& cfg, const std::vector<Sample>& samples) {
    auto counts = count_class_pixels(samples, cfg.num_classes);
    if (cfg.class_weight_mode == "manual") {
        std::vector<float> alpha(static_cast<size_t>(std::max(cfg.num_classes, 1)), 1.f);
        for (int c = 0; c < cfg.num_classes; ++c) {
            double w = (c < static_cast<int>(cfg.class_weights.size())) ? cfg.class_weights[static_cast<size_t>(c)] : 1.0;
            alpha[static_cast<size_t>(c)] = static_cast<float>(clamp_class_weight(w));
        }
        return alpha;
    }
    if (cfg.class_weight_mode == "median_frequency")
        return compute_median_frequency_weights(counts, cfg.num_classes, cfg.class_weight_cap);
    if (cfg.class_weight_mode == "inverse_sqrt")
        return compute_inverse_sqrt_weights(counts, cfg.num_classes, cfg.class_weight_cap);
    return compute_legacy_class_weights(counts, cfg.num_classes);
}

std::vector<float> resolve_focal_alphas(const TrainConfig& cfg, const std::vector<float>& class_weights) {
    std::vector<float> alpha = class_weights;
    if (cfg.focal_alphas.empty())
        return alpha;
    for (int c = 0; c < cfg.num_classes && c < static_cast<int>(alpha.size()); ++c) {
        if (c < static_cast<int>(cfg.focal_alphas.size()))
            alpha[static_cast<size_t>(c)] = static_cast<float>(clamp_class_weight(cfg.focal_alphas[static_cast<size_t>(c)]));
    }
    return alpha;
}

torch::Tensor small_defect_loss(
    const torch::Tensor& logits,
    const torch::Tensor& target,
    const torch::Tensor& wmap,
    const torch::Tensor& class_alpha,
    int num_classes,
    const TrainConfig& cfg,
    const torch::Tensor& focal_alpha = torch::Tensor()) {
    auto focal_w = (focal_alpha.defined() && focal_alpha.numel() > 0) ? focal_alpha : class_alpha;
    auto logp = torch::nn::functional::log_softmax(logits.to(torch::kFloat32), 1);
    auto probs = logp.exp();
    auto in_range = torch::logical_and(target >= 0, target < num_classes);
    auto valid = torch::logical_and(target != kIgnoreIndex, in_range).to(torch::kFloat32);
    auto safe_target = torch::where(in_range, target, torch::zeros_like(target));
    auto idx = safe_target.unsqueeze(1);
    auto log_pt = logp.gather(1, idx).squeeze(1);
    auto pt = probs.gather(1, idx).squeeze(1).clamp(0.0, 1.0);
    auto alpha_t = class_alpha.index_select(0, safe_target.reshape({-1})).reshape(safe_target.sizes());
    auto focal_t = focal_w.index_select(0, safe_target.reshape({-1})).reshape(safe_target.sizes());
    double gamma = std::isfinite(cfg.focal_gamma) ? std::clamp(cfg.focal_gamma, 0.0, 8.0) : kFocalGamma;
    auto focal = -(1.0 - pt).pow(gamma) * log_pt * focal_t;
    auto ce = -log_pt * alpha_t;
    auto mask = wmap * valid;

    // P1-1：像素級困難樣本挖掘（OHEM），只作用於加權 Focal 交叉熵。
    // 有效（非 ignore、標籤在範圍內）前景像素 target > 0 一律 100% 保留；
    // 背景像素 target == 0 依該像素 Focal CE 損失由大到小排序，
    // 只保留前 max(1, ceil(bg_count * ohemTopKRatio)) 個困難背景像素。
    // focus 權重仍由 mask = wmap * valid 保留。
    auto focal_mask = mask;
    if (cfg.use_pixel_ohem) {
        torch::NoGradGuard no_grad;
        auto valid_b = valid > 0.5;
        auto is_fg = torch::logical_and(valid_b, safe_target > 0);
        auto is_bg = torch::logical_and(valid_b, safe_target == 0);
        auto keep = is_fg.to(torch::kFloat32).contiguous();
        auto bg_idx = torch::nonzero(is_bg.reshape({-1})).reshape({-1});
        int64_t bg_count = bg_idx.numel();
        if (bg_count > 0) {
            double ratio = std::isfinite(cfg.ohem_top_k_ratio) ? cfg.ohem_top_k_ratio : 0.25;
            ratio = std::clamp(ratio, 0.05, 1.0);
            int64_t k = std::max<int64_t>(1, static_cast<int64_t>(std::ceil(static_cast<double>(bg_count) * ratio - 1e-9)));
            k = std::min(k, bg_count);
            if (k < bg_count) {
                auto src_loss = (cfg.loss_mode == "ce" || cfg.loss_mode == "ce_dice") ? ce : focal;
                auto bg_losses = src_loss.detach().reshape({-1}).index_select(0, bg_idx);
                // 防呆：排序前把非有限值換成有限值，避免 topk 受 NaN 影響
                bg_losses = torch::nan_to_num(bg_losses, -1.0e30, 1.0e30, -1.0e30);
                auto top = std::get<1>(bg_losses.topk(k, 0, true, false));
                auto chosen = bg_idx.index_select(0, top);
                keep.reshape({-1}).index_fill_(0, chosen, 1.0f);
            } else {
                keep = torch::logical_or(is_fg, is_bg).to(torch::kFloat32);
            }
        }
        focal_mask = mask * keep;
    }
    auto denom = focal_mask.sum().clamp_min(1.0);
    auto focal_loss = (focal * focal_mask).sum() / denom;
    auto ce_loss = (ce * focal_mask).sum() / denom;

    const bool legacy_combo = (cfg.loss_mode == "focal_dice" || cfg.loss_mode == "focal_tversky" || cfg.loss_mode.empty());
    const bool use_weighted_dice = !legacy_combo;
    const int dice_begin = use_weighted_dice ? 0 : 1;

    // 區域重疊損失：舊版只平均前景 Soft Dice／Tversky；新 Dice 模式對每個類別（含背景）加權。
    torch::Tensor dice_loss = torch::zeros({}, focal_loss.options());
    double dice_weight_sum = 0.0;
    int dice_classes = 0;
    for (int c = dice_begin; c < num_classes; ++c) {
        auto p_c = probs.select(1, c);
        auto y_c = (safe_target == c).to(torch::kFloat32);
        auto m_c = mask;
        torch::Tensor term;
        if (cfg.use_focal_tversky) {
            // Soft Tversky：TP = sum(p*g)、FP = sum(p*(1-g))、FN = sum((1-p)*g)
            // Tversky_c = (TP + s) / (TP + alpha * FP + beta * FN + s)
            // beta > alpha 時漏檢（FN）懲罰較重，可偏向提高召回。
            auto tp = (p_c * y_c * m_c).sum();
            auto fp = (p_c * (1.0 - y_c) * m_c).sum();
            auto fn = ((1.0 - p_c) * y_c * m_c).sum();
            auto tv = (tp + kDiceSmooth) / (tp + cfg.tversky_alpha * fp + cfg.tversky_beta * fn + kDiceSmooth);
            term = 1.0 - tv;
        } else {
            auto inter = (p_c * y_c * m_c).sum();
            auto card = (p_c * m_c).sum() + (y_c * m_c).sum();
            auto dice = (2.0 * inter + kDiceSmooth) / (card + kDiceSmooth);
            term = 1.0 - dice;
        }
        double w = 1.0;
        if (use_weighted_dice && c < class_alpha.size(0))
            w = std::max(0.0, class_alpha[c].item<double>());
        dice_loss = dice_loss + term * w;
        dice_weight_sum += w;
        ++dice_classes;
    }
    if (use_weighted_dice) {
        if (dice_weight_sum > 0.0)
            dice_loss = dice_loss / dice_weight_sum;
    } else if (dice_classes > 0) {
        dice_loss = dice_loss / static_cast<double>(dice_classes);
    }

    torch::Tensor total;
    if (cfg.loss_mode == "ce")
        total = ce_loss;
    else if (cfg.loss_mode == "focal")
        total = focal_loss;
    else if (cfg.loss_mode == "dice")
        total = dice_loss;
    else if (cfg.loss_mode == "ce_dice")
        total = (1.0 - cfg.dice_mix) * ce_loss + cfg.dice_mix * dice_loss;
    else if (cfg.loss_mode == "focal_dice_mix")
        total = (1.0 - cfg.dice_mix) * focal_loss + cfg.dice_mix * dice_loss;
    else
        total = focal_loss + kDiceLambda * dice_loss;
    // 非有限損失不可改寫成 0：那會讓反向傳播沒有梯度，訓練看似成功但少數類完全學不到。
    return total;
}

// P1-1：損失設定的 JSON 片段（寫入 model-meta.json、resume-meta.json 與訓練回傳 JSON）
std::string json_float_array(const std::vector<float>& values) {
    std::ostringstream os;
    os << "[";
    for (size_t i = 0; i < values.size(); ++i) {
        if (i) os << ",";
        os << values[i];
    }
    os << "]";
    return os.str();
}

std::string loss_settings_json_fields(const TrainConfig& cfg) {
    std::ostringstream os;
    os << ",\"lossMode\":\"" << json_escape(cfg.loss_mode.empty() ? "focal_dice" : cfg.loss_mode) << "\""
       << ",\"tverskyAlpha\":" << cfg.tversky_alpha
       << ",\"tverskyBeta\":" << cfg.tversky_beta
       << ",\"usePixelOhem\":" << (cfg.use_pixel_ohem ? "true" : "false")
       << ",\"ohemTopKRatio\":" << cfg.ohem_top_k_ratio
       << ",\"classWeightMode\":\"" << json_escape(cfg.class_weight_mode) << "\""
       << ",\"focalGamma\":" << cfg.focal_gamma
       << ",\"classWeightCap\":" << cfg.class_weight_cap
       << ",\"diceMix\":" << cfg.dice_mix;
    return os.str();
}

std::string loss_settings_json_fields(const TrainConfig& cfg, const std::vector<float>& class_weights, const std::vector<float>& focal_alphas) {
    std::ostringstream os;
    os << loss_settings_json_fields(cfg)
       << ",\"classWeights\":" << json_float_array(class_weights)
       << ",\"focalAlphas\":" << json_float_array(focal_alphas);
    return os.str();
}

// 餘弦退火學習率（支援可選線性暖身與自訂最低學習率比例）：
// - Constant 模式：全程維持 base_lr。
// - CosineAnnealing 模式：
//   effective_warmup = clamp(warmup_epochs, 0, max(0, horizon - 1))
//   暖身期（1 <= epoch <= effective_warmup）：從 min_lr 線性遞增至接近 base_lr，第 effective_warmup + 1 輪達峰值 base_lr；
//   退火期（epoch >= effective_warmup + 1）：lr(e) = min_lr + 0.5 * (base_lr - min_lr) * (1 + cos(pi * t))，超過 horizon 後維持 min_lr。
double scheduled_lr(
    int epoch,
    int horizon,
    double base_lr = kBaseLearningRate,
    const std::string& mode = "cosine_annealing",
    int warmup_epochs = 0,
    double min_lr_ratio = kMinLearningRateRatio) {
    if (mode == "constant")
        return base_lr;
    const double clamped_ratio = std::clamp(min_lr_ratio, 0.0, 1.0);
    const double min_lr = base_lr * clamped_ratio;
    if (horizon <= 1)
        return base_lr;
    const int effective_warmup = std::clamp(warmup_epochs, 0, std::max(0, horizon - 1));
    if (effective_warmup > 0 && epoch <= effective_warmup) {
        const double frac = static_cast<double>(std::max(1, epoch)) / static_cast<double>(effective_warmup + 1);
        return min_lr + (base_lr - min_lr) * frac;
    }
    const int decay_start = effective_warmup + 1;
    const int decay_span = horizon - decay_start;
    if (decay_span <= 0)
        return base_lr;
    double t = static_cast<double>(epoch - decay_start) / static_cast<double>(decay_span);
    t = std::clamp(t, 0.0, 1.0);
    constexpr double kPi = 3.14159265358979323846;
    return min_lr + 0.5 * (base_lr - min_lr) * (1.0 + std::cos(kPi * t));
}

void set_optimizer_lr(torch::optim::Adam& optimizer, double lr) {
    for (auto& group : optimizer.param_groups())
        group.options().set_lr(lr);
}

struct PixelMetricCounts {
    int64_t tp = 0;
    int64_t fp = 0;
    int64_t fn = 0;
};

struct PixelMetricResult {
    PixelMetricCounts counts;
    bool recall_available = false;
    bool precision_available = false;
    double recall = 0.0;
    double precision = 0.0;
    std::string recall_reason;
    std::string precision_reason;
};

void accumulate_pixel_metrics(
    const torch::Tensor& pred,
    const torch::Tensor& target,
    PixelMetricCounts& counts) {
    auto p = pred.to(torch::kCPU).contiguous();
    auto t = target.to(torch::kCPU).contiguous();
    auto pa = p.accessor<int64_t, 3>();
    auto ta = t.accessor<int64_t, 3>();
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
                    ++counts.tp;
                else {
                    if (prd)
                        ++counts.fp;
                    if (gtd)
                        ++counts.fn;
                }
            }
        }
    }
}

PixelMetricResult finalize_pixel_metrics(const PixelMetricCounts& counts) {
    PixelMetricResult out;
    out.counts = counts;
    // 分母為 0 時不可假裝成 0 或 1，改標示無法計算。
    if (counts.tp + counts.fn > 0) {
        out.recall_available = true;
        out.recall = static_cast<double>(counts.tp) / static_cast<double>(counts.tp + counts.fn);
    } else {
        out.recall_reason = "標註中沒有前景像素，召回率無法計算";
    }
    if (counts.tp + counts.fp > 0) {
        out.precision_available = true;
        out.precision = static_cast<double>(counts.tp) / static_cast<double>(counts.tp + counts.fp);
    } else {
        out.precision_reason = "模型沒有預測出任何前景像素，精確率無法計算";
    }
    return out;
}

void write_pixel_metric_fields(std::ostream& os, const PixelMetricResult& m, bool validation) {
    const char* recall = validation ? "valPixelRecall" : "pixelRecall";
    const char* precision = validation ? "valPixelPrecision" : "pixelPrecision";
    const char* recall_ok = validation ? "valPixelRecallAvailable" : "pixelRecallAvailable";
    const char* precision_ok = validation ? "valPixelPrecisionAvailable" : "pixelPrecisionAvailable";
    const char* recall_reason = validation ? "valPixelRecallUnavailableReason" : "pixelRecallUnavailableReason";
    const char* precision_reason = validation ? "valPixelPrecisionUnavailableReason" : "pixelPrecisionUnavailableReason";
    os << ",\"" << recall_ok << "\":" << (m.recall_available ? "true" : "false")
       << ",\"" << precision_ok << "\":" << (m.precision_available ? "true" : "false");
    if (m.recall_available)
        os << ",\"" << recall << "\":" << m.recall;
    else
        os << ",\"" << recall << "\":null,\"" << recall_reason << "\":\""
           << json_escape(m.recall_reason) << "\"";
    if (m.precision_available)
        os << ",\"" << precision << "\":" << m.precision;
    else
        os << ",\"" << precision << "\":null,\"" << precision_reason << "\":\""
           << json_escape(m.precision_reason) << "\"";
}

void compute_pixel_metrics(
    const torch::Tensor& pred,
    const torch::Tensor& target,
    double& recall,
    double& precision) {
    PixelMetricCounts counts;
    accumulate_pixel_metrics(pred, target, counts);
    auto m = finalize_pixel_metrics(counts);
    recall = m.recall_available ? m.recall : std::numeric_limits<double>::quiet_NaN();
    precision = m.precision_available ? m.precision : std::numeric_limits<double>::quiet_NaN();
}

std::string torch_version_text() {
#ifdef TORCH_VERSION
    return TORCH_VERSION;
#else
    return "LibTorch-C++";
#endif
}

}  // namespace

void release_seg_infer_cache(const std::string& weights) {
    seg_model_cache_invalidate(weights);
}

int count_seg_infer_cache() {
    std::lock_guard<std::mutex> lock(g_seg_model_cache_mutex);
    return static_cast<int>(g_seg_model_cache.size());
}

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
       << "\"supportsPatchCore\":true,"
       << "\"supportsEfficientAd\":true,"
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
    // 探測會初始化 CUDA。結束前把主機浮點模式恢復成 IEEE，避免後續強制 CPU 訓練吃到 FTZ／DAZ。
    restore_cpu_ieee_fp_mode();
    return r;
}

// 在建構模型（權重初始化）之前固定 LibTorch 亂數種子，確保相同 Seed 的權重初始化可重現。
// 本檔自帶裝置判斷（匿名命名空間），因此在此提供同等的種子設定；CUDA 只在確認可用時才設定，沒有 nvcuda.dll 也不會崩潰。
struct ValidationMetrics {
    double loss = 0.0;
    double dice = 0.0;
    // 沒有前景重疊可計算時不可記成 1.0。
    bool dice_available = false;
    PixelMetricResult pixels;
    bool completed = true; // 驗證途中收到停止要求時為 false，呼叫端不可採用不完整的驗證指標。
};

// 在 torch::NoGradGuard + eval() 下對驗證集做無隨機增強評估，回傳加權平均損失與前景 Dice。
ValidationMetrics evaluate_validation(
    UNet& eval_model,
    const std::vector<Sample>& val_samples,
    const TrainConfig& cfg,
    const torch::Tensor& class_alpha,
    const torch::Device& device,
    bool restore_train_mode,
    volatile int* stop_flag = nullptr,
    const torch::Tensor& focal_alpha = torch::Tensor()) {
    ValidationMetrics out;
    if (val_samples.empty()) return out;
    torch::NoGradGuard no_grad;
    eval_model->eval();
    double weighted_loss_sum = 0.0;
    int64_t total_samples = 0;
    int64_t tp = 0, fp = 0, fn = 0;

    bool validation_stopped = false;
    for (size_t begin = 0; begin < val_samples.size(); begin += static_cast<size_t>(cfg.batch_size)) {
        if (stop_flag && *stop_flag) {
            validation_stopped = true;
            break;
        }
        size_t end = std::min(val_samples.size(), begin + static_cast<size_t>(cfg.batch_size));
        int bs = static_cast<int>(end - begin);
        std::vector<torch::Tensor> xs;
        xs.reserve(bs);
        auto labels = torch::empty({bs, cfg.input_h, cfg.input_w}, torch::kInt64);
        auto weights = torch::empty({bs, cfg.input_h, cfg.input_w}, torch::kFloat32);
        auto lab_a = labels.accessor<int64_t, 3>();
        auto w_a = weights.accessor<float, 3>();
        for (int b = 0; b < bs; ++b) {
            const Sample& s = val_samples[begin + b];
            xs.push_back(sample_to_input(s, cfg.architecture, cfg.input_w, cfg.input_h));
            std::vector<int64_t> lab(static_cast<size_t>(cfg.input_w * cfg.input_h));
            std::vector<float> ww(static_cast<size_t>(cfg.input_w * cfg.input_h));
            fill_targets(s, cfg.input_w, cfg.input_h, lab.data(), ww.data(), 0.0);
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
        auto logits = eval_model->forward(input);
        auto loss = small_defect_loss(logits, target, wmap, class_alpha, cfg.num_classes, cfg, focal_alpha);
        weighted_loss_sum += loss.item<double>() * static_cast<double>(bs);
        total_samples += bs;

        auto pred = logits.argmax(1);
        auto valid = target.ne(kIgnoreIndex);
        auto pred_fg = pred.gt(0).logical_and(valid);
        auto tgt_fg = target.gt(0).logical_and(valid);
        tp += pred_fg.logical_and(tgt_fg).sum().item<int64_t>();
        fp += pred_fg.logical_and(tgt_fg.logical_not()).sum().item<int64_t>();
        fn += pred_fg.logical_not().logical_and(tgt_fg).sum().item<int64_t>();
    }

    if (restore_train_mode)
        eval_model->train();

    out.completed = !validation_stopped;
    out.loss = total_samples > 0 ? weighted_loss_sum / static_cast<double>(total_samples) : 0.0;
    int64_t denom = 2 * tp + fp + fn;
    // 分母為 0（沒有前景標註也沒有前景預測）時，Dice 不能記成 1.0。
    out.dice_available = denom > 0;
    out.dice = out.dice_available ? (2.0 * static_cast<double>(tp)) / static_cast<double>(denom) : 0.0;
    PixelMetricCounts counts;
    counts.tp = tp;
    counts.fp = fp;
    counts.fn = fn;
    out.pixels = finalize_pixel_metrics(counts);
    return out;
}

static void apply_training_seed(uint64_t seed, bool seed_cuda) {
    torch::manual_seed(seed);
#if VZ_LIBTORCH_HAS_CUDA
    // 強制 CPU 時不要為了 CUDA 種子再次初始化顯示卡，否則剛恢復的 IEEE MXCSR 可能又被改掉。
    if (seed_cuda && cuda_available_safe())
        torch::cuda::manual_seed_all(seed);
#endif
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
    if (is_yolo_seg_architecture(cfgj.get_string("architecture", "SmallDefect"))) {
        return train_yolo_seg(config_json, samples_json, output_dir, stop_flag, progress, user);
    }
    if (is_rfdetr_seg_architecture(cfgj.get_string("architecture", "SmallDefect"))) {
        return train_rfdetr_seg(config_json, samples_json, output_dir, stop_flag, progress, user);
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

    std::vector<Sample> val_samples;
    if (smpj.has("validationSamples") && smpj.get("validationSamples").type == Json::Type::Array) {
        for (const auto& item : smpj.get("validationSamples").a) {
            Sample s;
            if (!load_sample(item, s, err)) {
                result.code = 1;
                result.error = "驗證樣本載入失敗：" + err;
                return result;
            }
            if (cfg.channel_mode == "Gray" || cfg.channel_mode == "Grayscale")
                to_gray(s);
            if (cfg.architecture == "Contrast" && !s.has_ref) {
                result.code = 1;
                result.error = "對比模型需要雙圖參考。驗證樣本只有單圖，已拒絕訓練。";
                return result;
            }
            val_samples.push_back(std::move(s));
        }
    }

    try {
        fs::create_directories(utf8_to_path(output_dir));
        auto choice = resolve_device(cfg.device_mode, cfg.prefer_cuda, false, cfg.cpu_threads);
        if (!choice.ok) {
            result.code = 1;
            result.error = choice.error;
            return result;
        }
        if (!choice.use_cuda)
            restore_cpu_ieee_fp_mode();
        int prev_aten_threads = 0;
        bool restore_aten_threads = false;
        if (!choice.use_cuda && choice.cpu_threads > 0) {
            try {
                prev_aten_threads = at::get_num_threads();
                if (prev_aten_threads != choice.cpu_threads) {
                    at::set_num_threads(choice.cpu_threads);
                    restore_aten_threads = true;
                }
            } catch (...) {
                restore_aten_threads = false;
            }
        }
        struct AtenRestore {
            int prev = 0;
            bool active = false;
            ~AtenRestore() {
                if (!active || prev <= 0) return;
                try { at::set_num_threads(prev); } catch (...) {}
            }
        } aten_restore{prev_aten_threads, restore_aten_threads};
        auto device = choice.device;
        if (cfg.keep_uint8_on_gpu) {
            if (!device.is_cuda()) {
                // 選項開啟但目前不是 CUDA，資料維持主記憶體。
            } else {
                try {
                    for (auto& s : samples) {
                        s.gpu_image = torch::from_blob(s.image.data(), {s.height, s.width, s.channels}, torch::kUInt8)
                                          .clone()
                                          .to(device);
                    }
                    for (auto& s : val_samples) {
                        s.gpu_image = torch::from_blob(s.image.data(), {s.height, s.width, s.channels}, torch::kUInt8)
                                          .clone()
                                          .to(device);
                    }
                } catch (const std::exception&) {
                    for (auto& s : samples)
                        s.gpu_image = torch::Tensor();
                    for (auto& s : val_samples)
                        s.gpu_image = torch::Tensor();
                }
            }
        }
        // 先決定本次訓練的亂數種子，並在建構模型（權重初始化）之前固定 LibTorch 亂數產生器，
        // 確保相同 Seed 的權重初始化可重現；此種子同時沿用給下方資料增強／洗牌的 std::mt19937。
        unsigned seed = cfg.seed != 0 ? static_cast<unsigned>(cfg.seed) : std::random_device{}();
        if ((cfg.resume || cfg.train_mode == "Incremental") && !cfg.backbone_specified) {
            auto existing_backbone = read_backbone_from_meta(utf8_to_path(output_dir) / "model-meta.json");
            if (!existing_backbone.empty())
                cfg.backbone = existing_backbone;
        }
        apply_training_seed(static_cast<uint64_t>(seed), choice.use_cuda);
        if (!choice.use_cuda)
            restore_cpu_ieee_fp_mode();
        if (gpufix_diag_enabled()) {
            gpufix_diag("segTrain resolved=" + choice.resolved +
                        " cpuThreads=" + std::to_string(choice.cpu_threads) +
                        " atenThreads=" + std::to_string(at::get_num_threads()) +
                        " ompThreads=" + std::to_string(cpu_share_this_thread_threads()) +
                        " " + cpu_ieee_fp_mode_text());
        }
        auto model = make_model(cfg.architecture, cfg.channel_mode, cfg.num_classes, cfg.backbone, cfg.width_multiplier);
        std::string weights_out = cfg.weights_out.empty() ? path_to_utf8(utf8_to_path(output_dir) / "model.vzseg.pt") : cfg.weights_out;
        std::string optim_out = cfg.optimizer_out.empty() ? path_to_utf8(utf8_to_path(output_dir) / "optim.vzseg.pt") : cfg.optimizer_out;
        std::string last_out = path_to_utf8(utf8_to_path(output_dir) / "model.vzseg.last.pt");
        std::string ema_out = path_to_utf8(utf8_to_path(output_dir) / "model.vzseg.ema.pt");
        std::string best_out = path_to_utf8(utf8_to_path(output_dir) / "model.vzseg.best.pt");
        int completed_before = 0;
        int start_epoch = 1;
        ResumeExtraState prev_extra;
        PartialLoadReport partial_report;
        if (cfg.resume || cfg.train_mode == "Incremental") {
            std::string src = cfg.weights_in.empty() ? weights_out : cfg.weights_in;
            if (!fs::exists(utf8_to_path(src))) {
                result.code = 1;
                result.error = (cfg.resume ? "續訓找不到分割既有權重：" : "增量訓練找不到既有權重：") + src;
                return result;
            }
            // 續訓時優先載入「最後一輪主模型權重（model.vzseg.last.pt）」以與優化器動量對齊；
            // 若是舊版檢查點沒有 last.pt，則優雅退回載入 model.vzseg.pt。
            std::string model_load_src = (cfg.resume && fs::exists(utf8_to_path(last_out))) ? last_out : src;
            if (cfg.resume) {
                load_module(model, model_load_src, device);
            } else {
                partial_report = load_pretrained_unet(model, cfg, model_load_src, device);
            }
            if (cfg.resume) {
                if (!fs::exists(utf8_to_path(optim_out))) {
                    result.code = 1;
                    result.error = "續訓找不到分割優化器狀態：" + optim_out;
                    return result;
                }
                completed_before = read_completed_epochs(output_dir);
                start_epoch = completed_before + 1;
                prev_extra = read_resume_extra(output_dir);
            }
        }
        model->to(device);
        model->train();
        torch::optim::Adam optimizer(model->parameters(), torch::optim::AdamOptions(cfg.learning_rate));
        if (cfg.resume && fs::exists(utf8_to_path(optim_out)))
            load_optimizer(optimizer, optim_out);

        // P0-5：建立 EMA 權重影本與最佳驗證權重快照（主模型已初始化完畢，不干擾主模型種子初始化）。
        UNet ema_model{nullptr};
        int64_t ema_steps = 0;
        if (cfg.use_ema) {
            ema_model = make_model(cfg.architecture, cfg.channel_mode, cfg.num_classes, cfg.backbone, cfg.width_multiplier);
            if (cfg.resume && fs::exists(utf8_to_path(ema_out))) {
                load_module(ema_model, ema_out, device);
                ema_steps = prev_extra.ema_steps;
            } else {
                copy_module_state(ema_model, model, device);
                ema_steps = 0;
            }
            ema_model->eval();
        }

        UNet best_model{nullptr};
        bool has_best = false;
        int best_epoch = 0;
        double best_val_loss = std::numeric_limits<double>::infinity();
        double best_val_dice = 0.0;
        std::string best_source = cfg.use_ema ? "ema" : "raw";
        if (!val_samples.empty()) {
            best_model = make_model(cfg.architecture, cfg.channel_mode, cfg.num_classes, cfg.backbone, cfg.width_multiplier);
            best_model->to(torch::kCPU);
            best_model->eval();
            // 續訓時恢復先前最佳驗證狀態，避免後續輪次未超越時覆蓋掉較佳權重。
            if (cfg.resume && cfg.keep_best_val && prev_extra.has_best_val) {
                std::string best_src = fs::exists(utf8_to_path(best_out)) ? best_out : weights_out;
                if (fs::exists(utf8_to_path(best_src))) {
                    load_module(best_model, best_src, torch::kCPU);
                    has_best = true;
                    best_epoch = prev_extra.best_epoch > 0 ? prev_extra.best_epoch : completed_before;
                    best_val_loss = prev_extra.best_val_loss;
                    best_val_dice = prev_extra.best_val_dice;
                    best_source = prev_extra.best_source.empty() ? (cfg.use_ema ? "ema" : "raw") : prev_extra.best_source;
                }
            }
        }

        // 小缺陷類別權重（資料集層級頻率）
        auto resolved_weights = resolve_class_weights(cfg, samples);
        auto resolved_focal = resolve_focal_alphas(cfg, resolved_weights);
        auto class_alpha_cpu = torch::tensor(resolved_weights, torch::kFloat32);
        auto class_alpha = class_alpha_cpu.to(device);
        auto focal_alpha_cpu = torch::tensor(resolved_focal, torch::kFloat32);
        auto focal_alpha = focal_alpha_cpu.to(device);

        std::mt19937 rng{seed};
        std::vector<int> order(samples.size());
        for (size_t i = 0; i < order.size(); ++i)
            order[i] = static_cast<int>(i);

        auto t0 = std::chrono::steady_clock::now();
        std::vector<double> epoch_ms;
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

        // 餘弦退火的排程長度（horizon）：
        // - 一般訓練：horizon = 本次目標輪數。
        // - 續訓：沿用前一次的目標輪數，讓學習率延續原本的衰減曲線；
        //   若續訓超過前一次目標輪數，學習率維持在 min_lr，不會跳回較大的學習率破壞已收斂的權重。
        if (cfg.resume) {
            if (!cfg.lr_schedule_specified && !prev_extra.lr_schedule_mode.empty())
                cfg.lr_schedule_mode = prev_extra.lr_schedule_mode;
            if (!cfg.warmup_specified && prev_extra.has_warmup_epochs)
                cfg.warmup_epochs = prev_extra.warmup_epochs;
            if (!cfg.min_lr_ratio_specified && prev_extra.has_min_lr_ratio)
                cfg.min_lr_ratio = prev_extra.min_lr_ratio;
        }
        int lr_horizon = target;
        if (cfg.resume) {
            int prev_target = read_target_epochs(output_dir);
            if (prev_target > 0)
                lr_horizon = prev_target;
        }
        double last_lr = cfg.learning_rate;

        for (int epoch = start_epoch; epoch <= target; ++epoch) {
            if (stop_flag && *stop_flag) {
                break;
            }
            auto e0 = std::chrono::steady_clock::now();
            // 每個 epoch 依全域輪次更新學習率（續訓載入的優化器狀態只保留動量，學習率由此排程決定）。
            last_lr = scheduled_lr(epoch, lr_horizon, cfg.learning_rate, cfg.lr_schedule_mode, cfg.warmup_epochs, cfg.min_lr_ratio);
            set_optimizer_lr(optimizer, last_lr);
            // 每個 epoch 重新從原始樣本順序開始；否則難例採樣加入的額外樣本會逐輪累積，
            // 輪數一多 order 會呈指數成長，造成訓練看似卡住（VZA-32 回歸測試發現）。
            order.resize(samples.size());
            for (size_t i = 0; i < order.size(); ++i)
                order[i] = static_cast<int>(i);
            portable_shuffle(order, rng);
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
            PixelMetricCounts epoch_counts;
            torch::Tensor last_pred, last_target;
            std::vector<int64_t> epoch_inter(static_cast<size_t>(cfg.num_classes), 0);
            std::vector<int64_t> epoch_union(static_cast<size_t>(cfg.num_classes), 0);
            std::vector<int64_t> epoch_count(static_cast<size_t>(cfg.num_classes), 0);
            std::vector<double> epoch_ce(static_cast<size_t>(cfg.num_classes), 0.0);
            const size_t batches_in_epoch = (order.size() + static_cast<size_t>(cfg.batch_size) - 1) / static_cast<size_t>(cfg.batch_size);
            size_t batch_index = 0;
            bool stopped_mid_epoch = false;
            const int target_epochs_for_progress = target; // 迴圈內 target 會被標註張量遮蔽，先保存總輪數。
            for (size_t begin = 0; begin < order.size(); begin += static_cast<size_t>(cfg.batch_size)) {
                if (stop_flag && *stop_flag) {
                    // 在 batch 邊界停止：本輪尚未完整跑完，不可視為完整檢查點。
                    stopped_mid_epoch = true;
                    break;
                }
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
                auto input = torch::stack(xs).to(device).contiguous();
                auto target = labels.to(device);
                auto wmap = weights.to(device);
                optimizer.zero_grad();
                auto logits = model->forward(input);
                // 小缺陷複合損失：加權 Focal 交叉熵 + 前景 Soft Dice（ignore 排除、focus 加權）
                auto loss = small_defect_loss(logits, target, wmap, class_alpha, cfg.num_classes, cfg, focal_alpha);
                const double loss_value = loss.item<double>();
                if (!std::isfinite(loss_value)) {
                    result.code = 3;
                    result.error = "分割訓練損失出現非有限值，已停止，避免權重不再更新。";
                    return result;
                }
                loss.backward();
                optimizer.step();
                if (cfg.use_ema && !ema_model.is_empty()) {
                    ++ema_steps;
                    update_ema_module(ema_model, model, cfg.ema_decay, ema_steps);
                }
                loss_sum += loss.item<double>();
                ++steps;
                // 整輪所有批次都累計，避免只拿最後一個 batch 又在分母為 0 時填 0／1。
                accumulate_pixel_metrics(logits.argmax(1), target, epoch_counts);
                last_pred = logits.argmax(1);
                last_target = target;
                {
                    torch::NoGradGuard no_grad;
                    auto logp = torch::nn::functional::log_softmax(logits.to(torch::kFloat32), 1).to(torch::kCPU);
                    auto pred_cpu = last_pred.to(torch::kCPU).contiguous();
                    auto tgt_cpu = last_target.to(torch::kCPU).contiguous();
                    auto pa = pred_cpu.accessor<int64_t, 3>();
                    auto ta = tgt_cpu.accessor<int64_t, 3>();
                    auto la = logp.accessor<float, 4>();
                    for (int n = 0; n < pred_cpu.size(0); ++n) {
                        for (int y = 0; y < pred_cpu.size(1); ++y) {
                            for (int x = 0; x < pred_cpu.size(2); ++x) {
                                int64_t gt = ta[n][y][x];
                                if (gt == kIgnoreIndex || gt < 0 || gt >= cfg.num_classes)
                                    continue;
                                int64_t pr = pa[n][y][x];
                                epoch_count[static_cast<size_t>(gt)] += 1;
                                epoch_ce[static_cast<size_t>(gt)] += -static_cast<double>(la[n][static_cast<int>(gt)][y][x]);
                                for (int c = 0; c < cfg.num_classes; ++c) {
                                    bool g = gt == c;
                                    bool p = pr == c;
                                    if (g && p)
                                        epoch_inter[static_cast<size_t>(c)] += 1;
                                    if (g || p)
                                        epoch_union[static_cast<size_t>(c)] += 1;
                                }
                            }
                        }
                    }
                }
                ++batch_index;
                // 批次級真實進度：沿用既有進度回呼，json 以 kind=batch 區分，呼叫端不會把它當成曲線點。
                if (progress) {
                    std::ostringstream bj;
                    bj << "{\"kind\":\"batch\",\"epoch\":" << epoch << ",\"batch\":" << batch_index
                       << ",\"batches\":" << batches_in_epoch << ",\"loss\":" << (loss_sum / steps) << "}";
                    auto bs_text = bj.str();
                    progress(epoch, target_epochs_for_progress, loss_sum / steps, last_recall, last_prec, bs_text.c_str(), user);
                }
            }

            if (stopped_mid_epoch) {
                // 捨棄未完成的這一輪，保留上一個完整輪次的檢查點（finished 維持上一個完整輪次）。
                break;
            }

            last_loss = steps == 0 ? 0 : loss_sum / steps;
            PixelMetricResult epoch_metrics = finalize_pixel_metrics(epoch_counts);
            last_recall = epoch_metrics.recall_available ? epoch_metrics.recall : std::numeric_limits<double>::quiet_NaN();
            last_prec = epoch_metrics.precision_available ? epoch_metrics.precision : std::numeric_limits<double>::quiet_NaN();
            if (steps == 0 && stop_flag && *stop_flag)
                break;

            bool has_epoch_val = false;
            double epoch_val_loss = 0.0;
            double epoch_val_dice = 0.0;
            bool epoch_val_dice_ok = false;
            PixelMetricResult epoch_val_metrics;
            if (!val_samples.empty() && !(stop_flag && *stop_flag)) {
                has_epoch_val = true;
                auto raw_val = evaluate_validation(model, val_samples, cfg, class_alpha, device, true, stop_flag, focal_alpha);
                bool pick_ema = false;
                ValidationMetrics chosen = raw_val;
                if (cfg.use_ema && !ema_model.is_empty()) {
                    auto ema_val = evaluate_validation(ema_model, val_samples, cfg, class_alpha, device, false, stop_flag, focal_alpha);
                    if (ema_val.loss < raw_val.loss - 1e-9 ||
                        (std::abs(ema_val.loss - raw_val.loss) <= 1e-9 && ema_val.dice >= raw_val.dice - 1e-9)) {
                        pick_ema = true;
                        chosen = ema_val;
                    }
                }
                if (!raw_val.completed || !chosen.completed) {
                    // 驗證被停止：本輪訓練已完整完成，仍保存本輪權重，但不採用不完整的驗證結果。
                    has_epoch_val = false;
                }
                epoch_val_loss = chosen.loss;
                epoch_val_dice = chosen.dice;
                epoch_val_dice_ok = chosen.dice_available;
                epoch_val_metrics = chosen.pixels;
                std::string cand_source = pick_ema ? "ema" : "raw";

                bool should_update_best = !cfg.keep_best_val || !has_best ||
                    (chosen.loss < best_val_loss - 1e-9) ||
                    (std::abs(chosen.loss - best_val_loss) <= 1e-9 && chosen.dice > best_val_dice + 1e-9);
                if (should_update_best && has_epoch_val) {
                    has_best = true;
                    best_epoch = epoch;
                    best_val_loss = chosen.loss;
                    best_val_dice = chosen.dice;
                    best_source = cand_source;
                    if (pick_ema)
                        copy_module_state(best_model, ema_model, torch::kCPU);
                    else
                        copy_module_state(best_model, model, torch::kCPU);
                }
            }

            auto e1 = std::chrono::steady_clock::now();
            double ms = std::chrono::duration<double, std::milli>(e1 - e0).count();
            epoch_ms.push_back(ms);
            finished = epoch;
            if (!first_new)
                curve << ",";
            first_new = false;
            auto append_class_metrics = [&](std::ostringstream& js) {
                js << ",\"classIoU\":[";
                for (int c = 0; c < cfg.num_classes; ++c) {
                    if (c) js << ",";
                    double iou = epoch_union[static_cast<size_t>(c)] > 0
                        ? static_cast<double>(epoch_inter[static_cast<size_t>(c)]) / static_cast<double>(epoch_union[static_cast<size_t>(c)])
                        : 1.0;
                    js << iou;
                }
                js << "],\"classLoss\":[";
                for (int c = 0; c < cfg.num_classes; ++c) {
                    if (c) js << ",";
                    double cl = epoch_count[static_cast<size_t>(c)] > 0
                        ? epoch_ce[static_cast<size_t>(c)] / static_cast<double>(epoch_count[static_cast<size_t>(c)])
                        : 0.0;
                    js << cl;
                }
                js << "],\"classWeights\":" << json_float_array(resolved_weights);
            };
            curve << "{\"epoch\":" << epoch << ",\"loss\":" << last_loss
                  << ",\"elapsedMs\":" << ms
                  << ",\"learningRate\":" << last_lr;
            write_pixel_metric_fields(curve, epoch_metrics, false);
            if (has_epoch_val) {
                curve << ",\"valLoss\":" << epoch_val_loss;
                if (epoch_val_dice_ok)
                    curve << ",\"valDice\":" << epoch_val_dice;
                else
                    curve << ",\"valDice\":null,\"valDiceUnavailableReason\":\"驗證集沒有前景重疊可計算 Dice\"";
                write_pixel_metric_fields(curve, epoch_val_metrics, true);
            }
            append_class_metrics(curve);
            curve << "}";
            if (progress) {
                std::ostringstream pj;
                pj << "{\"epoch\":" << epoch << ",\"loss\":" << last_loss
                   << ",\"learningRate\":" << last_lr
                   << ",\"elapsedMs\":" << ms;
                write_pixel_metric_fields(pj, epoch_metrics, false);
                if (has_epoch_val) {
                    pj << ",\"valLoss\":" << epoch_val_loss;
                    if (epoch_val_dice_ok)
                        pj << ",\"valDice\":" << epoch_val_dice;
                    else
                        pj << ",\"valDice\":null,\"valDiceUnavailableReason\":\"驗證集沒有前景重疊可計算 Dice\"";
                    write_pixel_metric_fields(pj, epoch_val_metrics, true);
                }
                append_class_metrics(pj);
                pj << "}";
                auto s = pj.str();
                progress(epoch, target, last_loss, last_recall, last_prec, s.c_str(), user);
            }
        }
        curve << "]";

        bool saved_checkpoint = (finished > completed_before);
        auto t1 = std::chrono::steady_clock::now();
        double total_ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        double avg_ep = 0, max_ep = 0;
        for (double v : epoch_ms) {
            avg_ep += v;
            max_ep = std::max(max_ep, v);
        }
        if (!epoch_ms.empty())
            avg_ep /= static_cast<double>(epoch_ms.size());

        int final_best_epoch = has_best ? best_epoch : finished;
        std::string final_best_source = has_best ? best_source : (cfg.use_ema ? "ema" : "raw");
        if (saved_checkpoint) {
            // 先保存續訓用的最後一輪主模型與 EMA 權重（供下次中斷續訓接續優化器狀態）。
            save_module(model, last_out);
            if (cfg.use_ema && !ema_model.is_empty())
                save_module(ema_model, ema_out);

            // 決定最終輸出模型（model.vzseg.pt）：有驗證最佳快照就輸出最佳權重；
            // 無驗證集時退回最後一輪（啟用 EMA 則輸出 EMA 平滑權重，否則輸出原始權重）。
            if (has_best && !best_model.is_empty()) {
                save_module(best_model, best_out);
                save_module(best_model, weights_out);
            } else if (cfg.use_ema && !ema_model.is_empty()) {
                save_module(ema_model, weights_out);
            } else {
                save_module(model, weights_out);
            }
            // 權重已覆寫：主動清除同一路徑的常駐推理模型，確保下次推理載入最新權重。
            seg_model_cache_invalidate(weights_out);
            save_optimizer(optimizer, optim_out);
            std::ostringstream meta;
            meta << "{"
                 << "\"format\":\"vzmodel\","
                 << "\"formatVersion\":1,"
                 << "\"architecture\":\"" << json_escape(cfg.architecture) << "\","
                 << "\"backbone\":\"" << json_escape(cfg.backbone) << "\","
                 << "\"channelMode\":\"" << json_escape(cfg.channel_mode) << "\","
                 << "\"numClasses\":" << cfg.num_classes << ","
                 << "\"inputWidth\":" << cfg.input_w << ","
                 << "\"inputHeight\":" << cfg.input_h << ","
                 << "\"torchVersion\":\"" << json_escape(torch_version_text()) << "\","
                 << "\"device\":\"" << json_escape(device_name(device)) << "\","
                 << "\"deviceMode\":\"" << json_escape(choice.requested) << "\","
                 << "\"resolvedDevice\":\"" << json_escape(choice.resolved) << "\","
                 << "\"weightsFile\":\"model.vzseg.pt\","
                 << "\"useEma\":" << (cfg.use_ema ? "true" : "false") << ","
                 << "\"emaDecay\":" << cfg.ema_decay << ","
                 << "\"keepBestValidationCheckpoint\":" << (cfg.keep_best_val ? "true" : "false") << ","
                 << "\"bestEpoch\":" << final_best_epoch << ","
                 << "\"bestWeightSource\":\"" << json_escape(final_best_source) << "\","
                 << "\"validationSampleCount\":" << val_samples.size();
            if (has_best) {
                meta << ",\"bestValLoss\":" << best_val_loss
                     << ",\"bestValDice\":" << best_val_dice;
            }
            meta << ",\"learningRate\":" << cfg.learning_rate
                 << ",\"lrScheduleMode\":\"" << json_escape(cfg.lr_schedule_mode) << "\""
                 << ",\"warmupEpochs\":" << cfg.warmup_epochs
                 << ",\"minLrRatio\":" << cfg.min_lr_ratio
                 << ",\"lastLearningRate\":" << last_lr;
            meta << loss_settings_json_fields(cfg, resolved_weights, resolved_focal);
            meta << "}";
            {
                std::ofstream mf(utf8_to_path(output_dir) / "model-meta.json", std::ios::binary);
                mf << json_finite(meta.str());
            }
            std::ostringstream resume;
            resume << "{\"format\":\"vzresume\",\"completedEpochs\":" << finished
                   << ",\"targetEpochs\":" << std::max(lr_horizon, target)
                   << ",\"seed\":" << seed
                   << ",\"device\":\"" << json_escape(device_name(device))
                   << "\",\"deviceMode\":\"" << json_escape(choice.requested)
                   << "\",\"architecture\":\"" << json_escape(cfg.architecture)
                   << "\",\"backbone\":\"" << json_escape(cfg.backbone)
                   << "\",\"weightsFile\":\"model.vzseg.pt\",\"optimizerFile\":\"optim.vzseg.pt\""
                   << ",\"emaWeightsFile\":\"model.vzseg.ema.pt\",\"bestWeightsFile\":\"model.vzseg.best.pt\""
                   << ",\"emaSteps\":" << ema_steps
                   << ",\"bestEpoch\":" << final_best_epoch
                   << ",\"bestWeightSource\":\"" << json_escape(final_best_source) << "\""
            ;
            if (has_best) {
                resume << ",\"bestValLoss\":" << best_val_loss
                       << ",\"bestValDice\":" << best_val_dice;
            }
            resume << ",\"learningRate\":" << cfg.learning_rate
                   << ",\"lrScheduleMode\":\"" << json_escape(cfg.lr_schedule_mode) << "\""
                   << ",\"warmupEpochs\":" << cfg.warmup_epochs
                   << ",\"minLrRatio\":" << cfg.min_lr_ratio
                   << ",\"lastLearningRate\":" << last_lr;
            resume << loss_settings_json_fields(cfg, resolved_weights, resolved_focal);
            resume << ",\"curves\":" << curve.str() << "}";
            {
                std::ofstream rf(utf8_to_path(output_dir) / "resume-meta.json", std::ios::binary);
                rf << json_finite(resume.str());
            }
        }

        std::ostringstream os;
        os << "{"
           << "\"ok\":true,"
           << "\"stopped\":" << ((stop_flag && *stop_flag) ? "true" : "false") << ","
           << "\"savedCheckpoint\":" << (saved_checkpoint ? "true" : "false") << ","
           << "\"epochsFinished\":" << finished << ","
           << "\"targetEpochs\":" << target << ","
           << "\"seed\":" << seed << ","
           << "\"lastLoss\":" << last_loss << ","
           << "\"lastPixelRecall\":" << (std::isfinite(last_recall) ? last_recall : 0) << ","
           << "\"lastPixelPrecision\":" << (std::isfinite(last_prec) ? last_prec : 0) << ","
           << "\"lastPixelRecallAvailable\":" << (std::isfinite(last_recall) ? "true" : "false") << ","
           << "\"lastPixelPrecisionAvailable\":" << (std::isfinite(last_prec) ? "true" : "false") << ","
           << "\"useEma\":" << (cfg.use_ema ? "true" : "false") << ","
           << "\"emaDecay\":" << cfg.ema_decay << ","
           << "\"emaSteps\":" << ema_steps << ","
           << "\"keepBestValidationCheckpoint\":" << (cfg.keep_best_val ? "true" : "false") << ","
           << "\"bestEpoch\":" << final_best_epoch << ","
           << "\"bestWeightSource\":\"" << json_escape(final_best_source) << "\","
           << "\"validationSampleCount\":" << val_samples.size() << ",";
        if (has_best) {
            os << "\"bestValLoss\":" << best_val_loss << ","
               << "\"bestValDice\":" << best_val_dice << ",";
        }
        os << "\"learningRate\":" << cfg.learning_rate << ","
           << "\"lrScheduleMode\":\"" << json_escape(cfg.lr_schedule_mode) << "\","
           << "\"warmupEpochs\":" << cfg.warmup_epochs << ","
           << "\"minLrRatio\":" << cfg.min_lr_ratio << ","
           << "\"lastLearningRate\":" << last_lr << ",";
        os << loss_settings_json_fields(cfg, resolved_weights, resolved_focal).substr(1) << ",";
        os << "\"totalMs\":" << total_ms << ","
           << "\"epochAvgMs\":" << avg_ep << ","
           << "\"epochMaxMs\":" << max_ep << ","
           << "\"backbone\":\"" << json_escape(cfg.backbone) << "\","
           << "\"device\":\"" << json_escape(device_name(device)) << "\","
           << "\"deviceMode\":\"" << json_escape(choice.requested) << "\","
           << "\"resolvedDevice\":\"" << json_escape(choice.resolved) << "\","
           << "\"deviceMessage\":\"" << json_escape(choice.message) << "\","
           << "\"fp16\":false,"
           << "\"weights\":\"" << json_escape(weights_out) << "\",";
        if (!partial_report.summary_zh.empty())
            os << partial_load_json_fields(partial_report) << ",";
        os << "\"curves\":" << curve.str()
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

namespace {

/// 裝置端批次前處理：將連續排列的 uint8 影像 (N, H, W, C) 直接上傳至目標裝置，
/// 在 GPU（或 CPU）端一次完成 HWC→NCHW、浮點正規化（/255）、灰階轉換與縮放，
/// 避免 CPU 端逐像素迴圈與 4 倍大的 float32 主機拷貝。
torch::Tensor preprocess_batch_on_device(
    const unsigned char* images,
    int batch_count,
    int width,
    int height,
    int channels,
    const std::string& channel_mode,
    int target_w,
    int target_h,
    const torch::Device& device,
    bool use_fp16) {
    auto raw = torch::from_blob(
        const_cast<unsigned char*>(images),
        {batch_count, height, width, channels},
        torch::TensorOptions().dtype(torch::kUInt8));

    auto target_dtype = (use_fp16 && device.is_cuda()) ? torch::kFloat16 : torch::kFloat32;
    torch::Tensor x = device.is_cuda()
        ? raw.to(device).permute({0, 3, 1, 2})
        : raw.permute({0, 3, 1, 2});

    // 在目標裝置上轉為浮點並正規化至 [0, 1]
    x = x.to(target_dtype);
    x.mul_(1.0f / 255.0f);

    const bool want_gray = (channel_mode == "Gray" || channel_mode == "Grayscale");
    if (want_gray && channels == 3) {
        x = x.narrow(1, 0, 1) * 0.299f + x.narrow(1, 1, 1) * 0.587f + x.narrow(1, 2, 1) * 0.114f;
    } else if (!want_gray && channels == 1) {
        x = x.expand({batch_count, 3, height, width}).contiguous();
    }

    if (height != target_h || width != target_w) {
        x = torch::nn::functional::interpolate(
            x,
            torch::nn::functional::InterpolateFuncOptions()
                .size(std::vector<int64_t>{target_h, target_w})
                .mode(torch::kNearest));
    }
    // permute 後通常不連續；已連續時 contiguous() 不會再配置。
    return x.is_contiguous() ? x : x.contiguous();
}

/// 裝置端極速判定：在 GPU（或 CPU）端直接由模型輸出 logits 計算每張圖的 OK/NG、
/// 各前景類別缺陷像素面積、最大分數與外接框（並縮放回原圖座標），完全不拷貝整張 float32 機率熱圖回主記憶體。
std::string build_fast_decisions_json(
    const torch::Tensor& logits,
    int orig_w,
    int orig_h,
    int num_classes,
    double pixel_threshold,
    int min_defect_area) {
    const int64_t n = logits.size(0);
    const int64_t h_in = logits.size(2);
    const int64_t w_in = logits.size(3);
    const double scale_x = static_cast<double>(orig_w) / static_cast<double>(w_in);
    const double scale_y = static_cast<double>(orig_h) / static_cast<double>(h_in);
    const double area_scale = scale_x * scale_y;

    auto prob = torch::softmax(logits.to(torch::kFloat32), 1);
    std::ostringstream os;
    os << "[";

    if (num_classes <= 1) {
        for (int64_t i = 0; i < n; ++i) {
            if (i > 0) os << ",";
            os << "{\"index\":" << i << ",\"isNg\":false,\"totalDefectPixels\":0,\"maxScore\":0,\"classes\":[]}";
        }
        os << "]";
        return os.str();
    }

    // 前景類別（1..C-1）：於裝置端一次求最大值、類別索引與總缺陷像素數
    auto fg_prob = prob.narrow(1, 1, num_classes - 1);
    auto max_res = fg_prob.max(1);
    auto max_val = std::get<0>(max_res);          // (N, H_in, W_in)
    auto max_cls = std::get<1>(max_res) + 1;      // (N, H_in, W_in), 1-based class id
    auto defect_mask = max_val.ge(static_cast<float>(pixel_threshold));

    auto total_px_cpu = defect_mask.sum({1, 2}).to(torch::kCPU);
    auto max_score_cpu = max_val.amax({1, 2}).to(torch::kCPU);
    auto total_px_acc = total_px_cpu.accessor<int64_t, 1>();
    auto max_score_acc = max_score_cpu.accessor<float, 1>();

    for (int64_t i = 0; i < n; ++i) {
        if (i > 0) os << ",";
        int64_t raw_total = total_px_acc[i];
        int64_t scaled_total = static_cast<int64_t>(std::llround(static_cast<double>(raw_total) * area_scale));
        float img_max_score = max_score_acc[i];
        bool is_ng = (scaled_total >= min_defect_area);

        os << "{\"index\":" << i
           << ",\"isNg\":" << (is_ng ? "true" : "false")
           << ",\"totalDefectPixels\":" << scaled_total
           << ",\"maxScore\":" << img_max_score
           << ",\"classes\":[";

        if (raw_total > 0) {
            auto mask_i = defect_mask[i];
            auto cls_i = max_cls[i];
            auto val_i = max_val[i];
            bool first_cls = true;
            for (int c = 1; c < num_classes; ++c) {
                auto c_mask = mask_i.logical_and(cls_i.eq(c));
                int64_t c_raw = c_mask.sum().item<int64_t>();
                if (c_raw <= 0)
                    continue;
                int64_t c_scaled = static_cast<int64_t>(std::llround(static_cast<double>(c_raw) * area_scale));
                float c_max = val_i.masked_select(c_mask).max().item<float>();

                // 以 1D 投影（寬度方向與高度方向）於裝置端快速求外接框，只拷貝長度 W_in + H_in 的 bool 向量
                auto x_proj = c_mask.any(0).to(torch::kCPU);
                auto y_proj = c_mask.any(1).to(torch::kCPU);
                auto x_acc = x_proj.accessor<bool, 1>();
                auto y_acc = y_proj.accessor<bool, 1>();
                int64_t x0 = w_in, x1 = -1, y0 = h_in, y1 = -1;
                for (int64_t x = 0; x < w_in; ++x) {
                    if (x_acc[x]) {
                        if (x < x0) x0 = x;
                        if (x > x1) x1 = x;
                    }
                }
                for (int64_t y = 0; y < h_in; ++y) {
                    if (y_acc[y]) {
                        if (y < y0) y0 = y;
                        if (y > y1) y1 = y;
                    }
                }
                int bx = std::max(0, static_cast<int>(std::floor(x0 * scale_x)));
                int by = std::max(0, static_cast<int>(std::floor(y0 * scale_y)));
                int bx2 = std::min(orig_w, static_cast<int>(std::ceil((x1 + 1) * scale_x)));
                int by2 = std::min(orig_h, static_cast<int>(std::ceil((y1 + 1) * scale_y)));
                int bw = std::max(0, bx2 - bx);
                int bh = std::max(0, by2 - by);

                if (!first_cls) os << ",";
                first_cls = false;
                os << "{\"classId\":" << c
                   << ",\"area\":" << c_scaled
                   << ",\"maxScore\":" << c_max
                   << ",\"bbox\":[" << bx << "," << by << "," << bw << "," << bh << "]}";
            }
        }
        os << "]}";
    }
    os << "]";
    return os.str();
}

}  // namespace

EngineResult infer_segmentation_batch(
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
        result.error = "推理組態 JSON 無效：" + err;
        return result;
    }
    if (is_yolo_seg_architecture(cfgj.get_string("architecture", "SmallDefect"))) {
        return infer_yolo_seg_batch(config_json, images, batch_count, width, height, channels, out_probs, out_probs_len);
    }
    if (is_rfdetr_seg_architecture(cfgj.get_string("architecture", "SmallDefect"))) {
        return infer_rfdetr_seg_batch(config_json, images, batch_count, width, height, channels, out_probs, out_probs_len);
    }
    InferConfig cfg = parse_infer(cfgj);
    if (batch_count <= 0 || width <= 0 || height <= 0 || (channels != 1 && channels != 3) || !images) {
        result.code = 1;
        result.error = "推理影像批次數、尺寸或通道無效。";
        return result;
    }
    const bool fast_only = cfg.fast_decision || (out_probs == nullptr);
    const int64_t one_need = static_cast<int64_t>(cfg.num_classes) * width * height;
    const int64_t total_need = one_need * batch_count;
    if (!fast_only && (!out_probs || static_cast<int64_t>(out_probs_len) < total_need)) {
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
        const bool requested_fp16 = cfg.use_fp16;
        auto choice = resolve_device(cfg.device_mode, cfg.prefer_cuda, cfg.use_fp16, cfg.cpu_threads);
        if (!choice.ok) {
            result.code = 1;
            result.error = choice.error;
            return result;
        }
        auto device = choice.device;
        const bool actual_fp16 = choice.use_fp16 && choice.use_cuda && device.is_cuda();
        cfg.use_fp16 = actual_fp16;
        if (device.is_cuda())
            enable_cudnn_benchmark_once();

        std::string precision_msg;
        if (actual_fp16) {
            precision_msg = "CUDA FP16 半精度推論已啟用。";
        } else if (requested_fp16 && !device.is_cuda()) {
            precision_msg = "CPU 模式一律使用 float32，已自動停用 FP16 半精度。";
        } else if (device.is_cuda()) {
            precision_msg = "CUDA FP32 單精度推論。";
        } else {
            precision_msg = "CPU FP32 單精度推論。";
        }

        // 常駐模型快取：命中時免重載權重且權重已位於目標精度（FP16 或 FP32），零轉型開銷。
        // 路徑正規化與檔案戳記放在鎖外，避免熱路徑把兩個模型綁在同一把鎖上做磁碟 I/O。
        InferDiagConcurrentGuard concurrent_guard;
        const double thread_cpu0 = infer_diag_thread_cpu_ms();
        const auto stamp_t0 = std::chrono::steady_clock::now();
        const std::string path_key = seg_weights_path_key(cfg.weights);
        long long stamp_mtime = 0;
        std::uintmax_t stamp_size = 0;
        const bool stamped = seg_weights_stamp(cfg.weights, stamp_mtime, stamp_size);
        const auto stamp_t1 = std::chrono::steady_clock::now();
        const double stamp_ms = std::chrono::duration<double, std::milli>(stamp_t1 - stamp_t0).count();

        const std::string resolved_backbone = resolve_infer_backbone(cfg);
        double effective_wm = cfg.width_multiplier;
        if (resolved_backbone == "repvgg_narrow" && std::abs(effective_wm - 1.0) < 1e-6)
            effective_wm = 0.5;

        const auto lock_t0 = std::chrono::steady_clock::now();
        std::unique_lock<std::mutex> cache_lock(g_seg_model_cache_mutex);
        const auto lock_t1 = std::chrono::steady_clock::now();
        const double cache_lock_wait_ms = std::chrono::duration<double, std::milli>(lock_t1 - lock_t0).count();
        bool model_cache_hit = false;
        auto model = seg_model_cache_acquire_locked(
            cfg.weights, path_key, stamped, stamp_mtime, stamp_size,
            cfg.architecture, resolved_backbone, cfg.channel_mode, cfg.num_classes,
            choice.resolved, device, actual_fp16, effective_wm, model_cache_hit);
        // 取得已融合且唯讀的 eval() 模型指標後立即釋放快取鎖，讓多模型／多相機可無鎖真正並發推論。
        cache_lock.unlock();

        const int concurrent_now = infer_diag_concurrent();
        const int omp_threads = cpu_share_this_thread_threads();
        int aten_threads = omp_threads;
        int intra_threads = omp_threads;
#ifdef VZ_WITH_LIBTORCH
        try {
            aten_threads = at::get_num_threads();
        } catch (...) {
        }
#endif
        const auto forward_t0 = std::chrono::steady_clock::now();
        c10::InferenceMode infer_guard;
        torch::Tensor input;
        if (cfg.architecture == "Contrast") {
            auto ref_path = cfgj.get_string("referencePath");
            std::vector<uint8_t> raw;
            if (!read_file(ref_path, raw) || static_cast<int>(raw.size()) < width * height * channels) {
                result.code = 1;
                result.error = "無法讀取對比模型參考圖。";
                return result;
            }
            auto img_t = preprocess_batch_on_device(
                images, batch_count, width, height, channels, cfg.channel_mode, cfg.input_w, cfg.input_h, device, actual_fp16);
            auto ref_t = preprocess_batch_on_device(
                raw.data(), 1, width, height, channels, cfg.channel_mode, cfg.input_w, cfg.input_h, device, actual_fp16)
                .expand({batch_count, -1, -1, -1});
            input = torch::cat({img_t, ref_t}, 1).contiguous();
        } else {
            input = preprocess_batch_on_device(
                images, batch_count, width, height, channels, cfg.channel_mode, cfg.input_w, cfg.input_h, device, actual_fp16);
        }

        auto logits = model->forward(input);
        if (cfg.stable_transform) {
            auto flipped = torch::flip(input, {3});
            auto logits_f = torch::flip(model->forward(flipped), {3});
            logits = (logits + logits_f) * 0.5f;
        }

        std::string fast_items_json;
        if (fast_only) {
            fast_items_json = build_fast_decisions_json(
                logits, width, height, cfg.num_classes, cfg.pixel_threshold, cfg.min_defect_area);
        } else {
            auto prob = torch::softmax(logits.to(torch::kFloat32), 1);
            if (prob.size(2) != height || prob.size(3) != width) {
                prob = torch::nn::functional::interpolate(
                    prob,
                    torch::nn::functional::InterpolateFuncOptions()
                        .size(std::vector<int64_t>{height, width})
                        .mode(torch::kBilinear)
                        .align_corners(false));
            }
            prob = prob.to(torch::kCPU).contiguous();
            std::memcpy(out_probs, prob.data_ptr<float>(), static_cast<size_t>(total_need) * sizeof(float));
        }

        auto t1 = std::chrono::steady_clock::now();
        double ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        InferDiagSample diag;
        diag.native_wall_ms = ms;
        diag.thread_cpu_ms = std::max(0.0, infer_diag_thread_cpu_ms() - thread_cpu0);
        diag.cache_lock_wait_ms = cache_lock_wait_ms;
        diag.stamp_ms = stamp_ms;
        diag.forward_wall_ms = std::chrono::duration<double, std::milli>(t1 - forward_t0).count();
        diag.intra_threads = intra_threads;
        diag.aten_threads = aten_threads;
        diag.omp_threads = omp_threads;
        diag.concurrent = concurrent_now;
        diag.calls = 1;
        infer_diag_record(diag);
        std::ostringstream os;
        os << "{"
           << "\"ok\":true,"
           << "\"batchCount\":" << batch_count << ","
           << "\"numClasses\":" << cfg.num_classes << ","
           << "\"width\":" << width << ","
           << "\"height\":" << height << ","
           << "\"elapsedMs\":" << ms << ","
           << "\"device\":\"" << json_escape(device_name(device)) << "\","
           << "\"fp16\":" << (actual_fp16 ? "true" : "false") << ","
           << "\"precision\":\"" << (actual_fp16 ? "fp16" : "fp32") << "\","
           << "\"precisionMessage\":\"" << json_escape(precision_msg) << "\","
           << "\"fastDecision\":" << (fast_only ? "true" : "false") << ","
           << "\"tensorRt\":false,"
           << "\"deviceMode\":\"" << json_escape(choice.requested) << "\","
           << "\"resolvedDevice\":\"" << json_escape(choice.resolved) << "\","
           << "\"deviceMessage\":\"" << json_escape(choice.message) << "\","
           << "\"inferMode\":\"" << json_escape(cfg.infer_mode) << "\","
           << "\"backbone\":\"" << json_escape(resolved_backbone) << "\","
           << "\"widthMultiplier\":" << effective_wm << ","
           << "\"reparamFused\":" << ((is_repvgg_backbone(resolved_backbone) && model->is_reparam_fused()) ? "true" : "false") << ","
           << "\"modelCacheHit\":" << (model_cache_hit ? "true" : "false") << ","
           << "\"nativeWallMs\":" << diag.native_wall_ms << ","
           << "\"threadCpuMs\":" << diag.thread_cpu_ms << ","
           << "\"cacheLockWaitMs\":" << diag.cache_lock_wait_ms << ","
           << "\"stampMs\":" << diag.stamp_ms << ","
           << "\"forwardWallMs\":" << diag.forward_wall_ms << ","
           << "\"intraThreads\":" << diag.intra_threads << ","
           << "\"atenThreads\":" << diag.aten_threads << ","
           << "\"ompThreads\":" << diag.omp_threads << ","
           << "\"concurrentInfer\":" << diag.concurrent << ",";
        if (fast_only) {
            os << "\"items\":" << fast_items_json << ",";
        }
        os << "\"note\":\"已啟用裝置端前處理與常駐模型快取；CUDA 支援 FP16 與批次推論，CPU 一律 float32。\""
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

EngineResult infer_segmentation(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    float* out_prob,
    int out_prob_len) {
    return infer_segmentation_batch(config_json, image, 1, width, height, channels, out_prob, out_prob_len);
}

EngineResult infer_segmentation_fast(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels) {
    return infer_segmentation_batch(config_json, image, 1, width, height, channels, nullptr, 0);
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


EngineResult benchmark_segmentation_speed(const std::string& config_json) {
    EngineResult result;
    try {
        std::string err;
        Json js = Json::parse(config_json, err);
        if (!err.empty()) {
            result.code = 2;
            result.error = "速度預估設定 JSON 無法解析：" + err;
            return result;
        }

        const std::string arch = js.get_string("architecture", "SmallDefect");
        if (is_yolo_seg_architecture(arch)) {
            return benchmark_yolo_speed(config_json);
        }
        if (is_rfdetr_seg_architecture(arch)) {
            EngineResult result;
            result.code = 2;
            result.error = "RF-DETR-Seg 速度預估尚未獨立實作；請先完成推論權重安裝後再以實際推論量測。";
            return result;
        }
        const std::string backbone = normalize_backbone(js.get_string("backbone", "unet"));
        const std::string channel_mode = js.get_string("channelMode", "Color");
        const int input_w = js.get_int("inputWidth", 256);
        const int input_h = js.get_int("inputHeight", 256);
        const int num_classes = js.get_int("numClasses", 2);
        const int warmup_runs = std::clamp(js.get_int("warmupRuns", 2), 1, 10);
        const int runs = std::clamp(js.get_int("runs", 6), 1, 30);
        const bool prefer_cuda = js.get_bool("preferCuda", true);
        const bool use_fp16 = js.get_bool("useFp16", false);
        const int cpu_threads = js.get_int("cpuThreads", 0);

        if (input_w < 8 || input_h < 8 || input_w > 4096 || input_h > 4096) {
            result.code = 2;
            result.error = "監督分割速度預估的輸入解析度無效（寬高須介於 8～4096）。";
            return result;
        }
        if (num_classes < 1 || num_classes > 1024) {
            result.code = 2;
            result.error = "監督分割速度預估的類別數無效（須介於 1～1024）。";
            return result;
        }

        int in_ch = input_channels_of(arch, channel_mode);
        if (js.has("channels")) {
            const int req_ch = js.get_int("channels", in_ch);
            if (req_ch < 1 || req_ch > 16) {
                result.code = 2;
                result.error = "監督分割速度預估的輸入通道數無效（須介於 1～16）。";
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

        double raw_wm = js.get_number("widthMultiplier", (backbone == "repvgg_narrow") ? 0.5 : 1.0);
        if (!std::isfinite(raw_wm) || raw_wm <= 0.0)
            raw_wm = (backbone == "repvgg_narrow") ? 0.5 : 1.0;
        if (dc.use_cuda)
            enable_cudnn_benchmark_once();

        // 在記憶體中建立真實分割模型，不讀取也不寫入磁碟，不動任何推論快取。
        UNet model(in_ch, num_classes, base_channels_of(arch, backbone, raw_wm), backbone);
        model->eval();

        const bool is_repvgg = is_repvgg_backbone(backbone);
        bool conv_bn_fused = false;
        bool reparam_fused = false;
        if (is_repvgg) {
            if (vz_reparam::reparam_fusion_enabled()) {
                model->fuse_for_inference();
                reparam_fused = true;
                conv_bn_fused = true;
            }
        } else if (vz_fusion::conv_bn_fusion_enabled()) {
            model->fuse_for_inference();
            conv_bn_fused = true;
        }

        int64_t param_count = 0;
        for (const auto& p : model->parameters())
            param_count += p.numel();

        model->to(dc.device);
        if (dc.use_fp16) {
            torch::NoGradGuard dtype_guard;
            for (auto& p : model->parameters())
                if (p.is_floating_point()) p.set_data(p.to(torch::kFloat16));
            for (auto& b : model->buffers())
                if (b.is_floating_point()) b.set_data(b.to(torch::kFloat16));
        }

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
            auto out = model->forward(input);
            (void)out;
            sync_cuda();
        }

        std::vector<double> times;
        times.reserve(static_cast<size_t>(runs));
        for (int i = 0; i < runs; ++i) {
            sync_cuda();
            auto t0 = std::chrono::steady_clock::now();
            auto out = model->forward(input);
            (void)out;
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
           << "\"module\":\"segment\","
           << "\"architecture\":\"" << json_escape(arch) << "\","
           << "\"backbone\":\"" << json_escape(backbone) << "\","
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
           << "\"reparamFused\":" << (reparam_fused ? "true" : "false") << ","
           << "\"runs\":" << runs << ","
           << "\"warmupRuns\":" << warmup_runs
           << "}";
        result.json = os.str();
        result.code = 0;
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("監督分割訓練前推理速度預估失敗：") + ex.what();
        return result;
    }
}

EngineResult benchmark_inference_speed(const std::string& config_json) {
    EngineResult result;
    std::string err;
    Json js = Json::parse(config_json, err);
    if (!err.empty()) {
        result.code = 2;
        result.error = "速度預估設定 JSON 無法解析：" + err;
        return result;
    }
    std::string mod = js.get_string("module", "");
    for (char& c : mod)
        c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    if (mod == "segment" || mod == "segmentation")
        return benchmark_segmentation_speed(config_json);
    if (mod == "detection" || mod == "detect")
        return benchmark_detection_speed(config_json);
    result.code = 2;
    result.error = "不支援的速度預估模組：" + js.get_string("module", "") + "（目前支援 segment 與 detection）。";
    return result;
}


EngineResult eval_segmentation_loss(
    const std::string& config_json,
    const float* logits,
    int batch,
    int classes,
    int height,
    int width,
    const int* labels) {
    EngineResult result;
    try {
        std::string err;
        Json js = Json::parse(config_json, err);
        if (!err.empty()) {
            result.code = 1;
            result.error = "損失評估組態 JSON 無效：" + err;
            return result;
        }
        if (batch <= 0 || classes < 2 || height <= 0 || width <= 0) {
            result.code = 1;
            result.error = "損失評估的 batch／類別／尺寸無效。";
            return result;
        }
        TrainConfig cfg = parse_train(js);
        cfg.num_classes = classes;
        cfg.input_h = height;
        cfg.input_w = width;
        std::vector<Sample> dummy;
        if (js.has("classCounts") && js.get("classCounts").type == Json::Type::Array) {
            Sample s;
            s.width = 1;
            s.height = 1;
            // 用展開的假標籤讓 resolve_class_weights 能依計數計算；僅供評估 API。
            for (int c = 0; c < classes && c < static_cast<int>(js.get("classCounts").a.size()); ++c) {
                int n = 0;
                if (js.get("classCounts").a[static_cast<size_t>(c)].type == Json::Type::Number)
                    n = std::max(0, static_cast<int>(js.get("classCounts").a[static_cast<size_t>(c)].n));
                for (int i = 0; i < n; ++i)
                    s.label.push_back(static_cast<uint16_t>(c));
            }
            dummy.push_back(std::move(s));
        }
        auto resolved = resolve_class_weights(cfg, dummy);
        auto focal = resolve_focal_alphas(cfg, resolved);
        auto class_alpha = torch::tensor(resolved, torch::kFloat32);
        auto focal_alpha = torch::tensor(focal, torch::kFloat32);
        auto logits_t = torch::from_blob(
            const_cast<float*>(logits),
            {batch, classes, height, width},
            torch::TensorOptions().dtype(torch::kFloat32)).clone();
        logits_t.set_requires_grad(cfg.compute_gradients);
        auto target = torch::empty({batch, height, width}, torch::kInt64);
        auto wmap = torch::ones({batch, height, width}, torch::kFloat32);
        auto ta = target.accessor<int64_t, 3>();
        int idx = 0;
        for (int n = 0; n < batch; ++n)
            for (int y = 0; y < height; ++y)
                for (int x = 0; x < width; ++x)
                    ta[n][y][x] = labels[idx++];
        auto loss = small_defect_loss(logits_t, target, wmap, class_alpha, classes, cfg, focal_alpha);
        std::ostringstream os;
        os << "{\"ok\":true,\"loss\":" << loss.item<double>()
           << ",\"classWeights\":" << json_float_array(resolved)
           << ",\"focalAlphas\":" << json_float_array(focal)
           << ",\"lossMode\":\"" << json_escape(cfg.loss_mode) << "\""
           << ",\"classWeightMode\":\"" << json_escape(cfg.class_weight_mode) << "\"";
        if (cfg.compute_gradients) {
            loss.backward();
            auto g = logits_t.grad().contiguous().view({-1});
            os << ",\"gradL2\":" << g.norm().item<double>();
            os << ",\"grad\":[";
            auto ga = g.accessor<float, 1>();
            for (int64_t i = 0; i < g.size(0); ++i) {
                if (i) os << ",";
                os << ga[i];
            }
            os << "]";
        }
        os << "}";
        result.code = 0;
        result.json = os.str();
        return result;
    } catch (const std::exception& ex) {
        result.code = 3;
        result.error = std::string("分割損失評估失敗：") + ex.what();
        return result;
    }
}

int set_cpu_threads(int intra_op, int inter_op) {
    cpu_share_ensure_init();
    cpu_share_set_mode(intra_op);
    cpu_share_pin_interop_once();
    // 立刻套用到目前執行緒，讓 GetCpuThreads 讀到剛設定的數字，而不是載入時的一半核心預設。
    cpu_share_apply_infer_threads();
    (void)inter_op;
    return 0;
}

void get_cpu_threads(int& intra_op, int& inter_op) {
    intra_op = cpu_share_this_thread_threads();
    inter_op = 1;
#ifdef VZ_WITH_LIBTORCH
    try {
        inter_op = at::get_num_interop_threads();
    } catch (...) {
        inter_op = 1;
    }
#endif
}

}  // namespace vz
