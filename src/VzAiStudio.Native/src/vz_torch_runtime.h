#pragma once

#include <torch/torch.h>

#include <filesystem>
#include <string>
#include <vector>

namespace vz {

struct DeviceChoice {
    bool ok = true;
    bool use_cuda = false;
    bool use_fp16 = false;
    int cpu_threads = 1;
    torch::Device device{torch::kCPU};
    std::string requested = "auto";
    std::string resolved = "cpu";
    std::string message;
    std::string error;
};

std::string normalize_device_mode(std::string mode, bool prefer_cuda);
bool cuda_available_safe();
int default_cpu_threads();
void apply_cpu_threads(int threads);
DeviceChoice resolve_device(const std::string& mode_in, bool prefer_cuda, bool want_fp16, int cpu_threads);
std::string device_name(const torch::Device& d);
std::string torch_version_text();

/// 只把浮點參數／緩衝轉型，絕不呼叫 model->to(kFloat32/kFloat16)，以免破壞 BatchNorm2d::num_batches_tracked。
void convert_floating_dtype(torch::nn::Module& module, torch::ScalarType dtype);

std::filesystem::path utf8_to_path(const std::string& path);
std::string path_to_utf8(const std::filesystem::path& path);
bool read_file_bytes(const std::string& path, std::vector<uint8_t>& out);

}  // namespace vz
