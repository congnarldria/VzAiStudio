#pragma once

#include "vz_native_api.h"

#include <string>

namespace vz {

struct EngineResult {
    int code = 0;
    std::string json;
    std::string error;
};

EngineResult probe_device();
EngineResult train_segmentation(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user);
EngineResult infer_segmentation(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    float* out_prob,
    int out_prob_len);
EngineResult run_self_test(const std::string& work_dir);

EngineResult train_detection(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user);
EngineResult infer_detection(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels);
EngineResult run_detection_self_test(const std::string& work_dir);
EngineResult run_detr_self_test(const std::string& work_dir);
EngineResult run_rfdetr_seg_self_test(const std::string& work_dir);
EngineResult preload_rfdetr_seg(const std::string& config_json);
EngineResult run_jit_device_graph_self_test_engine(const std::string& json);

EngineResult train_classification(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user);
EngineResult infer_classification(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    float* out_cam,
    int out_cam_len);
EngineResult run_classification_self_test(const std::string& work_dir);

EngineResult geom_match_find(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels);

EngineResult train_location(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user);
EngineResult infer_location(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels);
EngineResult run_location_self_test(const std::string& work_dir);

EngineResult train_ocr(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user);
EngineResult infer_ocr(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels);
EngineResult run_ocr_self_test(const std::string& work_dir);

EngineResult train_unsuper_seg(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user);
EngineResult infer_unsuper_seg(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    float* out_score,
    int out_score_len);
EngineResult run_unsuper_seg_self_test(const std::string& work_dir);

EngineResult train_unsuper_cls(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user);
EngineResult infer_unsuper_cls(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    float* out_score,
    int out_score_len);
EngineResult run_unsuper_cls_self_test(const std::string& work_dir);

EngineResult train_vlm_adapter(
    const std::string& config_json,
    const std::string& samples_json,
    const std::string& output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user);
EngineResult infer_vlm_adapter(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels);
EngineResult run_vlm_adapter_self_test(const std::string& work_dir);


EngineResult benchmark_inference_speed(const std::string& config_json);
EngineResult benchmark_segmentation_speed(const std::string& config_json);
EngineResult benchmark_detection_speed(const std::string& config_json);

EngineResult infer_segmentation_batch(
    const std::string& config_json,
    const unsigned char* images,
    int batch_count,
    int width,
    int height,
    int channels,
    float* out_probs,
    int out_probs_len);

EngineResult infer_segmentation_fast(
    const std::string& config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels);


EngineResult eval_segmentation_loss(
    const std::string& config_json,
    const float* logits,
    int batch,
    int classes,
    int height,
    int width,
    const int* labels);

int set_cpu_threads(int intra_op, int inter_op);
void get_cpu_threads(int& intra_op, int& inter_op);

/// 釋放指定權重路徑上的推論模型快取（分割、檢測、非監督等）。
void release_infer_model_cache(const std::string& weights);
/// 分割推論快取目前保留的模型數。
int seg_infer_model_cache_count();

void release_seg_infer_cache(const std::string& weights);
int count_seg_infer_cache();
void release_unsuper_seg_infer_cache(const std::string& weights);
void release_det_infer_cache(const std::string& weights);
void release_detr_infer_cache(const std::string& weights);

}  // namespace vz
