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

}  // namespace vz
