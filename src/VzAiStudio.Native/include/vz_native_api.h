#pragma once

#ifdef __cplusplus
extern "C" {
#endif

#if defined(_WIN32)
#  if defined(VZ_NATIVE_EXPORTS)
#    define VZ_NATIVE_API __declspec(dllexport)
#  else
#    define VZ_NATIVE_API __declspec(dllimport)
#  endif
#else
#  define VZ_NATIVE_API __attribute__((visibility("default")))
#endif

/// 訓練進度回呼。json 為該輪曲線點的 UTF-8 JSON，呼叫端不可保存指標。
typedef void (*vz_progress_cb)(
    int epoch,
    int total_epochs,
    double loss,
    double pixel_recall,
    double pixel_precision,
    const char* json,
    void* user);

/// C ABI 版本。第 7 階段為 1。
VZ_NATIVE_API int vz_get_api_version(void);

/// 最近一次錯誤的 UTF-8 字串。無錯誤時回傳空字串。指標由 DLL 持有，勿釋放。
VZ_NATIVE_API const char* vz_get_last_error(void);

/// 釋放由本 DLL 配置、並透過 out_json 交回的字串。
VZ_NATIVE_API void vz_free_string(char* s);

/// 探測 LibTorch／CUDA 裝置，成功時 *out_json 為 UTF-8 JSON，須以 vz_free_string 釋放。
/// 回傳 0 表示成功。
VZ_NATIVE_API int vz_probe_device(char** out_json);

/// 分割訓練。config_json／samples_json 為 UTF-8。stop_flag 非 0 時盡快停止。
/// 成功時 *out_json 含曲線與耗時，須以 vz_free_string 釋放。回傳 0 表示成功。
VZ_NATIVE_API int vz_train_segmentation(
    const char* config_json,
    const char* samples_json,
    const char* output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user,
    char** out_json);

/// 分割推理。image 為 RGB（channels=3）或灰階（channels=1）緊密排列。
/// out_prob 長度至少 num_classes * width * height，配置為 [class][y][x] 的 float32。
/// 成功時 *out_json 含耗時與類別數。回傳 0 表示成功。
VZ_NATIVE_API int vz_infer_segmentation(
    const char* config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    float* out_prob,
    int out_prob_len,
    char** out_json);

/// 內建合成缺陷圖的訓練＋推理自我測試。無 LibTorch 時誠實失敗。
/// work_dir 可為目錄路徑，或 JSON：{"workDir":"...","device":"auto|cpu|cuda"}。
/// device=cpu 強制 CPU；device=cuda 在無可用顯卡時誠實失敗；device=auto 無 CUDA 時改用 CPU。
VZ_NATIVE_API int vz_run_self_test(const char* work_dir, char** out_json);

#ifdef __cplusplus
}
#endif
