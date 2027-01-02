#include "vz_native_api.h"
#include "vz_json.h"
#include "vz_pixel_load.h"
#include "vz_seg_engine.h"
#include "vz_cpu_share.h"
#include "vz_infer_diag.h"

#include <cstdlib>
#include <cstring>
#include <string>

#ifdef VZ_WITH_LIBTORCH
#include "vz_torch_runtime.h"
#endif

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#endif

namespace {

thread_local std::string g_last_error;

char* dup_utf8(const std::string& s) {
    char* p = static_cast<char*>(std::malloc(s.size() + 1));
    if (!p)
        return nullptr;
    std::memcpy(p, s.c_str(), s.size() + 1);
    return p;
}

int write_result(const vz::EngineResult& r, const std::string& json, char** out_json) {
    if (out_json)
        *out_json = nullptr;
    if (r.code != 0) {
        g_last_error = r.error.empty() ? "原生引擎失敗。" : r.error;
        return r.code;
    }
    g_last_error.clear();
    if (out_json) {
        *out_json = dup_utf8(json.empty() ? "{}" : json);
        if (!*out_json) {
            g_last_error = "無法配置回傳 JSON。";
            return 2;
        }
    }
    return 0;
}

int finish(const vz::EngineResult& r, char** out_json) {
    return write_result(r, r.json, out_json);
}

/// 推論結果中的 NaN／Infinity 以 0 回傳，呼叫端一定拿到合法 JSON。
/// 訓練與自我測試不走這裡：損失變成 NaN 必須讓呼叫端看得出來並拒絕寫入，不能改成 0。
int finish_infer(const vz::EngineResult& r, char** out_json) {
    return write_result(r, vz::json_finite(r.json, "0"), out_json);
}

}  // namespace

#ifdef _WIN32
static void vz_set_cublas_early() {
    wchar_t buf[64] = {};
    DWORD n = GetEnvironmentVariableW(L"CUBLAS_WORKSPACE_CONFIG", buf, 64);
    const wchar_t* value = (n > 0 && n < 64 && buf[0]) ? buf : L":4096:8";
    SetEnvironmentVariableW(L"CUBLAS_WORKSPACE_CONFIG", value);
    char narrow[64] = {};
    WideCharToMultiByte(CP_UTF8, 0, value, -1, narrow, 64, nullptr, nullptr);
    if (narrow[0])
        _putenv_s("CUBLAS_WORKSPACE_CONFIG", narrow);
}

BOOL APIENTRY DllMain(HMODULE, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH)
        vz_set_cublas_early();
    return TRUE;
}
#endif

