#include "vz_native_api.h"

#include <iostream>
#include <string>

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
        payload = "{\"workDir\":\"" + work + "\",\"device\":\"cpu\"";
        if (!models.empty()) payload += ",\"modelsDir\":\"" + models + "\"";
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
