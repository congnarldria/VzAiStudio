// PatchCore 異常偵測（LibTorch C++ 自行實作）。
// 演算法概念參考 Anomalib（Apache-2.0）的 PatchCore 與原始論文 Towards Total Recall in Industrial Anomaly Detection：
// 預訓練 ResNet 取 layer2／layer3 → 3x3 平均池化 → 串接 → 貪婪 k-center coreset → 最近鄰歐氏距離。
// 骨幹網路結構對應 torchvision ResNet（BSD-3-Clause），Conv 與 BatchNorm 已折疊。

#include "vz_patchcore.h"
#include "vz_pixel_load.h"
#include "vz_torch_runtime.h"

#include <torch/torch.h>
#include <ATen/ops/_upsample_bilinear2d_aa.h>

#include <algorithm>
#include <cctype>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <functional>
#include <iomanip>
#include <initializer_list>
#include <limits>
#include <list>
#include <map>
#include <memory>
#include <mutex>
#include <numeric>
#include <random>
#include <sstream>
#include <stdexcept>
#include <vector>

namespace vz::patchcore {
namespace {

namespace fs = std::filesystem;
namespace F = torch::nn::functional;
using Tensors = std::map<std::string, torch::Tensor>;

const char kMagic[8] = {'V', 'Z', 'P', 'A', 'T', 'C', 'H', '1'};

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

// ---------- 容器格式：8 位元組標記＋uint32 標頭長度＋JSON 標頭＋依序排列的 float32 資料 ----------

struct Container {
    Json meta;
    Tensors tensors;
};

Container read_container(const std::string& path) {
    std::ifstream in(utf8_to_path(path), std::ios::binary);
    if (!in) throw std::runtime_error("無法讀取 PatchCore 檔案：" + path);
    in.seekg(0, std::ios::end);
    uint64_t total = static_cast<uint64_t>(in.tellg());
    in.seekg(0, std::ios::beg);
    char magic[8] = {};
    uint32_t len = 0;
    in.read(magic, 8);
    in.read(reinterpret_cast<char*>(&len), 4);
    if (!in || std::memcmp(magic, kMagic, 8) != 0) throw std::runtime_error("不是有效的 PatchCore 權重檔：" + path);
    if (len == 0 || len > (16u << 20) || 12ull + len > total) throw std::runtime_error("PatchCore 權重檔標頭損毀：" + path);
    std::string header(len, '\0');
    in.read(header.data(), len);
    Container c;
    std::string err;
    c.meta = Json::parse(header, err);
    if (!err.empty()) throw std::runtime_error("PatchCore 權重檔標頭無法解析：" + err);
    if (c.meta.get_int("version", 0) != 1) throw std::runtime_error("不支援的 PatchCore 權重檔版本：" + path);
    uint64_t remain = total - 12 - len;
    for (const auto& d : c.meta.get("tensors").a) {
        std::vector<int64_t> shape;
        uint64_t count = 1;
        for (const auto& s : d.get("shape").a) {
            if (!(s.n >= 1 && s.n <= 1e8)) throw std::runtime_error("PatchCore 張量尺寸無效：" + path);
            int64_t v = static_cast<int64_t>(s.n);
            count *= static_cast<uint64_t>(v);
            if (count * 4 > remain) throw std::runtime_error("PatchCore 權重檔內容不完整：" + path);
            shape.push_back(v);
        }
        if (shape.empty() || shape.size() > 4 || count * 4 > remain) throw std::runtime_error("PatchCore 張量資料無效：" + path);
        auto t = torch::empty(shape, torch::kFloat32);
        in.read(reinterpret_cast<char*>(t.data_ptr<float>()), static_cast<std::streamsize>(count * 4));
        if (!in) throw std::runtime_error("PatchCore 權重檔讀取中斷：" + path);
        remain -= count * 4;
        c.tensors[d.get_string("name")] = t;
    }
    return c;
}

/// 先寫暫存檔再替換，寫到一半失敗不會破壞既有模型。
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
        if (!out) throw std::runtime_error("無法寫入 PatchCore 模型檔：" + path);
        out.write(kMagic, 8);
        out.write(reinterpret_cast<const char*>(&len), 4);
        out.write(header.data(), len);
        for (const auto& kv : tensors) {
            auto t = kv.second.to(torch::kCPU, torch::kFloat32).contiguous();
            out.write(reinterpret_cast<const char*>(t.data_ptr<float>()), static_cast<std::streamsize>(t.numel() * 4));
        }
        out.flush();
        if (!out) throw std::runtime_error("寫入 PatchCore 模型檔失敗（磁碟空間可能不足）：" + path);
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
    if (it == t.end()) throw std::runtime_error("PatchCore 權重缺少張量：" + name);
    return it->second;
}

// ---------- 骨幹網路 ----------

struct Spec {
    std::string name;
    bool bottleneck;
    int layers[3];
    int width;       // layer1 的基本寬度
    int default_dim; // 預設特徵維度
};

Spec spec_of(const std::string& name) {
    if (name == "resnet18") return {name, false, {2, 2, 2}, 64, 192};
    if (name == "wide_resnet50_2") return {name, true, {3, 4, 6}, 64, 256};
    // 迷你骨幹僅供自動化煙霧測試，不會出現在介面選項。
    if (name == "tiny-test") return {name, false, {1, 1, 1}, 8, 32};
    throw std::runtime_error("不支援的 PatchCore 骨幹網路：" + name);
}

struct Conv {
    torch::Tensor w, b;
    int stride = 1, pad = 0;
    torch::Tensor run(const torch::Tensor& x) const { return at::conv2d(x, w, b, {stride, stride}, {pad, pad}); }
};

Conv conv_of(Tensors& used, const Tensors& src, const std::string& p, int in_c, int out_c, int k, int stride) {
    Conv c;
    c.w = need(src, p + ".weight");
    c.b = need(src, p + ".bias");
    if (c.w.dim() != 4 || c.w.size(0) != out_c || c.w.size(1) != in_c || c.w.size(2) != k || c.w.size(3) != k ||
        c.b.dim() != 1 || c.b.size(0) != out_c)
        throw std::runtime_error("PatchCore 權重張量形狀與骨幹網路不符：" + p);
    used[p + ".weight"] = c.w;
    used[p + ".bias"] = c.b;
    c.stride = stride;
    c.pad = k / 2;
    return c;
}

struct Block {
    std::vector<Conv> convs;
    Conv down;
    bool has_down = false;
};

torch::Tensor resize(const torch::Tensor& x, int64_t h, int64_t w) {
    if (x.size(2) == h && x.size(3) == w) return x;
    return F::interpolate(x, F::InterpolateFuncOptions().size(std::vector<int64_t>{h, w}).mode(torch::kBilinear).align_corners(false));
}

struct Model {
    std::string backbone;
    bool gray = false;
    int in_w = 256, in_h = 256;
    Conv stem;
    std::vector<Block> layer[3];
    Tensors weights;  // CPU 上的原始折疊權重，存檔用
    torch::Tensor proj;   // [C, D]，未定義表示不降維
    torch::Tensor mean, inv_std, blur;
    torch::Tensor bank, bank_sq;
    double threshold = 1, scale = 1;
    int raw_dim = 0;
    torch::Device device{torch::kCPU};
};

void build_backbone(Model& m, const Spec& s, const Tensors& src) {
    m.backbone = s.name;
    m.weights.clear();
    m.stem = conv_of(m.weights, src, "conv1", 3, s.width, 7, 2);
    int in_c = s.width, planes = s.width;
    int expand = s.bottleneck ? 4 : 1;
    for (int l = 0; l < 3; ++l, planes *= 2) {
        m.layer[l].clear();
        int out_c = planes * expand;
        for (int i = 0; i < s.layers[l]; ++i) {
            std::string p = "layer" + std::to_string(l + 1) + "." + std::to_string(i) + ".";
            int st = (l > 0 && i == 0) ? 2 : 1;
            Block b;
            if (s.bottleneck) {
                int mid = planes * 2;  // wide_resnet50_2 的寬度倍率為 2
                b.convs.push_back(conv_of(m.weights, src, p + "conv1", in_c, mid, 1, 1));
                b.convs.push_back(conv_of(m.weights, src, p + "conv2", mid, mid, 3, st));
                b.convs.push_back(conv_of(m.weights, src, p + "conv3", mid, out_c, 1, 1));
            } else {
                b.convs.push_back(conv_of(m.weights, src, p + "conv1", in_c, out_c, 3, st));
                b.convs.push_back(conv_of(m.weights, src, p + "conv2", out_c, out_c, 3, 1));
            }
            if (st != 1 || in_c != out_c) {
                b.down = conv_of(m.weights, src, p + "down", in_c, out_c, 1, st);
                b.has_down = true;
            }
            m.layer[l].push_back(b);
            in_c = out_c;
        }
    }
    m.raw_dim = s.width * expand * 6;
}

void to_device(Model& m, const torch::Device& dev) {
    m.device = dev;
    auto mv = [&](Conv& c) { c.w = c.w.to(dev); c.b = c.b.to(dev); };
    mv(m.stem);
    for (auto& l : m.layer)
        for (auto& b : l) {
            for (auto& c : b.convs) mv(c);
            if (b.has_down) mv(b.down);
        }
    auto opt = torch::TensorOptions().dtype(torch::kFloat32).device(dev);
    m.mean = torch::tensor({0.485f, 0.456f, 0.406f}).view({1, 3, 1, 1}).to(dev);
    m.inv_std = (1.0 / torch::tensor({0.229f, 0.224f, 0.225f})).view({1, 3, 1, 1}).to(dev);
    // 特徵格點間距為 8 個輸入像素，sigma 0.6 格約等於輸入尺度 sigma 4.8。
    std::vector<float> k(9);
    float sum = 0;
    for (int y = -1; y <= 1; ++y)
        for (int x = -1; x <= 1; ++x) sum += (k[(y + 1) * 3 + x + 1] = std::exp(-(x * x + y * y) / (2.0f * 0.36f)));
    for (auto& v : k) v /= sum;
    m.blur = torch::tensor(k).view({1, 1, 3, 3}).to(opt);
    if (m.proj.defined()) m.proj = m.proj.to(dev);
}

void set_bank(Model& m, const torch::Tensor& bank) {
    m.bank = bank.to(m.device).contiguous();
    m.bank_sq = m.bank.pow(2).sum(1);
}

torch::Tensor run_layer(const std::vector<Block>& layer, torch::Tensor x) {
    for (const auto& b : layer) {
        torch::Tensor y = x;
        for (size_t i = 0; i + 1 < b.convs.size(); ++i) y = b.convs[i].run(y).relu_();
        y = b.convs.back().run(y);
        auto id = b.has_down ? b.down.run(x) : x;
        x = y.add_(id).relu_();
    }
    return x;
}

/// 單層特徵投影成 [N, H*W, d]。
torch::Tensor project(const torch::Tensor& f, const torch::Tensor& proj) {
    auto p = at::avg_pool2d(f, {3, 3}, {1, 1}, {1, 1});  // count_include_pad=true，與原版一致
    auto flat = p.flatten(2).transpose(1, 2);            // [N, HW, C]
    return proj.defined() ? torch::matmul(flat, proj) : flat;
}

/// 輸入 [N,C,H,W] 0..1，輸出 [N, gh*gw, D]。
torch::Tensor embed(const Model& m, torch::Tensor x, int64_t& gh, int64_t& gw) {
    x = x.to(m.device);
    // 預訓練骨幹吃 3 通道；灰階在正規化時才展開，結果與 R=G=B 的彩色輸入完全相同。
    x = (x - m.mean) * m.inv_std;
    x = at::max_pool2d(m.stem.run(x).relu_(), {3, 3}, {2, 2}, {1, 1});
    x = run_layer(m.layer[0], x);
    auto f2 = run_layer(m.layer[1], x);
    auto f3 = run_layer(m.layer[2], f2);
    gh = f2.size(2);
    gw = f2.size(3);
    int64_t c2 = f2.size(1), c3 = f3.size(1);
    torch::Tensor e2, e3;
    if (m.proj.defined()) {
        // 投影是線性運算，先在各層原解析度投影再放大相加，與串接後投影等價且較省。
        e2 = project(f2, m.proj.narrow(0, 0, c2));
        e3 = project(f3, m.proj.narrow(0, c2, c3));
    } else {
        e2 = project(f2, {});
        e3 = project(f3, {});
    }
    auto up = resize(e3.transpose(1, 2).reshape({x.size(0), e3.size(2), f3.size(2), f3.size(3)}), gh, gw).flatten(2).transpose(1, 2);
    return m.proj.defined() ? e2 + up : torch::cat({e2, up}, 2);
}

/// 每個查詢到記憶庫的最近鄰歐氏距離。分塊計算以限制暫存記憶體。
torch::Tensor nearest(const torch::Tensor& q, const torch::Tensor& bank, const torch::Tensor& bank_sq, int rank = 0) {
    int64_t n = q.size(0);
    int64_t chunk = std::max<int64_t>(64, std::min<int64_t>(4096, (16 << 20) / std::max<int64_t>(1, bank.size(0))));
    auto bt = bank.t();
    std::vector<torch::Tensor> parts;
    for (int64_t i = 0; i < n; i += chunk) {
        auto c = q.narrow(0, i, std::min(chunk, n - i));
        auto d = torch::addmm(bank_sq.unsqueeze(0), c, bt, 1.0, -2.0);
        d.add_(c.pow(2).sum(1, true));
        parts.push_back(rank == 0 ? std::get<0>(d.min(1)) : std::get<0>(d.kthvalue(rank + 1, 1)));
    }
    return (parts.size() == 1 ? parts[0] : torch::cat(parts)).clamp_min(0).sqrt();
}

torch::Tensor smooth(const Model& m, const torch::Tensor& d, int64_t gh, int64_t gw) {
    auto g = d.reshape({-1, 1, gh, gw});
    return at::conv2d(at::replication_pad2d(g, {1, 1, 1, 1}), m.blur);
}

torch::Tensor random_projection(int64_t rows, int64_t cols, std::mt19937& rng) {
    auto t = torch::empty({rows * cols}, torch::kFloat32);
    float* p = t.data_ptr<float>();
    // 自行實作 Box-Muller，避免不同平台 std::normal_distribution 結果不一。
    double gain = 1.0 / std::sqrt(static_cast<double>(cols));
    for (int64_t i = 0; i < rows * cols; ++i) {
        double u1 = (static_cast<double>(rng()) + 1.0) / 4294967297.0;
        double u2 = static_cast<double>(rng()) / 4294967296.0;
        p[i] = static_cast<float>(std::sqrt(-2.0 * std::log(u1)) * std::cos(6.283185307179586 * u2) * gain);
    }
    return t.view({rows, cols});
}

/// 貪婪 k-center coreset：每次挑離已選集合最遠的點。
torch::Tensor kcenter(const torch::Tensor& feats, int64_t k, std::mt19937& rng, volatile int* stop,
                      const std::function<void(int64_t)>& tick) {
    int64_t n = feats.size(0);
    if (k >= n) return torch::arange(n, torch::TensorOptions().dtype(torch::kLong).device(feats.device()));
    auto f = feats;
    if (f.size(1) > 64) f = torch::matmul(f, random_projection(f.size(1), 64, rng).to(f.device()));
    f = f.contiguous();
    int64_t start = rng() % static_cast<uint32_t>(n);
    if (f.device().is_cpu()) {
        // CPU 上逐步呼叫張量運算的開銷偏高，改用單一融合迴圈。
        int64_t d = f.size(1);
        const float* fp = f.data_ptr<float>();
        std::vector<float> csq(static_cast<size_t>(n), 0.f), dist(static_cast<size_t>(n), std::numeric_limits<float>::infinity());
        for (int64_t i = 0; i < n; ++i)
            for (int64_t j = 0; j < d; ++j) csq[i] += fp[i * d + j] * fp[i * d + j];
        auto res = torch::empty({k}, torch::kLong);
        int64_t* rp = res.data_ptr<int64_t>();
        int64_t c = start;
        for (int64_t it = 0; it < k; ++it) {
            rp[it] = c;
            dist[c] = -1.f;
            const float* cp = fp + c * d;
            float cs = csq[c];
            int64_t next = 0;
            // 變數不可命名為 far：MSVC 會先含入 windows.h，far 是空白巨集，編不過。
            float farDist = -2.f;
            for (int64_t i = 0; i < n; ++i) {
                if (dist[i] < 0) continue;
                const float* q = fp + i * d;
                float acc[4] = {0, 0, 0, 0};
                int64_t j = 0;
                for (; j + 4 <= d; j += 4)
                    for (int u = 0; u < 4; ++u) acc[u] += q[j + u] * cp[j + u];
                float dot = acc[0] + acc[1] + acc[2] + acc[3];
                for (; j < d; ++j) dot += q[j] * cp[j];
                float v = std::max(0.f, csq[i] + cs - 2 * dot);
                if (v < dist[i]) dist[i] = v;
                if (dist[i] > farDist) { farDist = dist[i]; next = i; }
            }
            c = next;
            if ((it & 63) == 63) {
                check_stop(stop);
                tick(it + 1);
            }
        }
        return res;
    }
    auto sq = f.pow(2).sum(1);
    auto idx_opt = torch::TensorOptions().dtype(torch::kLong).device(f.device());
    auto chosen = torch::empty({k}, idx_opt);
    auto cur = torch::full({1}, start, idx_opt);
    auto best = torch::full({n}, std::numeric_limits<float>::infinity(), f.options());
    for (int64_t i = 0; i < k; ++i) {
        chosen.narrow(0, i, 1).copy_(cur);
        auto c = f.index_select(0, cur);
        auto d = sq - 2.0 * torch::matmul(c, f.t()).squeeze(0) + c.pow(2).sum();
        at::minimum_out(best, best, d);
        best.index_fill_(0, cur, -1.0f);  // 防止數值誤差造成重複挑選
        cur = best.argmax().view({1});
        if ((i & 63) == 63) {
            check_stop(stop);
            tick(i + 1);
        }
    }
    return chosen;
}

// ---------- 影像讀入 ----------

/// 讀入 1ch／3ch 影像，支援每列 stride（含 BMP 補齊位元組），回傳 [C,H,W] 0..1。
torch::Tensor to_input(const Model& m, const unsigned char* img, int w, int h, int ch, int stride) {
    int row = w * ch;
    if (stride <= 0) stride = row;
    if (stride < row) throw std::runtime_error("影像 stride 小於每列有效位元組數。");
    int out_c = m.gray ? 1 : ch;
    auto buf = torch::empty({out_c, h, w}, torch::kFloat32);
    float* dst = buf.data_ptr<float>();
    size_t plane = static_cast<size_t>(w) * h;
    for (int y = 0; y < h; ++y) {
        const unsigned char* s = img + static_cast<size_t>(y) * stride;
        float* d = dst + static_cast<size_t>(y) * w;
        if (ch == 1) {
            for (int x = 0; x < w; ++x) d[x] = s[x] / 255.0f;
        } else if (out_c == 1) {
            for (int x = 0; x < w; ++x) d[x] = ((s[x * 3] * 77 + s[x * 3 + 1] * 150 + s[x * 3 + 2] * 29) >> 8) / 255.0f;
        } else {
            for (int x = 0; x < w; ++x) {
                d[x] = s[x * 3] / 255.0f;
                d[plane + x] = s[x * 3 + 1] / 255.0f;
                d[2 * plane + x] = s[x * 3 + 2] / 255.0f;
            }
        }
    }
    auto t = buf.unsqueeze(0);
    if (w != m.in_w || h != m.in_h) {
        t = t.to(m.device);
        // 縮小時使用抗鋸齒，固定節距的螺紋不會因取樣相位不同而忽高忽低。
        if (w > m.in_w || h > m.in_h) t = at::_upsample_bilinear2d_aa(t, {m.in_h, m.in_w}, false).clamp(0, 1);
        else t = resize(t, m.in_h, m.in_w);
    }
    t = t.squeeze(0);
    return t;
}

std::vector<unsigned char> read_sample(const Json& item, int& w, int& h, int& ch, int& stride) {
    std::string label = item.get_string("label");
    if (label == "NG" || label == "ng" || label == "Ng") throw std::runtime_error("PatchCore 訓練只能使用 OK 圖，樣本中含有 NG 圖。");
    w = item.get_int("width");
    h = item.get_int("height");
    ch = item.get_int("channels", 3);
    if (w <= 0 || h <= 0 || w > 65536 || h > 65536 || (ch != 1 && ch != 3)) throw std::runtime_error("PatchCore 訓練樣本尺寸或通道數無效。");
    stride = item.get_int("imageStride", item.get_int("stride", 0));
    if (stride == 0) stride = w * ch;
    if (stride < w * ch) throw std::runtime_error("PatchCore 訓練樣本 stride 小於每列有效位元組數。");
    std::vector<uint8_t> bytes;
    std::string error;
    if (!vz::load_u8_image(item, "imagePtr", "imageStride", "imagePath", w, h, ch, bytes, error))
        throw std::runtime_error(error.empty() ? ("找不到 PatchCore 訓練影像檔：" + item.get_string("imagePath")) : error);
    stride = w * ch;
    return bytes;
}

void load_model(Model& m, const std::string& path) {
    auto c = read_container(path);
    if (c.meta.get_string("kind") != "vz-patchcore-model") throw std::runtime_error("這不是訓練完成的 PatchCore 模型：" + path);
    build_backbone(m, spec_of(c.meta.get_string("backbone")), c.tensors);
    m.gray = c.meta.get_string("channelMode") == "Gray";
    m.in_w = std::clamp(c.meta.get_int("inputWidth", 256), 32, 2048);
    m.in_h = std::clamp(c.meta.get_int("inputHeight", 256), 32, 2048);
    m.threshold = c.meta.get_number("threshold", 0);
    m.scale = c.meta.get_number("scale", 0);
    if (!(m.threshold > 0) || !(m.scale > 0)) throw std::runtime_error("PatchCore 模型的校準參數無效。");
    auto it = c.tensors.find("projection");
    int64_t dim = m.raw_dim;
    if (it != c.tensors.end()) {
        m.proj = it->second;
        if (m.proj.dim() != 2 || m.proj.size(0) != m.raw_dim) throw std::runtime_error("PatchCore 投影矩陣形狀無效。");
        dim = m.proj.size(1);
    }
    m.bank = need(c.tensors, "memory_bank");
    if (m.bank.dim() != 2 || m.bank.size(1) != dim) throw std::runtime_error("PatchCore 記憶庫形狀無效。");
}

// ---------- 推論快取：鎖只保護查表，推論本身不持有任何跨模型鎖 ----------

struct CacheEntry {
    std::string key, path;
    std::shared_ptr<const Model> model;
};
std::mutex g_cache_mutex;
// 行程生命期常駐，避免 Windows 結束時靜態解構 CUDA 張量造成 0xC0000409。
std::list<CacheEntry>& patchcore_cache_storage() {
    static auto* cache = new std::list<CacheEntry>();
    return *cache;
}
#define g_cache (patchcore_cache_storage())

void invalidate(const std::string& path) {
    std::lock_guard<std::mutex> lock(g_cache_mutex);
    g_cache.remove_if([&](const CacheEntry& e) { return e.path == path; });
}

std::shared_ptr<const Model> acquire(const std::string& path, const DeviceChoice& choice, bool& hit) {
    auto p = utf8_to_path(path);
    std::string key = path + "|" + std::to_string(fs::file_size(p)) + "|" +
                      std::to_string(static_cast<long long>(fs::last_write_time(p).time_since_epoch().count())) + "|" + choice.resolved;
    {
        std::lock_guard<std::mutex> lock(g_cache_mutex);
        for (auto it = g_cache.begin(); it != g_cache.end(); ++it)
            if (it->key == key) {
                g_cache.splice(g_cache.begin(), g_cache, it);
                hit = true;
                return g_cache.front().model;
            }
    }
    auto m = std::make_shared<Model>();
    load_model(*m, path);
    to_device(*m, choice.device);
    set_bank(*m, m->bank);
    m->weights.clear();
    std::lock_guard<std::mutex> lock(g_cache_mutex);
    g_cache.push_front({key, path, m});
    while (g_cache.size() > 8) g_cache.pop_back();
    hit = false;
    return m;
}

std::string best_path(const std::string& weights) {
    auto p = utf8_to_path(weights);
    return path_to_utf8(p.parent_path() / utf8_to_path(path_to_utf8(p.stem()) + ".best.pt"));
}

std::string lower(std::string s) {
    for (auto& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return s;
}

}  // namespace

void release_infer_cache(const std::string& weights) {
    invalidate(weights);
}

bool requested(const Json& cfg) { return lower(cfg.get_string("architecture")) == "patchcore"; }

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
    auto report = [&](int step, const char* stage) {
        step = std::clamp(step, 0, 100);
        if (step <= last_step) return;
        last_step = step;
        if (progress) {
            std::string j = std::string("{\"stage\":\"") + stage + "\"}";
            progress(step, 100, 0, 0, 0, j.c_str(), user);
        }
    };
    try {
        auto t0 = std::chrono::steady_clock::now();
        c10::InferenceMode guard;
        const Json& arr = samples_json.has("samples") ? samples_json.get("samples") : samples_json;
        if (arr.type != Json::Type::Array || arr.a.empty()) return fail(1, "PatchCore 訓練樣本不可為空，且只能使用 OK 圖。");
        std::string out_file = cfg.get_string("weightsOut");
        std::string file_name = classification ? "model.vzucls.pt" : "model.vzuseg.pt";
        if (out_file.empty()) out_file = path_to_utf8(utf8_to_path(output_dir) / file_name);
        std::string mode = cfg.get_string("deviceMode", "auto");
        auto choice = resolve_device(mode, mode != "cpu", false, cfg.get_int("cpuThreads", 0));
        if (!choice.ok) return fail(1, choice.error);
        dev_name = device_name(choice.device);
        check_stop(stop_flag);

        int seed_in = cfg.get_int("seed", 0);
        std::mt19937 rng(seed_in == 0 ? 17u : static_cast<uint32_t>(seed_in));
        double ratio = std::clamp(cfg.get_number("coresetRatio", 0.1), 0.001, 1.0);
        int max_bank = std::clamp(cfg.get_int("maxMemoryBank", 3000), 16, 200000);
        int batch = std::clamp(cfg.get_int("batchSize", 8), 1, 64);
        double margin = std::clamp(cfg.get_number("thresholdMargin", 1.05), 0.5, 5.0);

        Model m;
        torch::Tensor old_bank;
        bool incremental = cfg.get_string("trainMode") == "Incremental";
        if (incremental) {
            if (!is_model_file(out_file)) return fail(1, "增量訓練需要既有的 PatchCore 模型：" + out_file);
            load_model(m, out_file);
            old_bank = m.bank;
        } else {
            Spec s = spec_of(cfg.get_string("backbone", "resnet18"));
            std::string bb = cfg.get_string("backboneWeights");
            if (bb.empty() || !fs::exists(utf8_to_path(bb))) return fail(1, "找不到 PatchCore 預訓練骨幹權重" + (bb.empty() ? std::string() : "：" + bb) + "。");
            auto c = read_container(bb);
            if (c.meta.get_string("kind") != "vz-patchcore-backbone") return fail(1, "指定的檔案不是 PatchCore 骨幹權重：" + bb);
            if (c.meta.get_string("backbone") != s.name) return fail(1, "PatchCore 骨幹權重檔（" + c.meta.get_string("backbone") + "）與選擇的骨幹（" + s.name + "）不符。");
            build_backbone(m, s, c.tensors);
            std::string cm = lower(cfg.get_string("channelMode", "Color"));
            m.gray = cm == "gray" || cm == "grayscale";
            if (cm == "auto") m.gray = std::all_of(arr.a.begin(), arr.a.end(), [](const Json& j) { return j.get_int("channels", 3) == 1; });
            m.in_w = std::clamp(cfg.get_int("inputWidth", 256), 32, 2048);
            m.in_h = std::clamp(cfg.get_int("inputHeight", 256), 32, 2048);
            int dim = cfg.get_int("featureDim", 0);
            if (dim <= 0) dim = s.default_dim;
            dim = std::max(dim, 8);
            if (dim < m.raw_dim) m.proj = random_projection(m.raw_dim, dim, rng);
        }
        to_device(m, choice.device);
        const Json& geo = cfg.get("geometry");
        bool fh = geo.get_bool("flipHorizontal"), fv = geo.get_bool("flipVertical"), fr = geo.get_bool("rotate180");

        // 1. 擷取特徵。候選特徵總數設上限，避免大量影像耗盡記憶體。
        size_t n_img = arr.a.size();
        int variants = 1 + fh + fv + fr;
        int64_t grid = static_cast<int64_t>((m.in_h + 7) / 8) * ((m.in_w + 7) / 8);
        int64_t expected = grid * static_cast<int64_t>(n_img) * variants;
        double keep = std::min(1.0, (choice.use_cuda ? 150000.0 : 60000.0) / static_cast<double>(expected));

        // 校準用影像：平均抽樣，最多 40 張。
        std::vector<char> is_cal(n_img, 0);
        size_t n_cal = std::min<size_t>(n_img, 40);
        for (size_t i = 0; i < n_cal; ++i) is_cal[i * n_img / n_cal] = 1;

        std::vector<torch::Tensor> pool, cal_feats;
        std::vector<int64_t> origin;  // 每個候選特徵來自哪張影像
        std::vector<int> cal_fold;
        int64_t gh = 0, gw = 0;
        std::vector<torch::Tensor> pending;
        std::vector<size_t> pending_img;
        std::vector<char> pending_orig;
        auto flush = [&]() {
            if (pending.empty()) return;
            auto e = embed(m, torch::stack(pending), gh, gw);
            for (size_t i = 0; i < pending.size(); ++i) {
                auto f = e[static_cast<int64_t>(i)];
                size_t img = pending_img[i];
                if (pending_orig[i] && is_cal[img]) {
                    cal_feats.push_back(f.to(torch::kCPU).clone());
                    cal_fold.push_back(static_cast<int>(img));
                }
                f = f.to(torch::kCPU);
                if (keep < 1.0) {
                    int64_t cnt = std::max<int64_t>(1, static_cast<int64_t>(std::llround(f.size(0) * keep)));
                    std::vector<int64_t> ids(static_cast<size_t>(f.size(0)));
                    std::iota(ids.begin(), ids.end(), 0);
                    for (int64_t j = 0; j < cnt; ++j) std::swap(ids[j], ids[j + rng() % static_cast<uint32_t>(ids.size() - j)]);
                    ids.resize(static_cast<size_t>(cnt));
                    f = f.index_select(0, torch::tensor(ids, torch::kLong));
                }
                pool.push_back(f);
                origin.insert(origin.end(), static_cast<size_t>(f.size(0)), static_cast<int64_t>(img));
            }
            pending.clear();
            pending_img.clear();
            pending_orig.clear();
        };
        auto push = [&](torch::Tensor t, size_t i, bool o) {
            pending.push_back(t);
            pending_img.push_back(i);
            pending_orig.push_back(o ? 1 : 0);
            if (static_cast<int>(pending.size()) >= batch) flush();
        };
        for (size_t i = 0; i < n_img; ++i) {
            check_stop(stop_flag);
            int w, h, ch, st;
            auto bytes = read_sample(arr.a[i], w, h, ch, st);
            auto x = to_input(m, bytes.data(), w, h, ch, st).to(m.device);
            if (x.size(0) == 1) x = x.expand({3, -1, -1});  // 混用 1ch／3ch 樣本時可組成同一批
            push(x, i, true);
            if (fh) push(x.flip({2}), i, false);
            if (fv) push(x.flip({1}), i, false);
            if (fr) push(x.flip({1, 2}), i, false);
            report(static_cast<int>(50 * (i + 1) / n_img), "extract");
        }
        flush();
        if (incremental) {
            pool.push_back(old_bank);
            origin.insert(origin.end(), static_cast<size_t>(old_bank.size(0)), -1);
        }
        auto feats = torch::cat(pool).to(m.device);
        pool.clear();

        // 2. coreset 子取樣。
        int64_t total = expected + (incremental ? old_bank.size(0) : 0);
        int64_t k = static_cast<int64_t>(std::ceil(static_cast<double>(total) * ratio));
        k = std::min({std::max<int64_t>(k, 64), static_cast<int64_t>(max_bank), feats.size(0)});
        auto chosen = kcenter(feats, k, rng, stop_flag, [&](int64_t done) { report(50 + static_cast<int>(40 * done / k), "coreset"); });
        report(90, "coreset");
        set_bank(m, feats.index_select(0, chosen));
        auto chosen_cpu = chosen.to(torch::kCPU);
        auto origin_t = torch::tensor(origin, torch::kLong).index_select(0, chosen_cpu).to(m.device);

        // 3. 留一校準：每張校準用 OK 圖只和不含自己的記憶庫比較，估計新 OK 圖的距離分布。
        double sum_patch = 0;
        int64_t cnt_patch = 0;
        std::vector<double> scores;
        bool cross = n_img >= 3;
        for (size_t i = 0; i < cal_feats.size(); ++i) {
            check_stop(stop_flag);
            auto q = cal_feats[i].to(m.device);
            torch::Tensor d;
            if (cross) {
                auto others = origin_t != cal_fold[i];
                auto sub = m.bank.index({others});
                if (sub.size(0) < 8) continue;
                d = nearest(q, sub, m.bank_sq.index({others}));
            } else {
                // 影像太少無法留一，改用第二近鄰距離粗估。
                d = nearest(q, m.bank, m.bank_sq, m.bank.size(0) > 1 ? 1 : 0);
            }
            auto g = smooth(m, d, gh, gw);
            scores.push_back(g.max().item<double>());
            sum_patch += g.sum().item<double>();
            cnt_patch += g.numel();
            report(90 + static_cast<int>(8 * (i + 1) / cal_feats.size()), "calibrate");
        }
        if (scores.empty()) throw std::runtime_error("無法校準 PatchCore 門檻，請增加 OK 圖數量。");
        std::sort(scores.begin(), scores.end());
        double mu = std::accumulate(scores.begin(), scores.end(), 0.0) / static_cast<double>(scores.size());
        double var = 0;
        for (double v : scores) var += (v - mu) * (v - mu);
        double sd = std::sqrt(var / static_cast<double>(scores.size()));
        // 取 95 百分位，避免單張離群 OK 圖把預設門檻拉得太高。
        double p95 = scores[static_cast<size_t>(std::ceil(0.95 * static_cast<double>(scores.size()))) - 1];
        m.threshold = std::max(std::max(p95, mu + 2.0 * sd) * margin, 1e-4);
        // 線性映射：OK 圖平均距離約為 0，校準門檻固定落在 0.5。
        m.scale = std::max(m.threshold - sum_patch / static_cast<double>(cnt_patch), m.threshold * 0.25);
        check_stop(stop_flag);

        // 4. 存檔。骨幹、投影與記憶庫都在同一個檔案，產線不需要另外的權重。
        std::ostringstream meta;
        meta << std::setprecision(9) << "\"backbone\":\"" << m.backbone << "\",\"channelMode\":\"" << (m.gray ? "Gray" : "Color")
             << "\",\"inputWidth\":" << m.in_w << ",\"inputHeight\":" << m.in_h
             << ",\"featureDim\":" << m.bank.size(1) << ",\"memoryBankSize\":" << m.bank.size(0)
             << ",\"candidateFeatures\":" << feats.size(0) << ",\"trainImages\":" << n_img
             << ",\"coresetRatio\":" << ratio << ",\"threshold\":" << m.threshold << ",\"scale\":" << m.scale
             << ",\"calibration\":\"" << (cross ? "leave-one-out" : "second-neighbor") << "\"";
        Tensors out = m.weights;
        if (m.proj.defined()) out["projection"] = m.proj;
        out["memory_bank"] = m.bank;
        fs::create_directories(utf8_to_path(output_dir));
        write_container(out_file, "\"kind\":\"vz-patchcore-model\",\"version\":1," + meta.str(), out);
        auto best = best_path(out_file);
        fs::copy_file(utf8_to_path(out_file), utf8_to_path(best), fs::copy_options::overwrite_existing);
        invalidate(out_file);
        invalidate(best);
        std::error_code ec;
        if (classification) fs::remove(utf8_to_path(output_dir) / "latent-center.json", ec);
        {
            std::ofstream mf(utf8_to_path(output_dir) / "model-meta.json");
            mf << "{\"format\":\"vzmodel\",\"architecture\":\"patchcore\"," << json_finite(meta.str())
               << ",\"logicDefect\":false,\"maxPrecision\":1,\"scoreMax\":1,\"weightsFile\":\""
               << json_escape(path_to_utf8(utf8_to_path(out_file).filename())) << "\"}";
        }
        report(100, "done");
        std::ostringstream os;
        os << "{\"ok\":true,\"stopped\":false,\"savedCheckpoint\":true,\"architecture\":\"patchcore\",\"patchcore\":{" << meta.str()
           << "},\"epochsFinished\":1,\"targetEpochs\":1,\"lastLoss\":0,\"scoreMax\":1,\"totalMs\":" << ms_since(t0)
           << ",\"device\":\"" << json_escape(dev_name) << "\",\"deviceMessage\":\"" << json_escape(choice.message)
           << "\",\"fp16\":false,\"curves\":[]}";
        EngineResult r;
        r.json = os.str();
        return r;
    } catch (const Stopped&) {
        EngineResult r;
        r.json = "{\"ok\":true,\"stopped\":true,\"savedCheckpoint\":false,\"architecture\":\"patchcore\",\"epochsFinished\":0,\"targetEpochs\":1,\"lastLoss\":0,\"device\":\"" +
                 json_escape(dev_name) + "\",\"fp16\":false,\"curves\":[]}";
        return r;
    } catch (const std::exception& ex) {
        return fail(3, std::string("PatchCore 訓練失敗：") + ex.what());
    }
}

