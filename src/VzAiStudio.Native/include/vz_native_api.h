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

/// C ABI 版本。第 7 階段為 1；第 8 階段檢測／分類升為 2。既有分割 API 完全相容。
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
VZ_NATIVE_API int vz_run_self_test(const char* work_dir, char** out_json);

/// 檢測訓練。支援 Simple／Medium／Complex、highPrecision、resume=true 續訓、device=auto|cpu|cuda。
VZ_NATIVE_API int vz_train_detection(
    const char* config_json,
    const char* samples_json,
    const char* output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user,
    char** out_json);

/// 檢測推理。成功時 *out_json 含候選框（低分門檻），後處理由呼叫端重算。
VZ_NATIVE_API int vz_infer_detection(
    const char* config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    char** out_json);

/// 檢測自我測試（含續訓與 CPU 重載）。
VZ_NATIVE_API int vz_run_detection_self_test(const char* work_dir, char** out_json);

/// 分類訓練。支援 Fast／HighPrecision／FineGrained、resume=true、device=auto|cpu|cuda。
VZ_NATIVE_API int vz_train_classification(
    const char* config_json,
    const char* samples_json,
    const char* output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user,
    char** out_json);

/// 分類推理。out_cam 長度至少 width*height，回傳真實 CAM 熱力圖（尚未正規化亦可，呼叫端會正規化）。
VZ_NATIVE_API int vz_infer_classification(
    const char* config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    float* out_cam,
    int out_cam_len,
    char** out_json);

/// 分類自我測試（含 CAM 與續訓）。
VZ_NATIVE_API int vz_run_classification_self_test(const char* work_dir, char** out_json);

#ifdef __cplusplus
}
#endif
