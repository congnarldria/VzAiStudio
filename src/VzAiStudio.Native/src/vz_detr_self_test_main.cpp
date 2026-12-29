#include "vz_native_api.h"

#include <iostream>
#include <string>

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
}  // namespace

/// Linux／Windows 都可執行的 DETR 原生自我測試入口。
/// 用法：vz_detr_self_test <workDir> [modelsDir]
int main(int argc, char** argv) {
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
        // Windows 路徑含反斜線，寫進 JSON 前必須跳脫，否則 \t 會被當成定位字元。
        payload = "{\"workDir\":\"" + json_escape(work) + "\",\"device\":\"cpu\"";
        if (!models.empty()) payload += ",\"modelsDir\":\"" + json_escape(models) + "\"";
        payload += "}";
    }
    char* json = nullptr;
    const int rc = vz_run_detr_self_test(payload.c_str(), &json);
    if (rc != 0) {
        std::cerr << (vz_get_last_error() ? vz_get_last_error() : "DETR 自我測試失敗。") << "\n";
        vz_free_string(json);
        return rc;
    }
    std::cout << (json ? json : "{}") << "\n";
    vz_free_string(json);
    return 0;
}
