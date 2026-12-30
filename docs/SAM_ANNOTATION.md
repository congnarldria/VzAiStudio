# SAM 互動標註

分割標注畫面可用 SAM（Segment Anything）依正點、負點或框產生遮罩草稿。草稿不會立刻寫入標注：可接受、用筆刷／橡皮擦修正，或捨棄。接受後寫入目前類別，顏色沿用專案標註色（預設綠 `#2ECC71`）。

產品執行時只用 C# 與 Microsoft.ML.OnnxRuntime，不呼叫 Python、PySide6 或 Rust。

## 權重（使用者自行下載，不進 git）

權重與 `sam.json` 放到：

```
%LOCALAPPDATA%\VzAiStudio\models\sam\
```

也可設環境變數 `VZ_SAM_MODELS_DIR` 指向同一結構的資料夾。找不到檔案、授權不允許商用、或 SHA256 不符時，SAM 按鈕會停用，旁邊顯示原因，不會假裝已載入。

建議使用 Apache-2.0 的 MobileSAM ONNX（CPU 也跑得動）：

| 檔案 | 來源 | SHA256 |
|---|---|---|
| encoder.onnx | https://huggingface.co/enzim/MobileSAM-ONNX | f04642fac98b9b61597adec652b3f94f5165fafdcb2d2f6cda50615dcf075c2e |
| decoder.onnx | https://huggingface.co/enzim/MobileSAM-ONNX | b2f74183732e1bd499ec8087d8338f4bcd46272dde4d927831ad6488ccd622c0 |

原始模型：

- MobileSAM：https://github.com/ChaoningZhang/MobileSAM ，權重 `weights/mobile_sam.pt`，授權 Apache-2.0
- Segment Anything（SAM）：https://github.com/facebookresearch/segment-anything ，授權 Apache-2.0
- EfficientSAM：https://github.com/yformer/EfficientSAM ，授權 Apache-2.0

把 `docs/sam.example.json` 複製成上述資料夾的 `sam.json`。若改用其他允許商用的匯出檔，請一併改檔名、SHA256、來源 URL 與 `encoderInput`（`normalized` 或 `raw255`）。

`sam.json` 同時接受舊格式（`sourceUrl`、`encoderSha256`、`decoderSha256`）與實際格式（`format: vzsam`、`source`、`encoder.{file,sha256}`、`decoder.{file,sha256}`、`resizeMode`）。

只接受 Apache-2.0、MIT、BSD-2-Clause、BSD-3-Clause。含非商業（NC）條款的權重會被拒絕。

## 操作

1. 按左側 SAM 互動標註按鈕。畫面上的按鈕文字目前仍可能顯示舊名稱，以實際畫面為準。
2. 左鍵點正點（綠＋），右鍵或 Shift＋左鍵點負點（紅－），左鍵拖曳拉框。
3. 第一次處理該影像時會跑 encoder，進度列可按停止。之後同一張圖只跑 decoder。
4. 草稿出現後，可改選筆刷／橡皮擦修正草稿。
5. Enter 或「接受草稿」寫入目前類別；Shift＋Enter 從目前類別扣除；Esc 或「捨棄草稿」取消。

## 裝置

