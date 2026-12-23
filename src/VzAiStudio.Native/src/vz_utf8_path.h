#pragma once

// 輕量 UTF-8 路徑轉換。不依賴 LibTorch，幾何匹配等無 Torch 編譯單元也可使用。
// Windows 上 std::filesystem::path(std::string) 會把 UTF-8 當成系統 ANSI 代碼頁，
// 繁體中文路徑會開檔失敗，因此必須走寬字元轉換。

#include <filesystem>
#include <string>

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#endif

namespace vz {

inline std::filesystem::path utf8_to_path(const std::string& path) {
#if defined(_WIN32)
    if (path.empty()) return {};
    int wlen = MultiByteToWideChar(CP_UTF8, 0, path.data(), static_cast<int>(path.size()), nullptr, 0);
    if (wlen <= 0) return std::filesystem::path(path);
    std::wstring w(static_cast<size_t>(wlen), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, path.data(), static_cast<int>(path.size()), w.data(), wlen);
    return std::filesystem::path(w);
#else
    return std::filesystem::path(path);
#endif
}

inline std::string path_to_utf8(const std::filesystem::path& path) {
#if defined(_WIN32)
    const std::wstring w = path.wstring();
    if (w.empty()) return {};
    int ulen = WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), nullptr, 0, nullptr, nullptr);
    if (ulen <= 0) return {};
    std::string out(static_cast<size_t>(ulen), '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), out.data(), ulen, nullptr, nullptr);
    return out;
#else
    return path.string();
#endif
}

}  // namespace vz