EngineResult infer(const Json& cfg, const unsigned char* image, int width, int height, int channels,
                   float* out, int out_len, bool classification) {
    if (!image || width <= 0 || height <= 0 || (channels != 1 && channels != 3)) return fail(1, "PatchCore 推理影像尺寸或通道數無效。");
    if ((!classification && !out) || (out && out_len < static_cast<int64_t>(width) * height)) return fail(1, "PatchCore 推理輸出緩衝區無效。");
    std::string weights = cfg.get_string("weights");
    std::error_code ec;
    if (weights.empty() || !fs::exists(utf8_to_path(weights), ec)) return fail(1, "找不到 PatchCore 模型檔：" + weights);
    try {
        auto t0 = std::chrono::steady_clock::now();
        std::string mode = cfg.get_string("deviceMode", "auto");
        // 距離計算對精度敏感，GPU 與 CPU 一律使用 FP32。
        auto choice = resolve_device(mode, mode != "cpu", false, cfg.get_int("cpuThreads", 0));
        if (!choice.ok) return fail(1, choice.error);
        c10::InferenceMode guard;
        bool hit = false;
        auto m = acquire(weights, choice, hit);
        int64_t gh = 0, gw = 0;
        auto x = to_input(*m, image, width, height, channels, cfg.get_int("stride", 0)).unsqueeze(0);
        auto e = embed(*m, x, gh, gw)[0];
        auto g = smooth(*m, nearest(e, m->bank, m->bank_sq), gh, gw);
        auto norm = ((g - m->threshold) * (0.5 / m->scale) + 0.5).clamp(0.0, 1.0);
        auto grid_max = norm.max(), raw_max = g.max();
        torch::Tensor up;
        if (out) up = resize(norm, height, width).contiguous();
        // 一次搬回 CPU，減少 GPU 同步次數。
        auto head = torch::stack({out ? up.max() : grid_max, raw_max});
        auto all = (out ? torch::cat({head, up.flatten()}) : head).to(torch::kCPU).contiguous();
        const float* p = all.data_ptr<float>();
        double score = p[0], raw = p[1];
        size_t n = static_cast<size_t>(width) * height;
        if (out) std::memcpy(out, p + 2, n * sizeof(float));
        std::ostringstream os;
        os << "{\"ok\":true,\"architecture\":\"patchcore\"";
        if (classification) {
            double thr = cfg.get_number("ngThreshold", 0.5);
            double radius = cfg.get_number("defectRadius", 0);
            if (cfg.get_bool("autoRadius", radius <= 0)) {
                double frac;
                if (out) {
                    size_t hot = 0;
                    for (size_t i = 0; i < n; ++i) hot += out[i] >= thr;
                    frac = static_cast<double>(hot) / static_cast<double>(n);
                } else {
                    frac = norm.ge(thr).to(torch::kFloat32).mean().item<double>();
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
        return fail(3, std::string("PatchCore 推理失敗：") + ex.what());
    }
}

}  // namespace vz::patchcore
