#include "vz_seg_engine.h"
#include "vz_cpu_share.h"

namespace vz {
namespace {

EngineResult no_torch(const char* action) {
    EngineResult r;
    r.code = 10;
    r.error = std::string("目前建置未連結 LibTorch，無法") + action +
              "。請在 Windows 以 VZ_LIBTORCH_DIR 指向 D:\\third_party\\libtorch 後重新編譯 VzAiStudio.Native.dll。";
    r.json = std::string("{\"ok\":false,\"hasLibTorch\":false,\"message\":\"") + r.error + "\"}";
    return r;
}

}  // namespace

EngineResult probe_device() {
    EngineResult r;
    r.code = 0;
    r.json =
        "{"
        "\"hasLibTorch\":false,"
        "\"torchVersion\":\"\","
        "\"cudaAvailable\":false,"
        "\"deviceCount\":0,"
        "\"deviceName\":\"\","
        "\"vramTotalMb\":0,"
        "\"vramFreeMb\":0,"
        "\"libtorchHasCuda\":false,"
        "\"resolvedDevice\":\"CPU\","
        "\"message\":\"此 VzAiStudio.Native 為未連結 LibTorch 的 stub，無法使用 GPU／CPU 訓練。無顯卡時請連結 CPU-only LibTorch。\""
        "}";
    return r;
}

EngineResult train_segmentation(
    const std::string&,
    const std::string&,
    const std::string&,
    volatile int*,
    vz_progress_cb,
    void*) {
    return no_torch("訓練分割模型");
}

EngineResult infer_segmentation(
    const std::string&,
    const unsigned char*,
    int,
    int,
    int,
    float*,
    int) {
    return no_torch("執行分割推理");
}

EngineResult run_self_test(const std::string&) {
    return no_torch("執行 LibTorch 自我測試");
}

EngineResult train_detection(
    const std::string&,
    const std::string&,
    const std::string&,
    volatile int*,
    vz_progress_cb,
    void*) {
    return no_torch("訓練檢測模型");
}

EngineResult infer_detection(
    const std::string&,
    const unsigned char*,
    int,
    int,
    int) {
    return no_torch("執行檢測推理");
}

EngineResult run_detection_self_test(const std::string&) {
    return no_torch("執行檢測 LibTorch 自我測試");
}

EngineResult run_detr_self_test(const std::string&) {
    return no_torch("執行 DETR LibTorch 自我測試");
}

EngineResult run_rfdetr_seg_self_test(const std::string&) {
    return no_torch("執行 RF-DETR-Seg LibTorch 自我測試");
}

EngineResult preload_rfdetr_seg(const std::string&) {
    return no_torch("預載 RF-DETR-Seg");
}

EngineResult run_jit_device_graph_self_test_engine(const std::string&) {
    return no_torch("執行 TorchScript 圖裝置自我測試");
}

EngineResult train_classification(
    const std::string&,
    const std::string&,
    const std::string&,
    volatile int*,
    vz_progress_cb,
    void*) {
    return no_torch("訓練分類模型");
}

EngineResult infer_classification(
    const std::string&,
    const unsigned char*,
    int,
    int,
    int,
    float*,
    int) {
    return no_torch("執行分類推理");
}

EngineResult run_classification_self_test(const std::string&) {
    return no_torch("執行分類 LibTorch 自我測試");
}

EngineResult train_location(
    const std::string&,
    const std::string&,
    const std::string&,
    volatile int*,
    vz_progress_cb,
    void*) {
    return no_torch("訓練定位模型");
}

EngineResult infer_location(
    const std::string&,
    const unsigned char*,
    int,
    int,
    int) {
    return no_torch("執行定位推理");
}

EngineResult run_location_self_test(const std::string&) {
    return no_torch("執行定位 LibTorch 自我測試");
}

EngineResult train_ocr(
    const std::string&,
    const std::string&,
    const std::string&,
    volatile int*,
    vz_progress_cb,
    void*) {
    return no_torch("訓練 OCR 模型");
}

EngineResult infer_ocr(
    const std::string&,
    const unsigned char*,
    int,
    int,
    int) {
    return no_torch("執行 OCR 推理");
}

EngineResult run_ocr_self_test(const std::string&) {
    return no_torch("執行 OCR LibTorch 自我測試");
}

EngineResult train_unsuper_seg(
    const std::string&,
    const std::string&,
    const std::string&,
    volatile int*,
    vz_progress_cb,
    void*) {
    return no_torch("訓練非監督分割模型");
}

EngineResult infer_unsuper_seg(
    const std::string&,
    const unsigned char*,
    int,
    int,
    int,
    float*,
    int) {
    return no_torch("執行非監督分割推理");
}

EngineResult run_unsuper_seg_self_test(const std::string&) {
    return no_torch("執行非監督分割 LibTorch 自我測試");
}

EngineResult train_unsuper_cls(
    const std::string&,
    const std::string&,
    const std::string&,
    volatile int*,
    vz_progress_cb,
    void*) {
    return no_torch("訓練非監督分類模型");
}

EngineResult infer_unsuper_cls(
    const std::string&,
    const unsigned char*,
    int,
    int,
    int,
    float*,
    int) {
    return no_torch("執行非監督分類推理");
}

EngineResult run_unsuper_cls_self_test(const std::string&) {
    return no_torch("執行非監督分類 LibTorch 自我測試");
}

EngineResult train_vlm_adapter(
    const std::string&,
    const std::string&,
    const std::string&,
    volatile int*,
    vz_progress_cb,
    void*) {
    return no_torch("訓練本機輕量視覺提示微調模型");
}

EngineResult infer_vlm_adapter(
    const std::string&,
    const unsigned char*,
    int,
    int,
    int) {
    return no_torch("執行本機輕量視覺提示微調模型推理");
}

EngineResult run_vlm_adapter_self_test(const std::string&) {
    return no_torch("執行 VLM adapter LibTorch 自我測試");
}


EngineResult benchmark_inference_speed(const std::string&) {
    return no_torch("執行訓練前推理速度預估");
}

EngineResult infer_segmentation_batch(
    const std::string&,
    const unsigned char*,
    int,
    int,
    int,
    int,
    float*,
    int) {
    return no_torch("執行批次分割推理");
}

EngineResult infer_segmentation_fast(
    const std::string&,
    const unsigned char*,
    int,
    int,
    int) {
    return no_torch("執行極速判定分割推理");
}


EngineResult eval_segmentation_loss(
    const std::string&,
    const float*,
    int,
    int,
    int,
    int,
    const int*) {
    return no_torch("計算分割損失");
}

int set_cpu_threads(int intra_op, int) {
    cpu_share_set_mode(intra_op);
    cpu_share_apply_infer_threads();
    return 0;
}

void get_cpu_threads(int& intra_op, int& inter_op) {
    intra_op = cpu_share_this_thread_threads();
    inter_op = 1;
}

void release_infer_model_cache(const std::string&) {}

int seg_infer_model_cache_count() { return 0; }

}  // namespace vz
