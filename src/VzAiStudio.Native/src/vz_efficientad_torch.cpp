// EfficientAD 異常偵測（LibTorch C++ 自行實作）。
// 演算法概念參考論文 EfficientAD: Accurate Visual Anomaly Detection at Millisecond-Level Latencies
// （arXiv 2303.14535）與 Anomalib（Apache-2.0）的 EfficientAd：
// 凍結的 ImageNet 蒸餾 PDN teacher、student（輸出 2 倍通道）、autoencoder；
// 局部異常看 teacher-student 差異，全域異常看 student-autoencoder 差異；
// 訓練後以 OK 圖的 0.9／0.995 分位數做分數正規化。
// 本實作不複製 Anomalib 原始碼。訓練只用 OK 圖，不以 ImageNette 做懲罰項。

#include "vz_efficientad.h"
#include "vz_pixel_load.h"
#include "vz_torch_runtime.h"

#include <torch/torch.h>

#include <algorithm>
#include <cctype>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iomanip>
#include <map>
#include <memory>
#include <mutex>
#include <numeric>
#include <random>
#include <sstream>
#include <stdexcept>
#include <vector>

namespace vz::efficientad {
namespace {

namespace fs = std::filesystem;
namespace F = torch::nn::functional;
using Tensors = std::map<std::string, torch::Tensor>;

const char kMagic[8] = {'V', 'Z', 'E', 'F', 'F', 'A', 'D', '1'};

EngineResult fail(int code, const std::string& msg) {
    EngineResult r;
    r.code = code;
    r.error = msg;
    return r;
}

struct Stopped {};

void check_stop(volatile int* stop) {
    if (stop && *stop) throw Stopped{};
}

double ms_since(std::chrono::steady_clock::time_point t0) {
    return std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
}

std::string lower(std::string s) {
    for (auto& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}

std::string best_path(const std::string& weights) {
    auto p = utf8_to_path(weights);
    return path_to_utf8(p.parent_path() / utf8_to_path(path_to_utf8(p.stem()) + ".best.pt"));
}

// ---------- 容器：8 位元組標記＋uint32 標頭長度＋JSON 標頭＋依序 float32 ----------

struct Container {
    Json meta;
    Tensors tensors;
};

Container read_container(const std::string& path) {
    std::ifstream in(utf8_to_path(path), std::ios::binary);
    if (!in) throw std::runtime_error("無法讀取 EfficientAD 檔案：" + path);
    in.seekg(0, std::ios::end);
    uint64_t total = static_cast<uint64_t>(in.tellg());
    in.seekg(0, std::ios::beg);
    char magic[8] = {};
    uint32_t len = 0;
    in.read(magic, 8);
    in.read(reinterpret_cast<char*>(&len), 4);
    if (!in || std::memcmp(magic, kMagic, 8) != 0) throw std::runtime_error("不是有效的 EfficientAD 權重檔：" + path);
    if (len == 0 || len > (16u << 20) || 12ull + len > total) throw std::runtime_error("EfficientAD 權重檔標頭損毀：" + path);
    std::string header(len, '\0');
    in.read(header.data(), len);
    std::string err;
    Container c;
    c.meta = Json::parse(header, err);
    if (!err.empty()) throw std::runtime_error("EfficientAD 權重檔標頭無法解析：" + err);
    if (c.meta.get_int("version", 0) != 1) throw std::runtime_error("不支援的 EfficientAD 權重檔版本：" + path);
    const Json& arr = c.meta.get("tensors");
    if (arr.type != Json::Type::Array) throw std::runtime_error("EfficientAD 權重檔缺少 tensors：" + path);
    uint64_t remain = total - 12ull - len;
    for (const auto& item : arr.a) {
        std::string name = item.get_string("name");
        const Json& sh = item.get("shape");
        if (name.empty() || sh.type != Json::Type::Array) throw std::runtime_error("EfficientAD 張量描述無效：" + path);
        std::vector<int64_t> shape;
        int64_t count = 1;
        for (const auto& d : sh.a) {
            int64_t n = static_cast<int64_t>(d.n);
            if (!(n >= 1 && n <= 1e8)) throw std::runtime_error("EfficientAD 張量尺寸無效：" + path);
            shape.push_back(n);
            count *= n;
        }
        if (shape.empty() || shape.size() > 4 || static_cast<uint64_t>(count) * 4 > remain)
            throw std::runtime_error("EfficientAD 張量資料無效：" + path);
        auto t = torch::empty(shape, torch::TensorOptions().dtype(torch::kFloat32).device(torch::kCPU));
        in.read(reinterpret_cast<char*>(t.data_ptr<float>()), static_cast<std::streamsize>(count * 4));
        if (!in) throw std::runtime_error("EfficientAD 權重檔讀取中斷：" + path);
        remain -= static_cast<uint64_t>(count) * 4;
        c.tensors[name] = t;
    }
    return c;
}

void write_container(const std::string& path, const std::string& meta_fields, const Tensors& tensors) {
    std::ostringstream h;
    h << "{" << meta_fields << ",\"tensors\":[";
    bool first = true;
    for (const auto& [name, t] : tensors) {
        if (!first) h << ",";
        first = false;
        h << "{\"name\":\"" << json_escape(name) << "\",\"shape\":[";
        for (int64_t i = 0; i < t.dim(); ++i) h << (i ? "," : "") << t.size(i);
        h << "]}";
    }
    h << "]}";
    std::string header = h.str();
    uint32_t len = static_cast<uint32_t>(header.size());
    auto dst = utf8_to_path(path);
    auto tmp = utf8_to_path(path + ".part");
    {
        std::ofstream out(tmp, std::ios::binary | std::ios::trunc);
        if (!out) throw std::runtime_error("無法寫入 EfficientAD 模型檔：" + path);
        out.write(kMagic, 8);
        out.write(reinterpret_cast<const char*>(&len), 4);
        out.write(header.data(), len);
        for (const auto& kv : tensors) {
            auto t = kv.second.to(torch::kCPU, torch::kFloat32).contiguous();
            out.write(reinterpret_cast<const char*>(t.data_ptr<float>()), static_cast<std::streamsize>(t.numel() * 4));
        }
        out.flush();
        if (!out) throw std::runtime_error("寫入 EfficientAD 模型檔失敗（磁碟空間可能不足）：" + path);
    }
    std::error_code ec;
    fs::rename(tmp, dst, ec);
    if (ec) {
        fs::remove(dst, ec);
        fs::rename(tmp, dst);
    }
}

const torch::Tensor& need(const Tensors& t, const std::string& name) {
    auto it = t.find(name);
    if (it == t.end()) throw std::runtime_error("EfficientAD 權重缺少張量：" + name);
    return it->second;
}

torch::Tensor adapt_in_channels(torch::Tensor w, int in_ch) {
    if (w.dim() != 4) throw std::runtime_error("EfficientAD 卷積權重維度無效。");
    if (w.size(1) == in_ch) return w;
    if (w.size(1) == 3 && in_ch == 1) return w.mean(1, true);
    if (w.size(1) == 1 && in_ch == 3) return w.repeat({1, 3, 1, 1}) / 3.0;
    throw std::runtime_error("EfficientAD 輸入通道與權重不符。");
}

// ---------- PDN / Autoencoder ----------

struct Spec {
    std::string name;
    bool medium = false;
    int teacher_out = 384;
    int c1 = 128, c2 = 256, c3 = 256;
};

Spec spec_of(const std::string& name) {
    auto n = lower(name);
    if (n == "small" || n == "s" || n == "efficientad-s") return {"small", false, 384, 128, 256, 256};
    if (n == "medium" || n == "m" || n == "efficientad-m") return {"medium", true, 384, 256, 512, 512};
    if (n == "tiny-test") return {"tiny-test", false, 16, 8, 16, 16};
    throw std::runtime_error("不支援的 EfficientAD 尺寸：" + name);
}

struct Conv {
    torch::Tensor w, b;
    int pad = 0;
    torch::Tensor run(const torch::Tensor& x) const {
        return at::conv2d(x, w, b, at::IntArrayRef({1, 1}), at::IntArrayRef({pad, pad}));
    }
};

Conv load_conv(const Tensors& src, const std::string& prefix, const std::string& name, int in_c, int out_c, int k, int pad, bool adapt_in) {
    Conv c;
    c.pad = pad;
    auto w = need(src, prefix + name + ".weight");
    if (adapt_in) w = adapt_in_channels(w, in_c);
    if (w.dim() != 4 || w.size(0) != out_c || w.size(1) != in_c || w.size(2) != k || w.size(3) != k)
        throw std::runtime_error("EfficientAD 卷積形狀不符：" + prefix + name);
    c.w = w;
    c.b = need(src, prefix + name + ".bias");
    if (c.b.numel() != out_c) throw std::runtime_error("EfficientAD 偏置形狀不符：" + prefix + name);
    return c;
}

struct Pdn {
    bool medium = false;
    int pad_mult = 0;
    Conv conv1, conv2, conv3, conv4, conv5, conv6;
    torch::Tensor imagenet_mean, imagenet_std;

    void to(const torch::Device& d, bool train) {
        auto mv = [&](Conv& c) {
            c.w = c.w.to(d);
            c.b = c.b.to(d);
            c.w.set_requires_grad(train);
            c.b.set_requires_grad(train);
        };
        mv(conv1); mv(conv2); mv(conv3); mv(conv4);
        if (medium) { mv(conv5); mv(conv6); }
        imagenet_mean = imagenet_mean.to(d);
        imagenet_std = imagenet_std.to(d);
    }

    std::vector<torch::Tensor> params() {
        std::vector<torch::Tensor> p{conv1.w, conv1.b, conv2.w, conv2.b, conv3.w, conv3.b, conv4.w, conv4.b};
        if (medium) {
            p.push_back(conv5.w); p.push_back(conv5.b);
            p.push_back(conv6.w); p.push_back(conv6.b);
        }
        return p;
    }

    void collect(Tensors& out, const std::string& prefix) const {
        auto put = [&](const std::string& n, const Conv& c) {
            out[prefix + n + ".weight"] = c.w;
            out[prefix + n + ".bias"] = c.b;
        };
        put("conv1", conv1); put("conv2", conv2); put("conv3", conv3); put("conv4", conv4);
        if (medium) { put("conv5", conv5); put("conv6", conv6); }
    }

    torch::Tensor forward(torch::Tensor x) const {
        x = (x - imagenet_mean) / imagenet_std;
        x = torch::relu(conv1.run(x));
        x = at::avg_pool2d(x, {2, 2}, {2, 2}, {pad_mult, pad_mult});
        x = torch::relu(conv2.run(x));
        x = at::avg_pool2d(x, {2, 2}, {2, 2}, {pad_mult, pad_mult});
        if (!medium) {
            x = torch::relu(conv3.run(x));
            return conv4.run(x);
        }
        x = torch::relu(conv3.run(x));
        x = torch::relu(conv4.run(x));
        x = torch::relu(conv5.run(x));
        return conv6.run(x);
    }
};

Pdn build_pdn(const Spec& s, int in_ch, int out_ch, const Tensors* src, const std::string& prefix, const torch::Device& device, bool train, int seed) {
    Pdn n;
    n.medium = s.medium;
    n.pad_mult = 0;
    if (in_ch == 1) {
        n.imagenet_mean = torch::tensor({0.449}).view({1, 1, 1, 1});
        n.imagenet_std = torch::tensor({0.226}).view({1, 1, 1, 1});
    } else {
        n.imagenet_mean = torch::tensor({0.485, 0.456, 0.406}).view({1, 3, 1, 1});
        n.imagenet_std = torch::tensor({0.229, 0.224, 0.225}).view({1, 3, 1, 1});
    }
    auto init = [&](Conv& c, int ic, int oc, int k, int pad) {
        c.pad = pad;
        double scale = std::sqrt(6.0 / (ic * k * k + oc * k * k));
        c.w = (torch::rand({oc, ic, k, k}) * 2 - 1) * scale;
        c.b = torch::zeros({oc});
    };
    if (src) {
        n.conv1 = load_conv(*src, prefix, "conv1", in_ch, s.c1, 4, 3 * n.pad_mult, true);
        n.conv2 = load_conv(*src, prefix, "conv2", s.c1, s.c2, 4, 3 * n.pad_mult, false);
        if (!s.medium) {
            n.conv3 = load_conv(*src, prefix, "conv3", s.c2, s.c3, 3, 1 * n.pad_mult, false);
            n.conv4 = load_conv(*src, prefix, "conv4", s.c3, out_ch, 4, 0, false);
        } else {
            n.conv3 = load_conv(*src, prefix, "conv3", s.c2, s.c2, 1, 0, false);
            n.conv4 = load_conv(*src, prefix, "conv4", s.c2, s.c3, 3, 1 * n.pad_mult, false);
            n.conv5 = load_conv(*src, prefix, "conv5", s.c3, out_ch, 4, 0, false);
            n.conv6 = load_conv(*src, prefix, "conv6", out_ch, out_ch, 1, 0, false);
        }
    } else {
        torch::manual_seed(seed);
        init(n.conv1, in_ch, s.c1, 4, 3 * n.pad_mult);
        init(n.conv2, s.c1, s.c2, 4, 3 * n.pad_mult);
        if (!s.medium) {
            init(n.conv3, s.c2, s.c3, 3, 1 * n.pad_mult);
            init(n.conv4, s.c3, out_ch, 4, 0);
        } else {
            init(n.conv3, s.c2, s.c2, 1, 0);
            init(n.conv4, s.c2, s.c3, 3, 1 * n.pad_mult);
            init(n.conv5, s.c3, out_ch, 4, 0);
            init(n.conv6, out_ch, out_ch, 1, 0);
        }
    }
    n.to(device, train);
    return n;
}

struct Autoencoder {
    Conv en[6];
    Conv de[8];
    torch::Tensor imagenet_mean, imagenet_std;
    int in_ch = 3;

    void to(const torch::Device& d, bool train) {
        auto mv = [&](Conv& c) {
            c.w = c.w.to(d); c.b = c.b.to(d);
            c.w.set_requires_grad(train); c.b.set_requires_grad(train);
        };
        for (auto& c : en) mv(c);
        for (auto& c : de) mv(c);
        imagenet_mean = imagenet_mean.to(d);
        imagenet_std = imagenet_std.to(d);
    }

    std::vector<torch::Tensor> params() {
        std::vector<torch::Tensor> p;
        for (auto& c : en) { p.push_back(c.w); p.push_back(c.b); }
        for (auto& c : de) { p.push_back(c.w); p.push_back(c.b); }
        return p;
    }

    void collect(Tensors& out) const {
        for (int i = 0; i < 6; ++i) {
            out["ae.enconv" + std::to_string(i + 1) + ".weight"] = en[i].w;
            out["ae.enconv" + std::to_string(i + 1) + ".bias"] = en[i].b;
        }
        for (int i = 0; i < 8; ++i) {
            out["ae.deconv" + std::to_string(i + 1) + ".weight"] = de[i].w;
            out["ae.deconv" + std::to_string(i + 1) + ".bias"] = de[i].b;
        }
    }

    torch::Tensor encode(torch::Tensor x) const {
        x = (x - imagenet_mean) / imagenet_std;
        for (int i = 0; i < 5; ++i) x = torch::relu(at::conv2d(x, en[i].w, en[i].b, at::IntArrayRef({2, 2}), at::IntArrayRef({1, 1})));
        return at::conv2d(x, en[5].w, en[5].b, at::IntArrayRef({1, 1}), at::IntArrayRef({0, 0}));
    }

    torch::Tensor decode(torch::Tensor x, int64_t h, int64_t w, bool dropout) const {
        auto up = [&](torch::Tensor t, int64_t nh, int64_t nw) {
            return F::interpolate(t, F::InterpolateFuncOptions().size(std::vector<int64_t>{nh, nw}).mode(torch::kBilinear).align_corners(false));
        };
        int64_t last_h = (h + 3) / 4 - 8;
        int64_t last_w = (w + 3) / 4 - 8;
        if (last_h < 1) last_h = 1;
        if (last_w < 1) last_w = 1;
        x = up(x, std::max<int64_t>(1, h / 64 - 1), std::max<int64_t>(1, w / 64 - 1));
        x = torch::relu(at::conv2d(x, de[0].w, de[0].b, at::IntArrayRef({1, 1}), at::IntArrayRef({2, 2})));
        if (dropout) x = torch::dropout(x, 0.2, true);
        x = up(x, std::max<int64_t>(1, h / 32), std::max<int64_t>(1, w / 32));
        x = torch::relu(at::conv2d(x, de[1].w, de[1].b, at::IntArrayRef({1, 1}), at::IntArrayRef({2, 2})));
        if (dropout) x = torch::dropout(x, 0.2, true);
        x = up(x, std::max<int64_t>(1, h / 16 - 1), std::max<int64_t>(1, w / 16 - 1));
        x = torch::relu(at::conv2d(x, de[2].w, de[2].b, at::IntArrayRef({1, 1}), at::IntArrayRef({2, 2})));
        if (dropout) x = torch::dropout(x, 0.2, true);
        x = up(x, std::max<int64_t>(1, h / 8), std::max<int64_t>(1, w / 8));
        x = torch::relu(at::conv2d(x, de[3].w, de[3].b, at::IntArrayRef({1, 1}), at::IntArrayRef({2, 2})));
        if (dropout) x = torch::dropout(x, 0.2, true);
        x = up(x, std::max<int64_t>(1, h / 4 - 1), std::max<int64_t>(1, w / 4 - 1));
        x = torch::relu(at::conv2d(x, de[4].w, de[4].b, at::IntArrayRef({1, 1}), at::IntArrayRef({2, 2})));
        if (dropout) x = torch::dropout(x, 0.2, true);
        x = up(x, std::max<int64_t>(1, h / 2 - 1), std::max<int64_t>(1, w / 2 - 1));
        x = torch::relu(at::conv2d(x, de[5].w, de[5].b, at::IntArrayRef({1, 1}), at::IntArrayRef({2, 2})));
        if (dropout) x = torch::dropout(x, 0.2, true);
        x = up(x, last_h, last_w);
        x = torch::relu(at::conv2d(x, de[6].w, de[6].b, at::IntArrayRef({1, 1}), at::IntArrayRef({1, 1})));
        return at::conv2d(x, de[7].w, de[7].b, at::IntArrayRef({1, 1}), at::IntArrayRef({1, 1}));
    }

    torch::Tensor forward(const torch::Tensor& x, bool dropout) const {
        return decode(encode(x), x.size(2), x.size(3), dropout);
    }
};

Autoencoder build_ae(int in_ch, int out_ch, const Tensors* src, const torch::Device& device, bool train, int seed) {
    Autoencoder ae;
    ae.in_ch = in_ch;
    if (in_ch == 1) {
        ae.imagenet_mean = torch::tensor({0.449}).view({1, 1, 1, 1});
        ae.imagenet_std = torch::tensor({0.226}).view({1, 1, 1, 1});
    } else {
        ae.imagenet_mean = torch::tensor({0.485, 0.456, 0.406}).view({1, 3, 1, 1});
        ae.imagenet_std = torch::tensor({0.229, 0.224, 0.225}).view({1, 3, 1, 1});
    }
    int enc_in[6] = {in_ch, 32, 32, 64, 64, 64};
    int enc_out[6] = {32, 32, 64, 64, 64, 64};
    int enc_k[6] = {4, 4, 4, 4, 4, 8};
    int enc_p[6] = {1, 1, 1, 1, 1, 0};
    int dec_out[8] = {64, 64, 64, 64, 64, 64, 64, out_ch};
    int dec_k[8] = {4, 4, 4, 4, 4, 4, 3, 3};
    int dec_p[8] = {2, 2, 2, 2, 2, 2, 1, 1};
    auto init = [&](Conv& c, int ic, int oc, int k, int pad) {
        c.pad = pad;
        double scale = std::sqrt(6.0 / (ic * k * k + oc * k * k));
        c.w = (torch::rand({oc, ic, k, k}) * 2 - 1) * scale;
        c.b = torch::zeros({oc});
    };
    if (src) {
        for (int i = 0; i < 6; ++i) {
            std::string n = "ae.enconv" + std::to_string(i + 1);
            ae.en[i] = load_conv(*src, "", n, enc_in[i], enc_out[i], enc_k[i], enc_p[i], i == 0);
        }
        for (int i = 0; i < 8; ++i) {
            std::string n = "ae.deconv" + std::to_string(i + 1);
            ae.de[i] = load_conv(*src, "", n, 64, dec_out[i], dec_k[i], dec_p[i], false);
        }
    } else {
        torch::manual_seed(seed + 91);
        for (int i = 0; i < 6; ++i) init(ae.en[i], enc_in[i], enc_out[i], enc_k[i], enc_p[i]);
        for (int i = 0; i < 8; ++i) init(ae.de[i], 64, dec_out[i], dec_k[i], dec_p[i]);
    }
    ae.to(device, train);
    return ae;
}

struct Model {
    Spec spec;
    Pdn teacher, student;
    Autoencoder ae;
    torch::Tensor t_mean, t_std;
    double qa_st = 0, qb_st = 1, qa_ae = 0, qb_ae = 1;
    double threshold = 0.5, scale = 0.25;
    bool gray = false;
    int in_w = 256, in_h = 256;
    int in_ch = 3;
    torch::Device device{torch::kCPU};
};

torch::Tensor resize_in(torch::Tensor t, int h, int w) {
    if (t.size(2) == h && t.size(3) == w) return t;
    return F::interpolate(t, F::InterpolateFuncOptions().size(std::vector<int64_t>{h, w}).mode(torch::kBilinear).align_corners(false));
}

torch::Tensor to_nchw(const unsigned char* image, int width, int height, int channels, int stride, bool gray, int out_c) {
    if (stride <= 0) stride = width * channels;
    auto buf = torch::empty({out_c, height, width}, torch::kFloat32);
    float* dst = buf.data_ptr<float>();
    int64_t plane = static_cast<int64_t>(width) * height;
    for (int y = 0; y < height; ++y) {
        const unsigned char* s = image + static_cast<size_t>(y) * stride;
        float* d = dst + static_cast<size_t>(y) * width;
        if (channels == 1 && out_c == 1) {
            for (int x = 0; x < width; ++x) d[x] = s[x] / 255.0f;
        } else if (channels == 1 && out_c == 3) {
            for (int x = 0; x < width; ++x) {
                float v = s[x] / 255.0f;
                d[x] = v; d[plane + x] = v; d[2 * plane + x] = v;
            }
        } else if (out_c == 1) {
            for (int x = 0; x < width; ++x) d[x] = ((s[x * 3] * 77 + s[x * 3 + 1] * 150 + s[x * 3 + 2] * 29) >> 8) / 255.0f;
        } else {
            for (int x = 0; x < width; ++x) {
                d[x] = s[x * 3] / 255.0f;
                d[plane + x] = s[x * 3 + 1] / 255.0f;
                d[2 * plane + x] = s[x * 3 + 2] / 255.0f;
            }
        }
    }
    (void)gray;
    return buf.unsqueeze(0);
}

std::vector<unsigned char> read_sample(const Json& item, int& w, int& h, int& ch, int& stride) {
    std::string label = item.get_string("label");
    if (label == "NG" || label == "ng" || label == "Ng") throw std::runtime_error("EfficientAD 訓練只能使用 OK 圖，樣本中含有 NG 圖。");
    w = item.get_int("width");
    h = item.get_int("height");
    ch = item.get_int("channels", 3);
    if (w <= 0 || h <= 0 || w > 65536 || h > 65536 || (ch != 1 && ch != 3)) throw std::runtime_error("EfficientAD 訓練樣本尺寸或通道數無效。");
    stride = item.get_int("imageStride", item.get_int("stride", 0));
    if (stride == 0) stride = w * ch;
    if (stride < w * ch) throw std::runtime_error("EfficientAD 訓練樣本 stride 小於每列有效位元組數。");
    std::vector<uint8_t> bytes;
    std::string error;
    if (!vz::load_u8_image(item, "imagePtr", "imageStride", "imagePath", w, h, ch, bytes, error))
        throw std::runtime_error(error.empty() ? ("找不到 EfficientAD 訓練影像檔：" + item.get_string("imagePath")) : error);
    stride = w * ch;
    return bytes;
}

torch::Tensor prepare_image(const Model& m, const unsigned char* image, int width, int height, int channels, int stride) {
    auto t = to_nchw(image, width, height, channels, stride, m.gray, m.in_ch);
    t = resize_in(t, m.in_h, m.in_w);
    return t.to(m.device);
}

void normalize_teacher(Model& m, torch::Tensor& y) {
    if (m.t_mean.defined() && m.t_std.defined()) y = (y - m.t_mean) / m.t_std.clamp_min(1e-6);
}

torch::Tensor anomaly_maps(Model& m, const torch::Tensor& x, torch::Tensor& map_st, torch::Tensor& map_ae, bool train_ae) {
    torch::Tensor teacher_y;
    {
        torch::NoGradGuard ng;
        teacher_y = m.teacher.forward(x);
        normalize_teacher(m, teacher_y);
    }
    auto student_y = m.student.forward(x);
    int c = m.spec.teacher_out;
    auto dist_st = torch::pow(teacher_y - student_y.narrow(1, 0, c), 2);
    map_st = dist_st.mean(1, true);
    auto ae_y = m.ae.forward(x, train_ae);
    map_ae = torch::pow(ae_y - student_y.narrow(1, c, c), 2).mean(1, true);
    map_st = F::pad(map_st, F::PadFuncOptions({4, 4, 4, 4}));
    map_ae = F::pad(map_ae, F::PadFuncOptions({4, 4, 4, 4}));
    map_st = resize_in(map_st, m.in_h, m.in_w);
    map_ae = resize_in(map_ae, m.in_h, m.in_w);
    return student_y;
}

torch::Tensor quantile_norm(const torch::Tensor& map, double qa, double qb) {
    double den = qb - qa;
    if (!(den > 1e-12)) den = 1e-12;
    return 0.1 * (map - qa) / den;
}

double cpu_quantile(std::vector<float>& v, double q) {
    if (v.empty()) return 0;
    q = std::clamp(q, 0.0, 1.0);
    size_t i = static_cast<size_t>(std::llround(q * static_cast<double>(v.size() - 1)));
    std::nth_element(v.begin(), v.begin() + static_cast<std::ptrdiff_t>(i), v.end());
    return v[i];
}

void append_map(std::vector<float>& dst, const torch::Tensor& map) {
    auto cpu = map.detach().to(torch::kCPU).contiguous().view({-1});
    const float* p = cpu.data_ptr<float>();
    dst.insert(dst.end(), p, p + cpu.numel());
    if (dst.size() > (1u << 22)) {
        std::mt19937 rng(3);
        std::shuffle(dst.begin(), dst.end(), rng);
        dst.resize(1u << 21);
    }
}

torch::Tensor apply_score_scale(const torch::Tensor& raw, const Model& m) {
    return ((raw - m.threshold) * (0.5 / std::max(m.scale, 1e-6)) + 0.5).clamp(0.0, 1.0);
}

void load_model(Model& m, const std::string& path, const torch::Device& device, bool train) {
    auto c = read_container(path);
    if (c.meta.get_string("kind") != "vz-efficientad-model") throw std::runtime_error("這不是訓練完成的 EfficientAD 模型：" + path);
    m.spec = spec_of(c.meta.get_string("modelSize", "small"));
    m.gray = c.meta.get_string("channelMode") == "Gray";
    m.in_ch = m.gray ? 1 : 3;
    m.in_w = std::clamp(c.meta.get_int("inputWidth", 256), 32, 2048);
    m.in_h = std::clamp(c.meta.get_int("inputHeight", 256), 32, 2048);
    m.qa_st = c.meta.get_number("qaSt", 0);
    m.qb_st = c.meta.get_number("qbSt", 1);
    m.qa_ae = c.meta.get_number("qaAe", 0);
    m.qb_ae = c.meta.get_number("qbAe", 1);
    m.threshold = c.meta.get_number("threshold", 0.5);
    m.scale = c.meta.get_number("scale", 0.25);
    if (!(m.threshold > 0) || !(m.scale > 0)) throw std::runtime_error("EfficientAD 模型的校準參數無效。");
    m.device = device;
    m.teacher = build_pdn(m.spec, m.in_ch, m.spec.teacher_out, &c.tensors, "teacher.", device, false, 1);
    m.student = build_pdn(m.spec, m.in_ch, m.spec.teacher_out * 2, &c.tensors, "student.", device, train, 2);
    m.ae = build_ae(m.in_ch, m.spec.teacher_out, &c.tensors, device, train, 3);
    m.t_mean = need(c.tensors, "teacher_mean").to(device);
    m.t_std = need(c.tensors, "teacher_std").to(device);
}

struct CacheEntry {
    std::string path;
    int64_t mtime = 0;
    std::shared_ptr<Model> model;
};
std::mutex g_mu;
// 行程生命期常駐，避免 Windows 結束時靜態解構 CUDA 張量造成 0xC0000409。
CacheEntry& efficientad_cache_storage() {
    static auto* cache = new CacheEntry();
    return *cache;
}
#define g_cache (efficientad_cache_storage())

void invalidate(const std::string& path) {
    std::lock_guard<std::mutex> lock(g_mu);
    if (g_cache.path == path) g_cache = {};
}

std::shared_ptr<Model> acquire(const std::string& path, const DeviceChoice& choice, bool& hit) {
    std::lock_guard<std::mutex> lock(g_mu);
    std::error_code ec;
    auto mt = fs::last_write_time(utf8_to_path(path), ec).time_since_epoch().count();
    if (g_cache.model && g_cache.path == path && g_cache.mtime == mt && g_cache.model->device == choice.device) {
        hit = true;
        return g_cache.model;
    }
    auto m = std::make_shared<Model>();
    load_model(*m, path, choice.device, false);
    g_cache = {path, mt, m};
    hit = false;
    return m;
}

}  // namespace

void release_infer_cache(const std::string& weights) {
    invalidate(weights);
}

bool requested(const Json& cfg) { return lower(cfg.get_string("architecture")) == "efficientad"; }

bool is_model_file(const std::string& path) {
    if (path.empty()) return false;
    std::ifstream in(utf8_to_path(path), std::ios::binary);
    char magic[8] = {};
    return in.read(magic, 8) && std::memcmp(magic, kMagic, 8) == 0;
}

void refresh_stale_best(const std::string& weights) {
    try {
        auto b = best_path(weights);
        if (is_model_file(b) && !is_model_file(weights)) {
            fs::copy_file(utf8_to_path(weights), utf8_to_path(b), fs::copy_options::overwrite_existing);
            invalidate(b);
        }
    } catch (...) {
    }
}

EngineResult train(const Json& cfg, const Json& samples_json, const std::string& output_dir,
                   volatile int* stop_flag, vz_progress_cb progress, void* user, bool classification) {
    std::string dev_name = "CPU";
    int last_step = 0;
    auto report = [&](int step, const char* stage, double loss) {
        step = std::clamp(step, 0, 100);
        if (step < last_step) return;
        last_step = step;
        if (progress) {
            std::string j = std::string("{\"stage\":\"") + stage + "\"}";
            progress(step, 100, loss, 0, 0, j.c_str(), user);
        }
    };
    try {
        auto t0 = std::chrono::steady_clock::now();
        const Json& arr = samples_json.has("samples") ? samples_json.get("samples") : samples_json;
        if (arr.type != Json::Type::Array || arr.a.empty()) return fail(1, "EfficientAD 訓練樣本不可為空，且只能使用 OK 圖。");
        std::string out_file = cfg.get_string("weightsOut");
        std::string file_name = classification ? "model.vzucls.pt" : "model.vzuseg.pt";
        if (out_file.empty()) out_file = path_to_utf8(utf8_to_path(output_dir) / file_name);
        std::string mode = cfg.get_string("deviceMode", "auto");
        auto choice = resolve_device(mode, mode != "cpu", false, cfg.get_int("cpuThreads", 0));
        if (!choice.ok) return fail(1, choice.error);
        apply_cpu_threads(choice.cpu_threads);
        dev_name = device_name(choice.device);
        check_stop(stop_flag);

        if (cfg.get_string("trainMode") == "Resume") return fail(1, "EfficientAD 目前沒有中斷續訓，請取消「中斷續訓」後重新訓練。");
        if (cfg.get_string("trainMode") == "Incremental") return fail(1, "EfficientAD 請使用一般訓練重新擬合 student 與 autoencoder。");

        int seed_in = cfg.get_int("seed", 0);
        uint32_t seed = seed_in == 0 ? 17u : static_cast<uint32_t>(seed_in);
        apply_training_seed(seed);
        Spec spec = spec_of(cfg.get_string("modelSize", "small"));
        int epochs = std::clamp(cfg.get_int("epochs", 20), 1, 20000);
        int steps_cfg = cfg.get_int("trainSteps", 0);
        int in_w = std::clamp(cfg.get_int("inputWidth", 256), 256, 2048);
        int in_h = std::clamp(cfg.get_int("inputHeight", 256), 256, 2048);
        bool flip_v = cfg.has("geometry") && cfg.get("geometry").get_bool("flipVertical", false);
        bool flip_h = cfg.has("geometry") && cfg.get("geometry").get_bool("flipHorizontal", false);
        bool rot180 = cfg.has("geometry") && cfg.get("geometry").get_bool("rotate180", false);

        struct Img { std::vector<unsigned char> bytes; int w, h, ch, stride; };
        std::vector<Img> images;
        bool all_gray = true;
        std::string ch_mode = cfg.get_string("channelMode", "auto");
        for (const auto& item : arr.a) {
            Img im;
            im.bytes = read_sample(item, im.w, im.h, im.ch, im.stride);
            if (im.ch != 1) all_gray = false;
            images.push_back(std::move(im));
        }
        bool gray = ch_mode == "Gray" || ch_mode == "Grayscale" || all_gray;
        int in_ch = gray ? 1 : 3;

        Model m;
        m.spec = spec;
        m.gray = gray;
        m.in_ch = in_ch;
        m.in_w = in_w;
        m.in_h = in_h;
        m.device = choice.device;

        std::string tw = cfg.get_string("teacherWeights");
        if (spec.name != "tiny-test") {
            if (tw.empty() || !fs::exists(utf8_to_path(tw)))
                return fail(1, "找不到 EfficientAD teacher 權重" + (tw.empty() ? std::string() : "：" + tw) + "。");
            auto tc = read_container(tw);
            if (tc.meta.get_string("kind") != "vz-efficientad-teacher") return fail(1, "指定的檔案不是 EfficientAD teacher 權重：" + tw);
            if (lower(tc.meta.get_string("modelSize")) != spec.name)
                return fail(1, "EfficientAD teacher 尺寸（" + tc.meta.get_string("modelSize") + "）與選擇的尺寸（" + spec.name + "）不符。");
            m.teacher = build_pdn(spec, in_ch, spec.teacher_out, &tc.tensors, "", choice.device, false, seed);
        } else if (!tw.empty() && fs::exists(utf8_to_path(tw))) {
            auto tc = read_container(tw);
            m.teacher = build_pdn(spec, in_ch, spec.teacher_out, &tc.tensors, "", choice.device, false, seed);
        } else {
            m.teacher = build_pdn(spec, in_ch, spec.teacher_out, nullptr, "", choice.device, false, seed);
        }
        m.student = build_pdn(spec, in_ch, spec.teacher_out * 2, nullptr, "", choice.device, true, seed + 1);
        m.ae = build_ae(in_ch, spec.teacher_out, nullptr, choice.device, true, seed + 2);

        auto load_one = [&](const Img& im, std::mt19937& rng) {
            auto x = to_nchw(im.bytes.data(), im.w, im.h, im.ch, im.stride, gray, in_ch);
            x = resize_in(x, in_h, in_w);
            if (flip_h && (rng() & 1)) x = torch::flip(x, {3});
            if (flip_v && (rng() & 1)) x = torch::flip(x, {2});
            if (rot180 && (rng() & 1)) x = torch::flip(x, {2, 3});
            return x.to(choice.device);
        };

        report(2, "teacher-stats", 0);
        {
            torch::NoGradGuard ng;
            torch::Tensor sum, sumsq;
            int64_t count = 0;
            std::mt19937 rng(seed);
            for (const auto& im : images) {
                check_stop(stop_flag);
                auto y = m.teacher.forward(load_one(im, rng));
                auto flat = y.permute({1, 0, 2, 3}).contiguous().view({y.size(1), -1});
                auto s = flat.sum(1);
                auto q = flat.pow(2).sum(1);
                sum = sum.defined() ? sum + s : s;
                sumsq = sumsq.defined() ? sumsq + q : q;
                count += flat.size(1);
            }
            auto mean = (sum / static_cast<double>(count)).view({1, spec.teacher_out, 1, 1});
            auto var = (sumsq / static_cast<double>(count)) - mean.view({-1}).pow(2);
            m.t_mean = mean;
            m.t_std = var.clamp_min(1e-8).sqrt().view({1, spec.teacher_out, 1, 1});
        }

        auto params = m.student.params();
        auto ae_params = m.ae.params();
        params.insert(params.end(), ae_params.begin(), ae_params.end());
        torch::optim::Adam opt(params, torch::optim::AdamOptions(1e-4).weight_decay(1e-5));
        int total_steps = steps_cfg > 0 ? steps_cfg : std::max(epochs * static_cast<int>(images.size()), epochs);
        if (spec.name == "tiny-test" && steps_cfg <= 0) total_steps = std::max(8, std::min(total_steps, 24));
        std::mt19937 rng(seed + 7);
        std::uniform_int_distribution<int> pick(0, static_cast<int>(images.size()) - 1);
        double last_loss = 0;
        std::ostringstream curve;
        curve << "[";
        for (int step = 1; step <= total_steps; ++step) {
            check_stop(stop_flag);
            auto x = load_one(images[static_cast<size_t>(pick(rng))], rng);
            opt.zero_grad();
            torch::Tensor teacher_y;
            {
                torch::NoGradGuard ng;
                teacher_y = m.teacher.forward(x);
                normalize_teacher(m, teacher_y);
            }
            auto student_y = m.student.forward(x);
            int c = spec.teacher_out;
            auto dist = torch::pow(teacher_y - student_y.narrow(1, 0, c), 2).flatten();
            double q = 0.999;
            auto kth = std::max<int64_t>(1, static_cast<int64_t>(std::ceil((1.0 - q) * dist.numel())));
            auto hard = std::get<0>(dist.topk(std::min(kth, dist.numel())));
            auto loss_st = hard.mean();
            auto aug = x;
            double coef = 0.8 + 0.4 * (rng() / static_cast<double>(rng.max()));
            aug = (aug * coef).clamp(0, 1);
            torch::Tensor teacher_aug;
            {
                torch::NoGradGuard ng;
                teacher_aug = m.teacher.forward(aug);
                normalize_teacher(m, teacher_aug);
            }
            auto ae_y = m.ae.forward(aug, true);
            auto student_aug = m.student.forward(aug);
            auto loss_ae = torch::pow(teacher_aug - ae_y, 2).mean();
            auto loss_stae = torch::pow(ae_y - student_aug.narrow(1, c, c), 2).mean();
            auto loss = loss_st + loss_ae + loss_stae;
            loss.backward();
            opt.step();
            last_loss = loss.item<double>();
            int pct = 5 + static_cast<int>(80.0 * step / total_steps);
            report(pct, "train", last_loss);
            if (step == total_steps || step % std::max(1, total_steps / 10) == 0) {
                if (curve.str().size() > 1) curve << ",";
                curve << "{\"epoch\":" << step << ",\"loss\":" << last_loss << "}";
            }
        }
        curve << "]";

        report(88, "quantile", last_loss);
        std::vector<float> maps_st, maps_ae, img_scores;
        {
            torch::NoGradGuard ng;
            std::mt19937 rng2(seed);
            for (const auto& im : images) {
                check_stop(stop_flag);
                auto x = load_one(im, rng2);
                torch::Tensor map_st, map_ae;
                anomaly_maps(m, x, map_st, map_ae, false);
                append_map(maps_st, map_st);
                append_map(maps_ae, map_ae);
            }
        }
        m.qa_st = cpu_quantile(maps_st, 0.9);
        m.qb_st = std::max(cpu_quantile(maps_st, 0.995), m.qa_st + 1e-6);
        m.qa_ae = cpu_quantile(maps_ae, 0.9);
        m.qb_ae = std::max(cpu_quantile(maps_ae, 0.995), m.qa_ae + 1e-6);

        {
            torch::NoGradGuard ng;
            std::mt19937 rng2(seed);
            for (const auto& im : images) {
                auto x = load_one(im, rng2);
                torch::Tensor map_st, map_ae;
                anomaly_maps(m, x, map_st, map_ae, false);
                auto comb = 0.5 * quantile_norm(map_st, m.qa_st, m.qb_st) + 0.5 * quantile_norm(map_ae, m.qa_ae, m.qb_ae);
                img_scores.push_back(comb.max().item<float>());
            }
        }
        std::sort(img_scores.begin(), img_scores.end());
        double mu = std::accumulate(img_scores.begin(), img_scores.end(), 0.0) / img_scores.size();
        double var = 0;
        for (double s : img_scores) var += (s - mu) * (s - mu);
        double sd = std::sqrt(var / img_scores.size());
        double p95 = img_scores[static_cast<size_t>(std::ceil(0.95 * img_scores.size())) - 1];
        m.threshold = std::max(std::max(p95, mu + 2.0 * sd) * 1.05, 1e-4);
        m.scale = std::max(m.threshold - mu, m.threshold * 0.25);

        Tensors out;
        m.teacher.collect(out, "teacher.");
        m.student.collect(out, "student.");
        m.ae.collect(out);
        out["teacher_mean"] = m.t_mean;
        out["teacher_std"] = m.t_std;
        std::ostringstream meta;
        meta << std::setprecision(9)
             << "\"kind\":\"vz-efficientad-model\",\"version\":1,\"modelSize\":\"" << spec.name
             << "\",\"channelMode\":\"" << (gray ? "Gray" : "Color")
             << "\",\"inputWidth\":" << in_w << ",\"inputHeight\":" << in_h
             << ",\"teacherOut\":" << spec.teacher_out
             << ",\"trainImages\":" << images.size()
             << ",\"trainSteps\":" << total_steps
             << ",\"qaSt\":" << m.qa_st << ",\"qbSt\":" << m.qb_st
             << ",\"qaAe\":" << m.qa_ae << ",\"qbAe\":" << m.qb_ae
             << ",\"threshold\":" << m.threshold << ",\"scale\":" << m.scale
             << ",\"lastLoss\":" << last_loss;
        fs::create_directories(utf8_to_path(output_dir));
        write_container(out_file, meta.str(), out);
        auto best = best_path(out_file);
        fs::copy_file(utf8_to_path(out_file), utf8_to_path(best), fs::copy_options::overwrite_existing);
        invalidate(out_file);
        invalidate(best);
        std::error_code ec;
        if (classification) fs::remove(utf8_to_path(output_dir) / "latent-center.json", ec);
        {
            std::ofstream mf(utf8_to_path(output_dir) / "model-meta.json");
            mf << "{\"format\":\"vzmodel\",\"architecture\":\"efficientad\"," << json_finite(meta.str().substr(meta.str().find("\"modelSize\"")))
               << ",\"logicDefect\":false,\"maxPrecision\":1,\"scoreMax\":1,\"weightsFile\":\""
               << json_escape(path_to_utf8(utf8_to_path(out_file).filename())) << "\"}";
        }
        report(100, "done", last_loss);
        std::ostringstream os;
        os << "{\"ok\":true,\"stopped\":false,\"savedCheckpoint\":true,\"architecture\":\"efficientad\",\"efficientad\":{"
           << meta.str() << "},\"epochsFinished\":" << epochs << ",\"targetEpochs\":" << epochs
           << ",\"lastLoss\":" << last_loss << ",\"scoreMax\":1,\"totalMs\":" << ms_since(t0)
           << ",\"device\":\"" << json_escape(dev_name) << "\",\"deviceMessage\":\"" << json_escape(choice.message)
           << "\",\"fp16\":false,\"curves\":" << curve.str() << "}";
        EngineResult r;
        r.json = os.str();
        return r;
    } catch (const Stopped&) {
        EngineResult r;
        r.json = "{\"ok\":true,\"stopped\":true,\"savedCheckpoint\":false,\"architecture\":\"efficientad\",\"epochsFinished\":0,\"targetEpochs\":1,\"lastLoss\":0,\"device\":\"" +
                 json_escape(dev_name) + "\",\"fp16\":false,\"curves\":[]}";
        return r;
    } catch (const std::exception& ex) {
        return fail(3, std::string("EfficientAD 訓練失敗：") + ex.what());
    }
}

EngineResult infer(const Json& cfg, const unsigned char* image, int width, int height, int channels,
                   float* out, int out_len, bool classification) {
    if (!image || width <= 0 || height <= 0 || (channels != 1 && channels != 3)) return fail(1, "EfficientAD 推理影像尺寸或通道數無效。");
    if ((!classification && !out) || (out && out_len < static_cast<int64_t>(width) * height)) return fail(1, "EfficientAD 推理輸出緩衝區無效。");
    std::string weights = cfg.get_string("weights");
    std::error_code ec;
    if (weights.empty() || !fs::exists(utf8_to_path(weights), ec)) return fail(1, "找不到 EfficientAD 模型檔：" + weights);
    try {
        auto t0 = std::chrono::steady_clock::now();
        std::string mode = cfg.get_string("deviceMode", "auto");
        auto choice = resolve_device(mode, mode != "cpu", false, cfg.get_int("cpuThreads", 0));
        if (!choice.ok) return fail(1, choice.error);
        apply_cpu_threads(choice.cpu_threads);
        c10::InferenceMode guard;
        bool hit = false;
        auto m = acquire(weights, choice, hit);
        auto x = prepare_image(*m, image, width, height, channels, cfg.get_int("stride", 0));
        torch::Tensor map_st, map_ae;
        anomaly_maps(*m, x, map_st, map_ae, false);
        auto comb = 0.5 * quantile_norm(map_st, m->qa_st, m->qb_st) + 0.5 * quantile_norm(map_ae, m->qa_ae, m->qb_ae);
        auto norm = apply_score_scale(comb, *m);
        auto grid_max = norm.max(), raw_max = comb.max();
        torch::Tensor up;
        if (out) up = resize_in(norm, height, width).contiguous();
        auto head = torch::stack({out ? up.max() : grid_max, raw_max});
        auto all = (out ? torch::cat({head, up.flatten()}) : head).to(torch::kCPU).contiguous();
        const float* p = all.data_ptr<float>();
        double score = p[0], raw = p[1];
        size_t n = static_cast<size_t>(width) * height;
        if (out) std::memcpy(out, p + 2, n * sizeof(float));
        std::ostringstream os;
        os << "{\"ok\":true,\"architecture\":\"efficientad\"";
        if (classification) {
            double thr = cfg.get_number("ngThreshold", 0.5);
            double radius = cfg.get_number("defectRadius", 0);
            if (cfg.get_bool("autoRadius", radius <= 0)) {
                double frac = 0;
                if (out) {
                    size_t hot = 0;
                    for (size_t i = 0; i < n; ++i) hot += out[i] >= thr;
                    frac = static_cast<double>(hot) / static_cast<double>(n);
                }
                radius = std::max(2.0, std::sqrt(std::max(1.0, frac * static_cast<double>(n)) / 3.14159265));
            }
            bool ng = score >= thr;
            os << ",\"score\":" << score << ",\"reconScore\":0,\"latentDistance\":" << score
               << ",\"judgment\":\"" << (ng ? "NG" : "OK") << "\",\"ng\":" << (ng ? "true" : "false") << ",\"defectRadius\":" << radius;
        } else {
            os << ",\"imageScore\":" << score << ",\"scoreMax\":1";
        }
        os << ",\"rawDistance\":" << raw << ",\"device\":\"" << json_escape(device_name(choice.device))
           << "\",\"deviceMessage\":\"" << json_escape(choice.message) << "\",\"fp16\":false,\"modelCacheHit\":" << (hit ? "true" : "false")
           << ",\"elapsedMs\":" << ms_since(t0) << "}";
        EngineResult r;
        r.json = os.str();
        return r;
    } catch (const std::exception& ex) {
        return fail(3, std::string("EfficientAD 推理失敗：") + ex.what());
    }
}

}  // namespace vz::efficientad