extern "C" {

int vz_get_api_version(void) {
    vz::cpu_share_ensure_init();
#ifdef VZ_WITH_LIBTORCH
    vz::ensure_cublas_workspace_config();
#endif
    return 5;
}

int vz_prepare_cuda_runtime(void) {
#ifdef _WIN32
    vz_set_cublas_early();
#endif
#ifdef VZ_WITH_LIBTORCH
    vz::prepare_cuda_runtime_for_process();
#endif
    return 0;
}

int vz_release_cuda_runtime(void) {
#ifdef VZ_WITH_LIBTORCH
    vz::release_cuda_runtime_for_process_exit();
#endif
    return 0;
}

int vz_cuda_runtime_diagnostics(char** out_json) {
    if (out_json)
        *out_json = nullptr;
#ifdef VZ_WITH_LIBTORCH
    const std::string json = vz::cuda_runtime_diagnostics_json();
#else
    const std::string json = "{\"libtorchHasCuda\":false,\"cudaAvailable\":false}";
#endif
    if (out_json) {
        *out_json = dup_utf8(json);
        if (!*out_json) {
            g_last_error = "無法配置回傳 JSON。";
            return 2;
        }
    }
    return 0;
}

const char* vz_get_last_error(void) {
    return g_last_error.c_str();
}

void vz_free_string(char* s) {
    std::free(s);
}

int vz_probe_device(char** out_json) {
#ifdef VZ_WITH_LIBTORCH
    vz::prepare_cuda_runtime_for_process();
#endif
    return finish(vz::probe_device(), out_json);
}

int vz_train_segmentation(
    const char* config_json,
    const char* samples_json,
    const char* output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user,
    char** out_json) {
    if (!config_json || !samples_json || !output_dir) {
        g_last_error = "訓練參數不可為空。";
        return 1;
    }
    return finish(
        vz::train_segmentation(config_json, samples_json, output_dir, stop_flag, progress, user),
        out_json);
}

int vz_infer_segmentation(
    const char* config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    float* out_prob,
    int out_prob_len,
    char** out_json) {
    if (!config_json || !image || !out_prob) {
        g_last_error = "推理參數不可為空。";
        return 1;
    }
    vz::cpu_share_apply_infer_threads();
    return finish_infer(
        vz::infer_segmentation(config_json, image, width, height, channels, out_prob, out_prob_len),
        out_json);
}

int vz_run_self_test(const char* work_dir, char** out_json) {
    if (!work_dir) {
        g_last_error = "自我測試工作目錄不可為空。";
        return 1;
    }
    return finish(vz::run_self_test(work_dir), out_json);
}

int vz_train_detection(
    const char* config_json,
    const char* samples_json,
    const char* output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user,
    char** out_json) {
    if (!config_json || !samples_json || !output_dir) {
        g_last_error = "檢測訓練參數不可為空。";
        return 1;
    }
    return finish(
        vz::train_detection(config_json, samples_json, output_dir, stop_flag, progress, user),
        out_json);
}

int vz_infer_detection(
    const char* config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    char** out_json) {
    if (!config_json || !image) {
        g_last_error = "檢測推理參數不可為空。";
        return 1;
    }
    vz::cpu_share_apply_infer_threads();
    return finish_infer(vz::infer_detection(config_json, image, width, height, channels), out_json);
}

int vz_run_detection_self_test(const char* work_dir, char** out_json) {
    if (!work_dir) {
        g_last_error = "檢測自我測試工作目錄不可為空。";
        return 1;
    }
    return finish(vz::run_detection_self_test(work_dir), out_json);
}

int vz_run_detr_self_test(const char* work_dir, char** out_json) {
    if (!work_dir) {
        g_last_error = "DETR 自我測試工作目錄不可為空。";
        return 1;
    }
    return finish(vz::run_detr_self_test(work_dir), out_json);
}

int vz_run_rfdetr_seg_self_test(const char* work_dir, char** out_json) {
    if (!work_dir) {
        g_last_error = "RF-DETR-Seg 自我測試工作目錄不可為空。";
        return 1;
    }
    return finish(vz::run_rfdetr_seg_self_test(work_dir), out_json);
}

int vz_preload_rfdetr_seg(const char* config_json, char** out_json) {
    if (!config_json) {
        g_last_error = "RF-DETR-Seg 預載組態不可為空。";
        return 1;
    }
    vz::cpu_share_apply_infer_threads();
    return finish(vz::preload_rfdetr_seg(config_json), out_json);
}

int vz_run_jit_device_graph_self_test(const char* json, char** out_json) {
    return finish(vz::run_jit_device_graph_self_test_engine(json ? json : "{}"), out_json);
}

int vz_train_classification(
    const char* config_json,
    const char* samples_json,
    const char* output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user,
    char** out_json) {
    if (!config_json || !samples_json || !output_dir) {
        g_last_error = "分類訓練參數不可為空。";
        return 1;
    }
    return finish(
        vz::train_classification(config_json, samples_json, output_dir, stop_flag, progress, user),
        out_json);
}

int vz_infer_classification(
    const char* config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    float* out_cam,
    int out_cam_len,
    char** out_json) {
    if (!config_json || !image || !out_cam) {
        g_last_error = "分類推理參數不可為空。";
        return 1;
    }
    vz::cpu_share_apply_infer_threads();
    return finish_infer(
        vz::infer_classification(config_json, image, width, height, channels, out_cam, out_cam_len),
        out_json);
}

int vz_run_classification_self_test(const char* work_dir, char** out_json) {
    if (!work_dir) {
        g_last_error = "分類自我測試工作目錄不可為空。";
        return 1;
    }
    return finish(vz::run_classification_self_test(work_dir), out_json);
}

int vz_geom_match_find(
    const char* config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    char** out_json) {
    if (!config_json || !image) {
        g_last_error = "幾何匹配參數不可為空。";
        return 1;
    }
    return finish_infer(vz::geom_match_find(config_json, image, width, height, channels), out_json);
}

int vz_train_location(
    const char* config_json,
    const char* samples_json,
    const char* output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user,
    char** out_json) {
    if (!config_json || !samples_json || !output_dir) {
        g_last_error = "定位訓練參數不可為空。";
        return 1;
    }
    return finish(
        vz::train_location(config_json, samples_json, output_dir, stop_flag, progress, user),
        out_json);
}

int vz_infer_location(
    const char* config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    char** out_json) {
    if (!config_json || !image) {
        g_last_error = "定位推理參數不可為空。";
        return 1;
    }
    vz::cpu_share_apply_infer_threads();
    return finish_infer(vz::infer_location(config_json, image, width, height, channels), out_json);
}

int vz_run_location_self_test(const char* work_dir, char** out_json) {
    if (!work_dir) {
        g_last_error = "定位自我測試工作目錄不可為空。";
        return 1;
    }
    return finish(vz::run_location_self_test(work_dir), out_json);
}

int vz_train_ocr(
    const char* config_json,
    const char* samples_json,
    const char* output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user,
    char** out_json) {
    if (!config_json || !samples_json || !output_dir) {
        g_last_error = "OCR 訓練參數不可為空。";
        return 1;
    }
    return finish(
        vz::train_ocr(config_json, samples_json, output_dir, stop_flag, progress, user),
        out_json);
}

int vz_infer_ocr(
    const char* config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    char** out_json) {
    if (!config_json || !image) {
        g_last_error = "OCR 推理參數不可為空。";
        return 1;
    }
    vz::cpu_share_apply_infer_threads();
    return finish_infer(vz::infer_ocr(config_json, image, width, height, channels), out_json);
}

int vz_run_ocr_self_test(const char* work_dir, char** out_json) {
    if (!work_dir) {
        g_last_error = "OCR 自我測試工作目錄不可為空。";
        return 1;
    }
    return finish(vz::run_ocr_self_test(work_dir), out_json);
}

int vz_train_unsuper_seg(
    const char* config_json,
    const char* samples_json,
    const char* output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user,
    char** out_json) {
    if (!config_json || !samples_json || !output_dir) {
        g_last_error = "非監督分割訓練參數不可為空。";
        return 1;
    }
    return finish(
        vz::train_unsuper_seg(config_json, samples_json, output_dir, stop_flag, progress, user),
        out_json);
}

int vz_infer_unsuper_seg(
    const char* config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    float* out_score,
    int out_score_len,
    char** out_json) {
    if (!config_json || !image || !out_score) {
        g_last_error = "非監督分割推理參數不可為空。";
        return 1;
    }
    vz::cpu_share_apply_infer_threads();
    return finish_infer(
        vz::infer_unsuper_seg(config_json, image, width, height, channels, out_score, out_score_len),
        out_json);
}

int vz_run_unsuper_seg_self_test(const char* work_dir, char** out_json) {
    if (!work_dir) {
        g_last_error = "非監督分割自我測試工作目錄不可為空。";
        return 1;
    }
    return finish(vz::run_unsuper_seg_self_test(work_dir), out_json);
}

int vz_train_unsuper_cls(
    const char* config_json,
    const char* samples_json,
    const char* output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user,
    char** out_json) {
    if (!config_json || !samples_json || !output_dir) {
        g_last_error = "非監督分類訓練參數不可為空。";
        return 1;
    }
    return finish(
        vz::train_unsuper_cls(config_json, samples_json, output_dir, stop_flag, progress, user),
        out_json);
}

int vz_infer_unsuper_cls(
    const char* config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    float* out_score,
    int out_score_len,
    char** out_json) {
    if (!config_json || !image) {
        g_last_error = "非監督分類推理參數不可為空。";
        return 1;
    }
    vz::cpu_share_apply_infer_threads();
    return finish_infer(
        vz::infer_unsuper_cls(config_json, image, width, height, channels, out_score, out_score_len),
        out_json);
}

int vz_run_unsuper_cls_self_test(const char* work_dir, char** out_json) {
    if (!work_dir) {
        g_last_error = "非監督分類自我測試工作目錄不可為空。";
        return 1;
    }
    return finish(vz::run_unsuper_cls_self_test(work_dir), out_json);
}

int vz_train_vlm_adapter(
    const char* config_json,
    const char* samples_json,
    const char* output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user,
    char** out_json) {
    if (!config_json || !samples_json || !output_dir) {
        g_last_error = "VLM 微調訓練參數不可為空。";
        return 1;
    }
    return finish(
        vz::train_vlm_adapter(config_json, samples_json, output_dir, stop_flag, progress, user),
        out_json);
}

int vz_infer_vlm_adapter(
    const char* config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    char** out_json) {
    if (!config_json || !image) {
        g_last_error = "VLM 微調推理參數不可為空。";
        return 1;
    }
    vz::cpu_share_apply_infer_threads();
    return finish_infer(vz::infer_vlm_adapter(config_json, image, width, height, channels), out_json);
}

int vz_run_vlm_adapter_self_test(const char* work_dir, char** out_json) {
    if (!work_dir) {
        g_last_error = "VLM 微調自我測試工作目錄不可為空。";
        return 1;
    }
    return finish(vz::run_vlm_adapter_self_test(work_dir), out_json);
}


int vz_benchmark_inference_speed(const char* config_json, char** out_json) {
    if (!config_json) {
        g_last_error = "訓練前推理速度預估參數不可為空。";
        return 1;
    }
    return finish(vz::benchmark_inference_speed(config_json), out_json);
}

int vz_infer_segmentation_batch(
    const char* config_json,
    const unsigned char* images,
    int batch_count,
    int width,
    int height,
    int channels,
    float* out_probs,
    int out_probs_len,
    char** out_json) {
    if (!config_json || !images) {
        g_last_error = "批次分割推理參數不可為空。";
        return 1;
    }
    vz::cpu_share_apply_infer_threads();
    return finish_infer(
        vz::infer_segmentation_batch(config_json, images, batch_count, width, height, channels, out_probs, out_probs_len),
        out_json);
}

int vz_infer_segmentation_fast(
    const char* config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    char** out_json) {
    if (!config_json || !image) {
        g_last_error = "極速判定分割推理參數不可為空。";
        return 1;
    }
    vz::cpu_share_apply_infer_threads();
    return finish_infer(
        vz::infer_segmentation_fast(config_json, image, width, height, channels),
        out_json);
}


int vz_eval_segmentation_loss(
    const char* config_json,
    const float* logits,
    int batch,
    int classes,
    int height,
    int width,
    const int* labels,
    char** out_json) {
    if (!config_json || !logits || !labels) {
        g_last_error = "分割損失評估參數不可為空。";
        return 1;
    }
    return finish(
        vz::eval_segmentation_loss(config_json, logits, batch, classes, height, width, labels),
        out_json);
}

int vz_set_cpu_threads(int intra_op, int inter_op) {
    vz::cpu_share_ensure_init();
    vz::cpu_share_set_mode(intra_op);
    vz::cpu_share_pin_interop_once();
    (void)inter_op;
    return vz::set_cpu_threads(intra_op, 1);
}

int vz_cpu_share_init(void) {
    vz::cpu_share_ensure_init();
    return 0;
}

int vz_cpu_share_physical_cores(void) {
    return vz::cpu_share_physical_cores();
}

int vz_cpu_share_env_locked(void) {
    return vz::cpu_share_env_locked() ? 1 : 0;
}

int vz_cpu_share_register_session(int is_cpu) {
    return vz::cpu_share_register_session(is_cpu);
}

void vz_cpu_share_unregister_session(int token) {
    vz::cpu_share_unregister_session(token);
}

void vz_cpu_share_set_session_cpu(int token, int is_cpu) {
    vz::cpu_share_set_session_cpu(token, is_cpu);
}

int vz_cpu_share_cpu_model_count(void) {
    return vz::cpu_share_cpu_model_count();
}

int vz_cpu_share_peer_model_count(void) {
    return vz::cpu_share_peer_model_count();
}

void vz_cpu_share_set_peer_models(int models) {
    vz::cpu_share_set_peer_models(models);
}

int vz_cpu_share_compute_intra(int physical_cores, int cpu_models) {
    return vz::cpu_share_compute_intra(physical_cores, cpu_models);
}

int vz_cpu_share_apply_infer_threads(void) {
    return vz::cpu_share_apply_infer_threads();
}

int vz_cpu_share_this_thread_threads(void) {
    return vz::cpu_share_this_thread_threads();
}

void vz_cpu_share_set_this_thread_threads(int n) {
    vz::cpu_share_set_this_thread_threads(n);
}

int vz_clone_from_blob(
    const void* ptr,
    int width,
    int height,
    int stride,
    int channels,
    unsigned char* out,
    int out_len) {
    std::string error;
    std::vector<uint8_t> dest;
    if (!vz::clone_u8_from_blob(static_cast<const uint8_t*>(ptr), width, height, stride, channels, dest, error)) {
        g_last_error = error.empty() ? "無法從像素緩衝複製。" : error;
        return 1;
    }
    if (!out || out_len < static_cast<int>(dest.size())) {
        g_last_error = "輸出緩衝長度不足。";
        return 1;
    }
    std::memcpy(out, dest.data(), dest.size());
    g_last_error.clear();
    return 0;
}

int vz_get_cpu_threads(int* out_intra_op, int* out_inter_op) {
    int intra = 1;
    int inter = 1;
    vz::get_cpu_threads(intra, inter);
    if (out_intra_op) *out_intra_op = intra;
    if (out_inter_op) *out_inter_op = inter;
    return 0;
}

int vz_release_model_cache(const char* weights_utf8) {
    try {
        vz::release_infer_model_cache(weights_utf8 ? weights_utf8 : "");
        g_last_error.clear();
        return 0;
    } catch (const std::exception& ex) {
        g_last_error = std::string("釋放模型快取失敗：") + ex.what();
        return 1;
    }
}

int vz_seg_model_cache_count(void) {
    try {
        return vz::seg_infer_model_cache_count();
    } catch (...) {
        return 0;
    }
}

void vz_infer_diag_reset_thread(void) {
    vz::infer_diag_reset_thread();
}

int vz_infer_diag_thread_json(char** out_json) {
    if (out_json)
        *out_json = nullptr;
    try {
        const std::string json = vz::infer_diag_thread_json();
        if (out_json) {
            *out_json = dup_utf8(json.empty() ? "{}" : json);
            if (!*out_json) {
                g_last_error = "無法配置推論診斷 JSON。";
                return 2;
            }
        }
        g_last_error.clear();
        return 0;
    } catch (const std::exception& ex) {
        g_last_error = std::string("讀取推論診斷失敗：") + ex.what();
        return 1;
    }
}

}  // extern "C"