- 標注預設走獨立 `VzAiStudio.SamWorker` 行程的 GPU（Auto／CUDA）。該行程只載入 ONNX Runtime 與 `sam-cuda` 的 CUDA 12.8 DLL，不載入 LibTorch，因此不會和主程式的 CUDA 12.6 搶同一份 `cudart64_12.dll`。
- worker 啟動失敗、沒有 GPU 或沒有 `nvcuda.dll` 時，退回原本的行程內 CPU（FP32），不崩潰。狀態列顯示實際裝置與退回原因；`studio.log` 記錄 worker 啟動、裝置與每次耗時。
- 行程內 SAM 路徑只有在尚未使用 LibTorch CUDA 時才可用 CUDA。若行程已載入或即將使用 LibTorch CUDA 12.6，以繁中狀態退回 CPU，不可混用 12.8。App 啟動時不預載 LibTorch 12.6。
- 主程式關閉或切換專案時會結束 worker，不留下孤兒行程。
- 跟隨「設定 → 硬體選擇」的推理通道：Auto／CUDA／CPU。CPU 與回退路徑一律 FP32。
- NuGet 參考改為 `Microsoft.ML.OnnxRuntime.Gpu` 1.32.0，不可再同時參考 CPU 版 `Microsoft.ML.OnnxRuntime`。
- nuget.org 上的 1.32 GPU 套件是 **CUDA 13.0 + cuDNN 9** 組建。本倉庫改從 Microsoft 官方 feed `onnxruntime-cuda-12` 還原同版本的 **CUDA 12.8 + cuDNN 9** 組建，因為本機 LibTorch 是 cu126。還原需要根目錄 `nuget.config`。
- CUDA 12.8 組建的 Windows 提供者會載入 `cudart64_12.dll`、`cublas64_12.dll`、`cublasLt64_12.dll`、`cufft64_11.dll`、`nvrtc64_120_0.dll` 與整組 cuDNN 9 DLL，以及驅動的 `nvcuda.dll`。官方說明 CUDA 12 套件需要 **CUDA 12.8 或更新的 12.x**；CUDA 12.4／12.6 缺少其匯入符號，CUDA 執行提供者無法載入。
- 搜尋順序：`%LOCALAPPDATA%\VzAiStudio\runtime\sam-cuda`、程式目錄下的 `sam-cuda`、程式目錄、`CUDA_PATH\bin`、`PATH`、`VZ_LIBTORCH_DIR\lib`（未設定時若存在也會看 `D:\third_party\libtorch\lib`）。
- **不能重用** LibTorch 2.9.1+cu126 附帶的 CUDA 12.6 DLL。版本讀到低於 12.8 時會拒絕啟用 CUDA，狀態列與 `studio.log` 寫明原因，並改走 CPU。
- 同一個行程只能載入一份 `cudart64_12.dll`／`cublas64_12.dll`。SAM 的 CUDA 12.8 放在獨立子資料夾 `sam-cuda`，以完整路徑預載，並用 `AddDllDirectory` 把該資料夾與 `VZ_LIBTORCH_DIR\lib` 分開加入搜尋。不改系統 PATH，也不把 CUDA 12.8 DLL 複製進 LibTorch 的 `lib`。CUDA 12.x 執行期可向後相容，LibTorch cu126 在 SAM 已載入 12.8 之後仍使用自己的 `torch_cuda.dll`／`c10_cuda.dll`。
- NVIDIA Windows redist 的 `cudart64_12.dll` 版本資源是 `6,14,11,12080`。前兩段 6.14 是舊檔案版本慣例，最後一段 12080 才是 CUDA 12.8.0。LibTorch cu126 的 cudart 是 `12060`。cuDNN 的 `9.8.0.87`／`9.10.2.21` 仍走一般 major.minor。
- 同一個行程也只能有一套 cuDNN 9。LibTorch cu126 自帶 **cuDNN 9.10.2**。若行程已載入這套 cuDNN，SAM 的 ORT CUDA 提供者必須重用它，不可再載 `sam-cuda` 裡另一個 minor 的 `cudnn_engines_precompiled64_9.dll`（否則會以 `0x8007007F` 失敗並退回 CPU）。`-InstallSamGpuRuntime` 因此改下載 cuDNN **9.10.2**，與 LibTorch 對齊。不改 PATH，也不安裝完整 CUDA Toolkit。
- 若之後改放 CUDA 12.8 或更新的 12.x 執行期（獨立安裝 Toolkit，或改用 cu128 且實際 DLL 版本 ≥ 12.8 的 LibTorch），且 cuDNN 仍是 9.x，就可以重用那些 DLL，不必再裝第二套。
- 沒有 `nvcuda.dll`、沒有 CUDA／cuDNN DLL、或 CUDA 工作階段建立失敗時，自動回退 CPU。`onnxruntime.dll` 本身不依賴 CUDA DLL，純 CPU 電腦不得因此崩潰。
- encoder 在條件足夠時走 CUDA；decoder 維持 CPU FP32。

Linux 建置請用：

```
dotnet build -p:EnableWindowsTargeting=true
```

不要把 `EnableWindowsTargeting` 寫進 `.csproj`，目標框架維持 `net10.0-windows`。
