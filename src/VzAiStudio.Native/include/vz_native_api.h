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

/// C ABI 版本。第 7 階段為 1；第 8 階段檢測／分類升為 2；第 9 階段定位／幾何匹配／OCR 升為 3；
/// 第 10 階段非監督分割／分類升為 4；第 13 階段 VLM 本機輕量視覺提示微調升為 5。
/// 第 7～10 階段所有 API 完全相容不變。
VZ_NATIVE_API int vz_get_api_version(void);

/// 最近一次錯誤的 UTF-8 字串。無錯誤時回傳空字串。指標由 DLL 持有，勿釋放。
VZ_NATIVE_API const char* vz_get_last_error(void);

/// 釋放由本 DLL 配置、並透過 out_json 交回的字串。
VZ_NATIVE_API void vz_free_string(char* s);

/// 探測 LibTorch／CUDA 裝置，成功時 *out_json 為 UTF-8 JSON，須以 vz_free_string 釋放。
/// 回傳 0 表示成功。
VZ_NATIVE_API int vz_probe_device(char** out_json);

/// 在任何 CUDA／cuBLAS 初始化之前設定 CUBLAS_WORKSPACE_CONFIG，並釘選 LibTorch DLL 搜尋。
VZ_NATIVE_API int vz_prepare_cuda_runtime(void);

/// 行程結束前同步 CUDA。PowerShell 驗收腳本在結束前呼叫，避免卸載 DLL 時 0xC0000409。
VZ_NATIVE_API int vz_release_cuda_runtime(void);

/// 診斷 JSON：CUBLAS Win32／CRT、已載入 CUDA DLL 完整路徑。須以 vz_free_string 釋放。
VZ_NATIVE_API int vz_cuda_runtime_diagnostics(char** out_json);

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

/// 檢測訓練。支援 Simple／Medium／Complex、RT-DETR-R18、D-FINE-N、highPrecision、resume=true 續訓、device=auto|cpu|cuda。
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

/// DETR 自我測試：gradCheck、合成資料收斂、訓練後 BatchNorm 推論一致性。缺權重時誠實失敗。
VZ_NATIVE_API int vz_run_detr_self_test(const char* work_dir, char** out_json);

/// RF-DETR-Seg 自我測試：遮罩解碼、座標還原、灰階輸入與 CPU／CUDA 前向。
VZ_NATIVE_API int vz_run_rfdetr_seg_self_test(const char* work_dir, char** out_json);

/// 載入 RF-DETR-Seg 並暖機。config_json 與推論組態相同。成功時 *out_json 含 loadMs／warmupMs。
VZ_NATIVE_API int vz_preload_rfdetr_seg(const char* config_json, char** out_json);

/// CPU 可跑：掃描 TorchScript 圖是否仍有寫死的 device 常數，並確認載入改寫後已清除。
VZ_NATIVE_API int vz_run_jit_device_graph_self_test(const char* json, char** out_json);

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

/// 傳統邊緣金字塔幾何匹配。不依賴 LibTorch，無顯卡也可執行。
/// config_json 含模板、角度／縮放搜尋、分數閾值、NMS、ROI／遮罩。
/// 成功時 *out_json 含 matches：classId、x、y、angleDeg、scale、score。
VZ_NATIVE_API int vz_geom_match_find(
    const char* config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    char** out_json);

/// 定位訓練。支援 Fast／HighPrecision、predictAngle、predictSize、resume=true、device=auto|cpu|cuda。
VZ_NATIVE_API int vz_train_location(
    const char* config_json,
    const char* samples_json,
    const char* output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user,
    char** out_json);

/// 定位推理。成功時 *out_json 含關鍵點（座標已夾限在影像邊界）。
VZ_NATIVE_API int vz_infer_location(
    const char* config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    char** out_json);

/// 定位自我測試（含續訓與 CPU 重載）。無 LibTorch 時誠實失敗。
VZ_NATIVE_API int vz_run_location_self_test(const char* work_dir, char** out_json);

/// OCR 訓練。支援 resume=true、device=auto|cpu|cuda、白底黑字／黑底白字極性前處理。
VZ_NATIVE_API int vz_train_ocr(
    const char* config_json,
    const char* samples_json,
    const char* output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user,
    char** out_json);

/// OCR 推理。成功時 *out_json 含字元框與類別（座標已夾限在影像邊界）。
VZ_NATIVE_API int vz_infer_ocr(
    const char* config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    char** out_json);

/// OCR 自我測試（含續訓、極性與 CPU 重載）。無 LibTorch 時誠實失敗。
VZ_NATIVE_API int vz_run_ocr_self_test(const char* work_dir, char** out_json);

