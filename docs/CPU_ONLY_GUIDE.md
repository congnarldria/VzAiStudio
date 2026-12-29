# 無顯卡／CPU-only 執行說明 / CPU-only execution guide

[繁體中文](#繁體中文) | [English](#english)

---

## 繁體中文

VzAiStudio 把 **CPU 當成一等公民**。任何機器即使沒有 NVIDIA 顯卡、也沒有 `nvcuda.dll`，都必須能啟動、訓練與推理。

### 裝置模式

- `Auto`：有可用 CUDA 就用 GPU；否則自動改用 CPU，並顯示「未偵測到可用 CUDA 顯卡，自動改用 CPU 執行」。
- `CUDA`：沒有可用顯卡時誠實回報錯誤，不會假裝成功。
- `CPU`：強制 float32，並停用 FP16。

「設定 → 硬體選擇」可分別設定訓練與推理的裝置模式、最大 GPU 數量、多卡優先權與 CPU 執行緒數。  
**最大 GPU 數量設為 0 時，一律強制走 CPU（FP32，停用 FP16）。**

### 建置

1. 無顯卡電腦請安裝 **CPU-only LibTorch**。
2. 執行 `scripts/build-native-cpu.ps1`。
3. 只會產出單一 `VzAiStudio.Native.dll`。不要新增其他原生 DLL，不要啟用 CUDA 語言，不要編譯 `.cu`。

若使用 CUDA 版 LibTorch，MSVC 會 delay-load `torch_cuda.dll`／`c10_cuda.dll`。這只是延遲載入，不是錯誤。程式會先確認 `nvcuda.dll` 存在，才載入 CUDA 相依 DLL，因此無驅動電腦不應在 DLL 初始化期當機。無顯卡部署仍建議改用 CPU-only LibTorch。

### 路徑

Windows 繁體中文路徑必須走 `utf8_to_path`／`path_to_utf8`，以及 `std::ostream`／`std::istream` 版的權重存取。

---

## English

VzAiStudio treats the **CPU as a first-class device**. Any machine must be able to start, train, and run inference even when it has no NVIDIA GPU and no `nvcuda.dll`.

### Device modes

- `Auto`: use the GPU when CUDA is available; otherwise fall back to CPU and show “未偵測到可用 CUDA 顯卡，自動改用 CPU 執行” (“No usable CUDA GPU was detected; automatically switching to CPU.”).
- `CUDA`: fail honestly when no usable GPU is present. The program does not pretend to succeed.
- `CPU`: force float32 and disable FP16.

**Settings → Hardware** can set the device mode, maximum GPU count, multi-GPU priority, and CPU thread count separately for training and inference.  
**When the maximum GPU count is 0, execution is always forced onto the CPU (FP32, FP16 disabled).**

### Build

1. On a machine without a GPU, install **CPU-only LibTorch**.
2. Run `scripts/build-native-cpu.ps1`.
3. The build produces a single `VzAiStudio.Native.dll`. Do not add another native DLL, enable the CUDA language, or compile `.cu` files.

If you use a CUDA LibTorch build, MSVC delay-loads `torch_cuda.dll` / `c10_cuda.dll`. That delay-load is expected, not an error. The program checks that `nvcuda.dll` exists before loading CUDA-dependent DLLs, so a machine without the NVIDIA driver should not crash during DLL initialization. For GPU-less deployment, CPU-only LibTorch is still recommended.

### Paths

Windows Traditional Chinese paths must go through `utf8_to_path` / `path_to_utf8`, and weight I/O must use the `std::ostream` / `std::istream` overloads.
