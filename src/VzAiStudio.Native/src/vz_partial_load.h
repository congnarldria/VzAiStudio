#pragma once

#ifdef VZ_WITH_LIBTORCH

#include <torch/torch.h>

#include <algorithm>
#include <sstream>
#include <string>
#include <unordered_map>
#include <vector>

namespace vz {

/// 母模型部分載入結果。對得上的層複製，對不上的層維持目前模型的隨機初始化。
struct PartialLoadReport {
    int copied = 0;
    int adapted = 0;
    bool full_load = false;
    std::vector<std::string> skipped;
    std::vector<std::string> adapted_names;
    std::string summary_zh;
};

inline std::string partial_json_escape(const std::string& s) {
    std::string o;
    o.reserve(s.size());
    for (unsigned char c : s) {
        if (c == '"' || c == '\\') {
            o.push_back('\\');
            o.push_back(static_cast<char>(c));
        } else if (c == '\n') {
            o += "\\n";
        } else if (c >= 0x20) {
            o.push_back(static_cast<char>(c));
        }
    }
    return o;
}

inline std::string partial_load_json_fields(const PartialLoadReport& r) {
    std::ostringstream os;
    os << "\"partialLoadCopied\":" << r.copied
       << ",\"partialLoadAdapted\":" << r.adapted
       << ",\"partialLoadFull\":" << (r.full_load ? "true" : "false")
       << ",\"partialLoadSkipped\":[";
    for (size_t i = 0; i < r.skipped.size(); ++i) {
        if (i) os << ",";
        os << "\"" << partial_json_escape(r.skipped[i]) << "\"";
    }
    os << "],\"partialLoadNote\":\"" << partial_json_escape(r.summary_zh) << "\"";
    return os.str();
}

/// 第一層卷積只差輸入通道時：3→1 取平均，1→3 複製同一組權重。
inline bool try_adapt_conv_in_channels(const torch::Tensor& src, torch::Tensor dest, std::string& how) {
    if (!src.defined() || !dest.defined() || src.dim() != 4 || dest.dim() != 4) return false;
    if (src.size(0) != dest.size(0) || src.size(2) != dest.size(2) || src.size(3) != dest.size(3)) return false;
    const auto s_in = src.size(1);
    const auto d_in = dest.size(1);
    torch::NoGradGuard no_grad;
    if (s_in == 3 && d_in == 1) {
        dest.copy_(src.to(torch::kCPU).mean(1, /*keepdim=*/true).to(dest.device()).to(dest.dtype()));
        how = "3 通道平均成 1 通道";
        return true;
    }
    if (s_in == 1 && d_in == 3) {
        dest.copy_(src.to(torch::kCPU).repeat({1, 3, 1, 1}).to(dest.device()).to(dest.dtype()));
        how = "1 通道複製成 3 通道";
        return true;
    }
    return false;
}

template <typename ModuleHolder>
PartialLoadReport transfer_matching_state(ModuleHolder& dest, ModuleHolder& src) {
    PartialLoadReport r;
    std::unordered_map<std::string, torch::Tensor> src_params;
    std::unordered_map<std::string, torch::Tensor> src_bufs;
    for (const auto& item : src->named_parameters()) src_params[item.key()] = item.value();
    for (const auto& item : src->named_buffers()) src_bufs[item.key()] = item.value();

    torch::NoGradGuard no_grad;
    for (auto& item : dest->named_parameters()) {
        auto it = src_params.find(item.key());
        if (it == src_params.end()) {
            r.skipped.push_back(item.key() + "（母模型沒有此層）");
            continue;
        }
        if (it->second.sizes() == item.value().sizes()) {
            item.value().copy_(it->second.to(item.value().device()).to(item.value().dtype()));
            ++r.copied;
            continue;
        }
        std::string how;
        if (try_adapt_conv_in_channels(it->second, item.value(), how)) {
            r.adapted_names.push_back(item.key() + "（" + how + "）");
            ++r.adapted;
            continue;
        }
        r.skipped.push_back(item.key() + "（形狀不符，已重新初始化）");
    }
    for (auto& item : dest->named_buffers()) {
        auto it = src_bufs.find(item.key());
        if (it == src_bufs.end()) {
            r.skipped.push_back(item.key() + "（母模型沒有此緩衝）");
            continue;
        }
        if (it->second.sizes() == item.value().sizes()) {
            item.value().copy_(it->second.to(item.value().device()).to(item.value().dtype()));
            ++r.copied;
        } else {
            r.skipped.push_back(item.key() + "（形狀不符，已重新初始化）");
        }
    }

    std::ostringstream zh;
    zh << "已從母模型載入 " << r.copied << " 個張量";
    if (r.adapted > 0) {
        zh << "，並轉換 " << r.adapted << " 個通道層";
        for (const auto& name : r.adapted_names) zh << "；" << name;
    }
    if (!r.skipped.empty()) {
        zh << "。下列層未載入並已重新初始化：";
        const size_t n = std::min(r.skipped.size(), static_cast<size_t>(16));
        for (size_t i = 0; i < n; ++i) {
            if (i) zh << "、";
            zh << r.skipped[i];
        }
        if (r.skipped.size() > n) zh << " 等共 " << r.skipped.size() << " 項";
        zh << "。";
    } else {
        zh << "。所有可對應層皆已載入。";
    }
    r.summary_zh = zh.str();
    return r;
}

}  // namespace vz

#endif
