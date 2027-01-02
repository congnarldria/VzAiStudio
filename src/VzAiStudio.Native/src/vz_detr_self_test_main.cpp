#include "vz_native_api.h"

#include <cstdlib>
#include <cwchar>
#include <iostream>
#include <string>

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#endif

namespace {
std::string json_escape(const std::string& s) {
    std::string out;
    out.reserve(s.size() + 8);
    for (unsigned char c : s) {
        if (c == '\\' || c == '"') {
            out.push_back('\\');
            out.push_back(static_cast<char>(c));
        } else {
            out.push_back(static_cast<char>(c));
        }
    }
    return out;
}

#ifdef _WIN32
void pin_libtorch_dll_search() {
    wchar_t buf[MAX_PATH] = {};
    DWORD n = GetEnvironmentVariableW(L"VZ_LIBTORCH_DIR", buf, MAX_PATH);
    std::wstring lib;
    if (n > 0 && n < MAX_PATH) {
        lib.assign(buf, n);
        if (!lib.empty() && lib.back() != L'\\' && lib.back() != L'/')
            lib += L"\\lib";
        else
            lib += L"lib";
        if (GetFileAttributesW(lib.c_str()) == INVALID_FILE_ATTRIBUTES)
            lib.assign(buf, n);
    } else if (GetFileAttributesW(L"D:\\third_party\\libtorch\\lib") != INVALID_FILE_ATTRIBUTES) {
        lib = L"D:\\third_party\\libtorch\\lib";
    } else if (GetFileAttributesW(L"C:\\third_party\\libtorch-cpu\\lib") != INVALID_FILE_ATTRIBUTES) {
        lib = L"C:\\third_party\\libtorch-cpu\\lib";
    }
    if (!lib.empty()) {
        SetDllDirectoryW(lib.c_str());
        AddDllDirectory(lib.c_str());
        // 以完整路徑預載 CUDA 12.6，避免 delay-load 的 torch_cuda.dll 因搜尋路徑找不到相依而讓 cuda 探測失敗。
        static const wchar_t* names[] = {
            L"cudart64_12.dll", L"cublas64_12.dll", L"cublasLt64_12.dll", L"cufft64_11.dll",
            L"nvrtc64_120_0.dll", L"nvrtc-builtins64_126.dll", L"cudnn64_9.dll", L"torch_cuda.dll", L"c10_cuda.dll"
        };
        const bool nvcuda = GetFileAttributesW(L"C:\\Windows\\System32\\nvcuda.dll") != INVALID_FILE_ATTRIBUTES;
        wchar_t vis[256] = {};
        SetLastError(ERROR_SUCCESS);
        const DWORD vis_n = GetEnvironmentVariableW(L"CUDA_VISIBLE_DEVICES", vis, 256);
        const bool hidden = (vis_n == 0 && GetLastError() != ERROR_ENVVAR_NOT_FOUND) ||
                            (vis_n > 0 && (wcscmp(vis, L"-1") == 0 || vis[0] == L'\0'));
        if (nvcuda && !hidden) {
            for (const wchar_t* name : names) {
                std::wstring path = lib + L"\\" + name;
                if (GetFileAttributesW(path.c_str()) != INVALID_FILE_ATTRIBUTES)
                    LoadLibraryW(path.c_str());
            }
        }
    }
    wchar_t cublas[64] = {};
    DWORD cn = GetEnvironmentVariableW(L"CUBLAS_WORKSPACE_CONFIG", cublas, 64);
    const wchar_t* value = (cn > 0 && cn < 64 && cublas[0]) ? cublas : L":4096:8";
    SetEnvironmentVariableW(L"CUBLAS_WORKSPACE_CONFIG", value);
    char narrow[64] = {};
    WideCharToMultiByte(CP_UTF8, 0, value, -1, narrow, 64, nullptr, nullptr);
    if (narrow[0])
        _putenv_s("CUBLAS_WORKSPACE_CONFIG", narrow);
}
#endif
}  // namespace

/// Linux／Windows 都可執行的 DETR 原生自我測試入口。
/// 用法：vz_detr_self_test <workDir> [modelsDir]
/// 或：vz_detr_self_test <json>
/// 獨立執行時必須自己把 VZ_LIBTORCH_DIR\lib 加入 DLL 搜尋，否則 delay-load 的 torch_cuda.dll 會找不到，被誤判成沒有 CUDA。
int main(int argc, char** argv) {
#ifdef _WIN32
    pin_libtorch_dll_search();
#endif
    vz_prepare_cuda_runtime();
    {
        char* diag = nullptr;
        if (vz_cuda_runtime_diagnostics(&diag) == 0 && diag) {
            std::cerr << "CUDA診斷：" << diag << "\n";
            vz_free_string(diag);
        }
    }
    if (argc < 2) {
        std::cerr << "用法：vz_detr_self_test <workDir> [modelsDir]\n";
        return 1;
    }
    std::string payload;
    if (argv[1][0] == '{') {
        payload = argv[1];
    } else {
        std::string work = argv[1];
        std::string models = argc >= 3 ? argv[2] : "";
        const char* device_env = nullptr;
#ifdef _WIN32
        char device_buf[32] = {};
        DWORD dn = GetEnvironmentVariableA("VZ_DEVICE", device_buf, 32);
        if (dn > 0 && dn < 32) device_env = device_buf;
#else
        device_env = std::getenv("VZ_DEVICE");
#endif
        std::string device = (device_env && device_env[0]) ? device_env : "cpu";
        // Windows 路徑含反斜線，寫進 JSON 前必須跳脫，否則 \t 會被當成定位字元。
        payload = "{\"workDir\":\"" + json_escape(work) + "\",\"device\":\"" + json_escape(device) + "\"";
        if (!models.empty()) payload += ",\"modelsDir\":\"" + json_escape(models) + "\"";
        payload += ",\"timeoutSeconds\":900}";
    }
    char* json = nullptr;
    const int rc = vz_run_detr_self_test(payload.c_str(), &json);
    if (rc != 0) {
        std::cerr << (vz_get_last_error() ? vz_get_last_error() : "DETR 自我測試失敗。") << "\n";
        char* diag = nullptr;
        if (vz_cuda_runtime_diagnostics(&diag) == 0 && diag) {
            std::cerr << "CUDA診斷：" << diag << "\n";
            vz_free_string(diag);
        }
        vz_free_string(json);
        vz_release_cuda_runtime();
        return rc;
    }
    std::cout << (json ? json : "{}") << "\n";
    vz_free_string(json);
    vz_release_cuda_runtime();
    return 0;
}
