# 無顯卡／CPU-only 執行說明

VzAiStudio 把 **CPU 當成一等公民**。任何機器即使沒有 NVIDIA 顯卡、也沒有 `nvcuda.dll`，都必須能啟動、訓練與推理。

## 裝置模式

- `Auto`：有可用 CUDA 就用 GPU；否則自動改用 CPU，並顯示「未偵測到可用 CUDA 顯卡，自動改用 CPU 執行」。
- `CUDA`：沒有可用顯卡時誠實回報錯誤，不會假裝成功。
- `CPU`：強制 float32，並停用 FP16。

YOLO11 偵測與實例分割同樣可在 CPU 以 FP32 訓練與推論。權重須由使用者自行放到 `%LOCALAPPDATA%\VzAiStudio\models\yolo\`，見 [`YOLO11.md`](YOLO11.md)。

SAM 智能標注預設走 ONNX Runtime 的 CPU 執行提供者（FP32）。Auto／CUDA 只有在偵測到可用驅動時才嘗試 CUDA，失敗會回退 CPU。沒有 `nvcuda.dll` 不得崩潰。權重須由使用者自行放到 `%LOCALAPPDATA%\VzAiStudio\models\sam\`，見 [`SAM_ANNOTATION.md`](SAM_ANNOTATION.md)。

「設定 → 硬體選擇」可分別設定訓練與推理的裝置模式、最大 GPU 數量、多卡優先權與 CPU 執行緒數。  
**最大 GPU 數量設為 0 時，一律強制走 CPU（FP32，停用 FP16）。**

## 建置

1. 無顯卡電腦請安裝 **CPU-only LibTorch**。
2. 執行 `scripts/build-native-cpu.ps1`。
3. 只會產出單一 `VzAiStudio.Native.dll`。不要新增其他原生 DLL，不要啟用 CUDA 語言，不要編譯 `.cu`。

若使用 CUDA 版 LibTorch，MSVC 會 delay-load `torch_cuda.dll`／`c10_cuda.dll`。這只是延遲載入，不是錯誤。程式會先確認 `nvcuda.dll` 存在，才載入 CUDA 相依 DLL，因此無驅動電腦不應在 DLL 初始化期當機。無顯卡部署仍建議改用 CPU-only LibTorch。

## 路徑

Windows 繁體中文路徑必須走 `utf8_to_path`／`path_to_utf8`，以及 `std::ostream`／`std::istream` 版的權重存取。
