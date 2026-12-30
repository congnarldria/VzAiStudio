#pragma once

#include "vz_json.h"
#include "vz_utf8_path.h"

#include <cstdint>
#include <cstring>
#include <fstream>
#include <string>
#include <vector>

#ifdef VZ_WITH_LIBTORCH
#include <torch/torch.h>
#endif

namespace vz {

/// 從 JSON 的指標欄位或舊的檔案路徑載入 uint8 影像／遮罩。
/// 有指標時以 torch::from_blob 再 clone，呼叫期間 C# 必須保持緩衝存活。

inline bool read_utf8_bytes(const std::string& path, std::vector<uint8_t>& out) {
    if (path.empty())
        return false;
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

inline bool parse_ptr_field(const Json& js, const char* key, uintptr_t& out) {
    out = 0;
    if (!js.has(key))
        return false;
    const Json& v = js.get(key);
    if (v.type == Json::Type::String && !v.s.empty()) {
        try {
            out = static_cast<uintptr_t>(std::stoull(v.s));
            return out != 0;
        } catch (...) {
            return false;
        }
    }
    if (v.type == Json::Type::Number && v.n > 0) {
        out = static_cast<uintptr_t>(v.n);
        return out != 0;
    }
    auto text = js.get_string(key);
    if (text.empty())
        return false;
    try {
        out = static_cast<uintptr_t>(std::stoull(text));
        return out != 0;
    } catch (...) {
        return false;
    }
}

inline bool clone_u8_from_blob(
    const uint8_t* ptr,
    int width,
    int height,
    int stride,
    int channels,
    std::vector<uint8_t>& dest,
    std::string& error) {
    if (!ptr || width <= 0 || height <= 0 || (channels != 1 && channels != 3 && channels != 2)) {
        error = "像素緩衝指標或尺寸無效。";
        return false;
    }
    int min_stride = width * channels;
    if (stride <= 0)
        stride = min_stride;
    if (stride < min_stride) {
        error = "像素緩衝 stride 小於寬 × 通道數。";
        return false;
    }
    dest.resize(static_cast<size_t>(width) * static_cast<size_t>(height) * static_cast<size_t>(channels));
#ifdef VZ_WITH_LIBTORCH
    try {
        auto t = torch::from_blob(
                     const_cast<uint8_t*>(ptr),
                     {height, width, channels},
                     {stride, channels, 1},
                     torch::kUInt8)
                     .clone()
                     .contiguous();
        std::memcpy(dest.data(), t.data_ptr<uint8_t>(), dest.size());
        return true;
    } catch (const std::exception& ex) {
        error = std::string("無法從像素緩衝複製：") + ex.what();
        return false;
    }
#else
    for (int y = 0; y < height; ++y) {
        std::memcpy(
            dest.data() + static_cast<size_t>(y) * static_cast<size_t>(min_stride),
            ptr + static_cast<size_t>(y) * static_cast<size_t>(stride),
            static_cast<size_t>(min_stride));
    }
    return true;
#endif
}

inline bool load_u8_image(
    const Json& js,
    const char* ptr_key,
    const char* stride_key,
    const char* path_key,
    int width,
    int height,
    int channels,
    std::vector<uint8_t>& dest,
    std::string& error) {
    uintptr_t ptr = 0;
    if (parse_ptr_field(js, ptr_key, ptr)) {
        int stride = js.get_int(stride_key, width * channels);
        return clone_u8_from_blob(reinterpret_cast<const uint8_t*>(ptr), width, height, stride, channels, dest, error);
    }
    auto path = js.get_string(path_key);
    std::vector<uint8_t> raw;
    int pixels = width * height;
    if (!read_utf8_bytes(path, raw) || static_cast<int>(raw.size()) < pixels * channels) {
        error = std::string("無法讀取樣本影像：") + path;
        return false;
    }
    dest.assign(raw.begin(), raw.begin() + pixels * channels);
    return true;
}

inline bool load_u8_mask(
    const Json& js,
    const char* ptr_key,
    const char* stride_key,
    const char* path_key,
    int width,
    int height,
    std::vector<uint8_t>& dest,
    std::string& error,
    bool missing_as_zero) {
    int pixels = width * height;
    dest.assign(pixels, 0);
    uintptr_t ptr = 0;
    if (parse_ptr_field(js, ptr_key, ptr)) {
        int stride = js.get_int(stride_key, width);
        return clone_u8_from_blob(reinterpret_cast<const uint8_t*>(ptr), width, height, stride, 1, dest, error);
    }
    auto path = js.get_string(path_key);
    if (path.empty())
        return missing_as_zero;
    std::vector<uint8_t> raw;
    if (!read_utf8_bytes(path, raw) || static_cast<int>(raw.size()) < pixels) {
        if (missing_as_zero)
            return true;
        error = "無法讀取遮罩：" + path;
        return false;
    }
    dest.assign(raw.begin(), raw.begin() + pixels);
    return true;
}

inline bool load_u16_label(
    const Json& js,
    int width,
    int height,
    std::vector<uint16_t>& dest,
    std::string& error,
    bool missing_as_zero) {
    int pixels = width * height;
    dest.assign(pixels, 0);
    uintptr_t ptr = 0;
    std::vector<uint8_t> raw;
    if (parse_ptr_field(js, "labelPtr", ptr)) {
        int stride = js.get_int("labelStride", width * 2);
        if (!clone_u8_from_blob(reinterpret_cast<const uint8_t*>(ptr), width, height, stride, 2, raw, error))
            return false;
    } else {
        auto path = js.get_string("labelPath");
        if (path.empty())
            return missing_as_zero;
        if (!read_utf8_bytes(path, raw) || raw.size() < static_cast<size_t>(pixels) * 2) {
            error = "無法讀取標注遮罩：" + path;
            return false;
        }
    }
    dest.resize(pixels);
    for (int i = 0; i < pixels; ++i)
        dest[i] = static_cast<uint16_t>(raw[i * 2] | (raw[i * 2 + 1] << 8));
    return true;
}

}  // namespace vz