/// 非監督分割訓練。只用 OK 圖。支援 Simple／Complex、邏輯類缺陷、切分訓練、resume=true、device=auto|cpu|cuda。
/// architecture="patchcore" 時建立 PatchCore 記憶庫；推論依模型檔頭自動辨識。分類 API 亦同。
VZ_NATIVE_API int vz_train_unsuper_seg(
    const char* config_json,
    const char* samples_json,
    const char* output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user,
    char** out_json);

/// 非監督分割推理。out_score 長度至少 width*height，回傳異常得分圖（一般 0..1；邏輯類缺陷 0..2）。
VZ_NATIVE_API int vz_infer_unsuper_seg(
    const char* config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    float* out_score,
    int out_score_len,
    char** out_json);

/// 非監督分割自我測試（含續訓與 CPU 重載）。無 LibTorch 時誠實失敗。
VZ_NATIVE_API int vz_run_unsuper_seg_self_test(const char* work_dir, char** out_json);

/// 非監督分類訓練。只用 OK 圖。自編碼器重建＋潛在特徵中心距離。resume=true、device=auto|cpu|cuda。
VZ_NATIVE_API int vz_train_unsuper_cls(
    const char* config_json,
    const char* samples_json,
    const char* output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user,
    char** out_json);

/// 非監督分類推理。out_score 可為空；非空時長度至少 width*height，回傳異常熱圖。
/// 成功時 *out_json 含異常得分、OK／NG 與缺陷半徑。
VZ_NATIVE_API int vz_infer_unsuper_cls(
    const char* config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    float* out_score,
    int out_score_len,
    char** out_json);

/// 非監督分類自我測試（含續訓與 CPU 重載）。無 LibTorch 時誠實失敗。
VZ_NATIVE_API int vz_run_unsuper_cls_self_test(const char* work_dir, char** out_json);

/// 本機輕量視覺提示微調模型訓練（LibTorch，非大型 Qwen／VLM 權重）。
/// 支援 Simple／Complex、推理尺寸 128..1024、resume=true 續訓、inheritWeightsPath 繼承上次模型、
/// device=auto|cpu|cuda。CPU 強制 float32。
VZ_NATIVE_API int vz_train_vlm_adapter(
    const char* config_json,
    const char* samples_json,
    const char* output_dir,
    volatile int* stop_flag,
    vz_progress_cb progress,
    void* user,
    char** out_json);

/// 本機輕量視覺提示微調模型推理。成功時 *out_json 含候選框（座標已夾限在影像邊界）。
VZ_NATIVE_API int vz_infer_vlm_adapter(
    const char* config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    char** out_json);

/// VLM adapter 自我測試（train → resume → inherit → cpuReloadOk，並回傳真實遞減 loss 曲線）。
/// 無 LibTorch 時誠實失敗。
VZ_NATIVE_API int vz_run_vlm_adapter_self_test(const char* work_dir, char** out_json);


/// 訓練前推理速度預估：在記憶體中建立對應真實模型（含 eval() 與 Conv+BN 融合），
/// 以 torch::NoGradGuard 執行真實前向 warmup＋量測，絕不落盤、不動任何既有權重或快取。
/// 成功時 *out_json 含實際運算裝置、參數量、medianMs、minMs、p90Ms、fps 等欄位，須以 vz_free_string 釋放。
/// 回傳 0 表示成功。
VZ_NATIVE_API int vz_benchmark_inference_speed(const char* config_json, char** out_json);

/// 批次分割推理：將 batch_count 張同尺寸影像（連續排列於 images，每張 width * height * channels bytes）
/// 一次組成 (N, C, H, W) 張量送入模型前向計算，大幅降低多段／切片檢查的呼叫與啟動開銷。
/// out_probs 長度至少 batch_count * num_classes * width * height，依 [batch][class][y][x] 排列；
/// 若 out_probs 為 nullptr 且啟用 fastDecision=true，則僅在裝置端計算 OK/NG 與缺陷面積／外接框並透過 out_json 回傳。
/// 成功時回傳 0，*out_json 須以 vz_free_string 釋放。
VZ_NATIVE_API int vz_infer_segmentation_batch(
    const char* config_json,
    const unsigned char* images,
    int batch_count,
    int width,
    int height,
    int channels,
    float* out_probs,
    int out_probs_len,
    char** out_json);

/// 極速判定模式分割推理：僅在 GPU/CPU 端直接計算 OK/NG、各類別缺陷像素面積與外接框，
/// 不拷貝整張 float32 機率熱圖回主記憶體，適合產線高速節拍檢測。
/// 成功時回傳 0，*out_json 須以 vz_free_string 釋放。
VZ_NATIVE_API int vz_infer_segmentation_fast(
    const char* config_json,
    const unsigned char* image,
    int width,
    int height,
    int channels,
    char** out_json);


/// 以給定 logits／標籤計算分割損失（CPU float32）。config_json 使用與訓練相同的損失與類別權重欄位。
/// computeGradients=true 時回傳 logits 梯度，供測試確認加權方向。成功時 *out_json 須以 vz_free_string 釋放。
VZ_NATIVE_API int vz_eval_segmentation_loss(
    const char* config_json,
    const float* logits,
    int batch,
    int classes,
    int height,
    int width,
    const int* labels,
    char** out_json);

/// 設定 CPU 執行緒模式。intra_op > 0 表示固定 N 條；intra_op == 0 表示自動（實體核心÷CPU 模型數）。
/// inter_op 固定為 1。不再使用舊的「多模型時 intra=1」硬性規定。
/// 回傳 0 表示成功。
VZ_NATIVE_API int vz_set_cpu_threads(int intra_op, int inter_op);

/// 查詢目前執行緒的 CPU intra-op 與 inter-op 執行緒數。回傳 0 表示成功。
VZ_NATIVE_API int vz_get_cpu_threads(int* out_intra_op, int* out_inter_op);

/// 啟動時初始化 CPU 核心分配：偵測實體核心、必要時設定 OpenMP 預設，並寫入 studio.log。
VZ_NATIVE_API int vz_cpu_share_init(void);

/// 查詢實體核心數。
VZ_NATIVE_API int vz_cpu_share_physical_cores(void);

/// 機器是否已設定 OMP_NUM_THREADS／MKL_NUM_THREADS。1 表示已設定、不自動分配。
VZ_NATIVE_API int vz_cpu_share_env_locked(void);

/// 登記一個推論 session。is_cpu 非 0 才計入 CPU 模型數。回傳權杖。
VZ_NATIVE_API int vz_cpu_share_register_session(int is_cpu);

/// 取消登記推論 session。
VZ_NATIVE_API void vz_cpu_share_unregister_session(int token);

/// 更新 session 是否走 CPU。
VZ_NATIVE_API void vz_cpu_share_set_session_cpu(int token, int is_cpu);

/// 目前開著的 CPU 模型數。
VZ_NATIVE_API int vz_cpu_share_cpu_model_count(void);

/// 跨行程同時跑時指定的整機 CPU 模型數；0 表示未指定。
VZ_NATIVE_API int vz_cpu_share_peer_model_count(void);

/// 設定跨行程整機 CPU 模型數；0 表示只看本行程。
VZ_NATIVE_API void vz_cpu_share_set_peer_models(int models);

/// 計算 max(1, 實體核心÷CPU模型數)。cpu_models<=0 時以 1 計。
VZ_NATIVE_API int vz_cpu_share_compute_intra(int physical_cores, int cpu_models);

/// 在呼叫端這條執行緒套用推論執行緒數，回傳本執行緒實際執行緒數。
VZ_NATIVE_API int vz_cpu_share_apply_infer_threads(void);

/// 查詢目前執行緒實際使用的執行緒數。
VZ_NATIVE_API int vz_cpu_share_this_thread_threads(void);

/// 釋放指定權重路徑在原生推論快取中的模型。weights_utf8 為 UTF-8 路徑。
/// 成功回傳 0。未連結 LibTorch 時仍回傳 0。不影響其他路徑的快取。
VZ_NATIVE_API int vz_release_model_cache(const char* weights_utf8);

/// 目前分割推論快取中的模型數量。未連結 LibTorch 時回傳 0。
VZ_NATIVE_API int vz_seg_model_cache_count(void);

/// 測試用：只設定目前執行緒的 OpenMP 執行緒數。
VZ_NATIVE_API void vz_cpu_share_set_this_thread_threads(int n);

/// 以 torch::from_blob 讀取 uint8 像素緩衝再 clone 到 out。CPU 路徑必須可用。
/// 回傳 0 表示成功。out_len 必須至少為 width×height×channels。
VZ_NATIVE_API int vz_clone_from_blob(
    const void* ptr,
    int width,
    int height,
    int stride,
    int channels,
    unsigned char* out,
    int out_len);

/// 重設目前執行緒的原生推論診斷累計。兩段式流程在一次 Run 內會呼叫多次。
VZ_NATIVE_API void vz_infer_diag_reset_thread(void);

/// 讀取目前執行緒最近一次與累計的原生推論診斷 JSON。成功回傳 0，*out_json 須以 vz_free_string 釋放。
VZ_NATIVE_API int vz_infer_diag_thread_json(char** out_json);

#ifdef __cplusplus
}
#endif
