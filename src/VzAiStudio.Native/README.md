# VzAiStudio.Native

[繁體中文](#繁體中文) | [English](#english)

---

## 繁體中文

第 7／8／9／10／13 階段唯一原生 DLL：`VzAiStudio.Native.dll`（Linux 建置產物為 `VzAiStudio.Native.so`）。`vz_get_api_version()` 在第 13 階段為 `5`，第 7、8、9、10 階段所有 API 完全相容。

對外只暴露 C ABI（`include/vz_native_api.h`）：

- `vz_get_api_version`
- `vz_get_last_error`
- `vz_free_string`
- `vz_probe_device`
- `vz_train_segmentation`
- `vz_infer_segmentation`
- `vz_run_self_test`
- `vz_train_detection`／`vz_infer_detection`／`vz_run_detection_self_test`／`vz_run_detr_self_test`
- 檢測組態 `"architecture":"RtDetrR18"` 或 `"DFineN"` 會走 `src/vz_detr_torch.cpp`（TorchScript 推論與微調），詳見 `docs/DETR_DETECTION.md`
- `vz_train_classification`／`vz_infer_classification`／`vz_run_classification_self_test`
- `vz_geom_match_find`（傳統邊緣金字塔幾何匹配，**無 LibTorch 也能跑**）
- `vz_train_location`／`vz_infer_location`／`vz_run_location_self_test`
- `vz_train_ocr`／`vz_infer_ocr`／`vz_run_ocr_self_test`
- `vz_train_unsuper_seg`／`vz_infer_unsuper_seg`／`vz_run_unsuper_seg_self_test`
- 非監督訓練組態 `"architecture":"patchcore"` 會走 `src/vz_patchcore_torch.cpp`，詳見 `docs/PATCHCORE.md`
- 非監督訓練組態 `"architecture":"efficientad"` 會走 `src/vz_efficientad_torch.cpp`，詳見 `docs/EFFICIENTAD.md`
- 檢測 `"architecture":"Yolo11n"`／`"Yolo11s"` 與分割 `"Yolo11nSeg"`／`"Yolo11sSeg"` 走 `src/vz_yolo_torch.cpp`，詳見 `docs/YOLO11.md`
- `vz_train_unsuper_cls`／`vz_infer_unsuper_cls`／`vz_run_unsuper_cls_self_test`
- `vz_train_vlm_adapter`／`vz_infer_vlm_adapter`／`vz_run_vlm_adapter_self_test`（本機輕量視覺提示微調模型，**不是**大型 Qwen／VLM 權重）

### 建置原則

- Windows 上 MSVC 可能經由 `windows.h` 帶入 `near`／`far`／`min`／`max`／`ERROR`／`small` 巨集。區域變數不要用這些名稱；本專案已定義 `NOMINMAX`，`min`／`max` 請繼續用 `std::min`／`std::max`。
- 純 C++17，**不要編譯任何 `.cu` 檔**。本機 `nvcc` 可能是 11.2，LibTorch 可能是 `cu126`；只要連結預先建好的 `torch_cuda` 即可使用 RTX 2080 Ti。
- 以 `VZ_LIBTORCH_DIR` 或 `CMAKE_PREFIX_PATH` 尋找 LibTorch。Windows 若 `find_package(Torch)` 因找不到 CUDA 12.6 Toolkit 失敗，會改為直接匯入：
  - `include/`
  - `include/torch/csrc/api/include/`
  - `lib/torch.lib`、`torch_cpu.lib`、`torch_cuda.lib`、`c10.lib`、`c10_cuda.lib`
- 找不到 LibTorch 時仍可建置 stub，`vz_probe_device` 會誠實回報 `hasLibTorch=false`，訓練／推理會失敗，不會產生假曲線。
- **無顯卡／CPU 是一等公民**：訓練與推理都必須能在 CPU 以 `float32` 完成。裝置可選 `auto`／`cuda`／`cpu`。`auto` 在沒有可用 CUDA 時會顯示「未偵測到可用 CUDA 顯卡，自動改用 CPU 執行」。`cuda` 在無顯卡時誠實失敗。CPU 會停用 FP16。推論的 intra-op 執行緒改在該條執行緒呼叫 `omp_set_num_threads`，自動模式為 `max(1, 實體核心÷CPU 模型數)`；不再呼叫會改寫行程共用狀態的 `at::set_num_threads`。舊的「多模型時 intra=1」已取消。
- CMake 會偵測 `libtorch/lib` 是否有 `torch_cuda.lib`／`c10_cuda.lib`（或 Linux 對應 `.so`），定義 `VZ_LIBTORCH_HAS_CUDA`。CPU-only 套件（例如 `libtorch-win-shared-with-deps-2.9.1+cpu.zip`）不必改 CMake 就能編成同一顆 `VzAiStudio.Native.dll`。
- CUDA 版在 MSVC 會 delay-load `torch_cuda.dll`／`c10_cuda.dll`。無 NVIDIA 驅動的電腦仍建議直接部署 CPU-only LibTorch。C# 會區分找不到 `nvcuda.dll` 與原生 DLL 載入失敗。
- 權重存成 `model.vzseg.pt`（CPU 張量）。載入時以 `map_location` 對應目標 `torch::Device`，GPU 訓練後可拿到純 CPU 機器推理。第 8 階段檢測／分類分別使用 `model.vzdet.pt`／`model.vzcls.pt`，續訓另存 `optim.vzdet.pt`／`optim.vzcls.pt`。第 9 階段定位／OCR 使用 `model.vzloc.pt`／`model.vzocr.pt`，續訓另存 `optim.vzloc.pt`／`optim.vzocr.pt` 與 `resume-meta.json`。第 10 階段非監督分割／分類使用 `model.vzuseg.pt`／`model.vzucls.pt`，續訓另存 `optim.vzuseg.pt`／`optim.vzucls.pt`。第 13 階段本機 VLM 微調使用 `model.vzvlm.pt`，續訓另存 `optim.vzvlm.pt` 與 `resume-meta.json`，繼承上次模型走 `inheritWeightsPath`。保存時只呼叫 `model->to(torch::kCPU)`，浮點轉換只走 `convert_floating_dtype`，避免把 `BatchNorm2d::num_batches_tracked` 轉壞。
- 幾何匹配實作在 `src/vz_geom_match.cpp`，Linux stub 與 Windows 都會編進去，不依賴 LibTorch。
- **不要**把 LibTorch 檔案或任何 `.dll` 放進 git。

### Linux（無 LibTorch）

```bash
cmake -S src/VzAiStudio.Native -B /tmp/vz-native-build -DVZ_WITH_LIBTORCH=OFF
cmake --build /tmp/vz-native-build
```

### Windows（DESKTOP-VBD690S，LibTorch 在專案外）

```bat
cmake -S src/VzAiStudio.Native -B build/native -G "Visual Studio 18 2026" -A x64 -DVZ_LIBTORCH_DIR=D:/third_party/libtorch
cmake --build build/native --config Release
```

若產生器名稱不同，改用本機 Visual Studio 18 對應的 CMake 產生器。執行時請把 `D:\third_party\libtorch\lib` 加入 PATH，或設定環境變數 `VZ_LIBTORCH_DIR=D:\third_party\libtorch`。

本機 `DESKTOP-VBD690S` 已解壓官方 `libtorch-win-shared-with-deps-2.9.1+cu126.zip` 到 `D:\third_party\libtorch`。無顯卡電腦請改放 CPU-only 套件到同一路徑或另設 `VZ_LIBTORCH_DIR`。

自我測試可指定裝置：

```text
vz_run_self_test("{\"workDir\":\"D:/tmp/vz-self\",\"device\":\"cpu\"}")
vz_run_self_test("{\"workDir\":\"D:/tmp/vz-self\",\"device\":\"cuda\"}")
vz_run_self_test("{\"workDir\":\"D:/tmp/vz-self\",\"device\":\"auto\"}")
vz_run_detection_self_test("{\"workDir\":\"D:/tmp/vz-det\",\"device\":\"cpu\"}")
vz_run_classification_self_test("{\"workDir\":\"D:/tmp/vz-cls\",\"device\":\"cuda\"}")
vz_run_location_self_test("{\"workDir\":\"D:/tmp/vz-loc\",\"device\":\"cpu\"}")
vz_run_ocr_self_test("{\"workDir\":\"D:/tmp/vz-ocr\",\"device\":\"cuda\"}")
vz_run_unsuper_seg_self_test("{\"workDir\":\"D:/tmp/vz-useg\",\"device\":\"cpu\"}")
vz_run_unsuper_cls_self_test("{\"workDir\":\"D:/tmp/vz-ucls\",\"device\":\"cuda\"}")
vz_run_vlm_adapter_self_test("{\"workDir\":\"D:/tmp/vz-vlm\",\"device\":\"cpu\"}")
vz_run_vlm_adapter_self_test("{\"workDir\":\"D:/tmp/vz-vlm\",\"device\":\"cuda\"}")
```

請勿在此目錄放入其他商用軟體的執行檔、DLL 或模型。

---

## English

This is the only native DLL for Phases 7 / 8 / 9 / 10 / 13: `VzAiStudio.Native.dll` (the Linux build artifact is `VzAiStudio.Native.so`). `vz_get_api_version()` is `5` in Phase 13, and every API from Phases 7, 8, 9, and 10 remains fully compatible.

The public surface is a C ABI only (`include/vz_native_api.h`):

- `vz_get_api_version`
- `vz_get_last_error`
- `vz_free_string`
- `vz_probe_device`
- `vz_train_segmentation`
- `vz_infer_segmentation`
- `vz_run_self_test`
- `vz_train_detection` / `vz_infer_detection` / `vz_run_detection_self_test`
- `vz_train_classification` / `vz_infer_classification` / `vz_run_classification_self_test`
- `vz_geom_match_find` (traditional edge-pyramid geometric matching; **runs without LibTorch**)
- `vz_train_location` / `vz_infer_location` / `vz_run_location_self_test`
- `vz_train_ocr` / `vz_infer_ocr` / `vz_run_ocr_self_test`
- `vz_train_unsuper_seg` / `vz_infer_unsuper_seg` / `vz_run_unsuper_seg_self_test`
- `vz_train_unsuper_cls` / `vz_infer_unsuper_cls` / `vz_run_unsuper_cls_self_test`
- `vz_train_vlm_adapter` / `vz_infer_vlm_adapter` / `vz_run_vlm_adapter_self_test` (a local lightweight visual-prompt fine-tune model, **not** large Qwen / VLM weights)

### Build rules

- Pure C++17. **Do not compile any `.cu` files.** Local `nvcc` may be 11.2 and LibTorch may be `cu126`; linking the prebuilt `torch_cuda` is enough to use an RTX 2080 Ti.
- Locate LibTorch with `VZ_LIBTORCH_DIR` or `CMAKE_PREFIX_PATH`. On Windows, if `find_package(Torch)` fails because the CUDA 12.6 Toolkit is missing, the build imports these paths directly:
  - `include/`
  - `include/torch/csrc/api/include/`
  - `lib/torch.lib`, `torch_cpu.lib`, `torch_cuda.lib`, `c10.lib`, `c10_cuda.lib`
- If LibTorch is missing, a stub can still be built. `vz_probe_device` honestly reports `hasLibTorch=false`, training and inference fail, and no fake curves are produced.
- **CPU / no-GPU is first-class:** training and inference must be able to finish on the CPU in `float32`. The device can be `auto` / `cuda` / `cpu`. `auto` shows “未偵測到可用 CUDA 顯卡，自動改用 CPU 執行” when CUDA is unavailable. `cuda` fails honestly when no GPU is present. CPU disables FP16, and `cpuThreads` can set `at::set_num_threads`.
- CMake detects whether `libtorch/lib` contains `torch_cuda.lib` / `c10_cuda.lib` (or the matching Linux `.so` files) and defines `VZ_LIBTORCH_HAS_CUDA`. A CPU-only package such as `libtorch-win-shared-with-deps-2.9.1+cpu.zip` builds the same `VzAiStudio.Native.dll` without CMake changes.
- CUDA builds delay-load `torch_cuda.dll` / `c10_cuda.dll` under MSVC. Machines without an NVIDIA driver should still deploy CPU-only LibTorch. C# distinguishes a missing `nvcuda.dll` from a native DLL load failure.
- Weights are stored as `model.vzseg.pt` (CPU tensors). Loading maps them to the target `torch::Device` with `map_location`, so a GPU-trained model can run inference on a CPU-only machine. Phase 8 detection / classification use `model.vzdet.pt` / `model.vzcls.pt`, with resume files `optim.vzdet.pt` / `optim.vzcls.pt`. Phase 9 location / OCR use `model.vzloc.pt` / `model.vzocr.pt`, with resume files `optim.vzloc.pt` / `optim.vzocr.pt` and `resume-meta.json`. Phase 10 unsupervised segmentation / classification use `model.vzuseg.pt` / `model.vzucls.pt`, with resume files `optim.vzuseg.pt` / `optim.vzucls.pt`. Phase 13 local VLM fine-tuning uses `model.vzvlm.pt`, with resume files `optim.vzvlm.pt` and `resume-meta.json`; inheriting the previous model uses `inheritWeightsPath`. Saving calls only `model->to(torch::kCPU)`, and floating-point conversion goes only through `convert_floating_dtype`, so `BatchNorm2d::num_batches_tracked` is not corrupted.
- Geometric matching lives in `src/vz_geom_match.cpp`. Both the Linux stub and the Windows build include it, and it does not depend on LibTorch.
- **Do not** put LibTorch files or any `.dll` into git.

### Linux (without LibTorch)

```bash
cmake -S src/VzAiStudio.Native -B /tmp/vz-native-build -DVZ_WITH_LIBTORCH=OFF
cmake --build /tmp/vz-native-build
```

### Windows (DESKTOP-VBD690S, LibTorch outside the project)

```bat
cmake -S src/VzAiStudio.Native -B build/native -G "Visual Studio 18 2026" -A x64 -DVZ_LIBTORCH_DIR=D:/third_party/libtorch
cmake --build build/native --config Release
```

If the generator name differs, use the CMake generator that matches the local Visual Studio 18 install. At runtime, add `D:\third_party\libtorch\lib` to PATH, or set `VZ_LIBTORCH_DIR=D:\third_party\libtorch`.

`DESKTOP-VBD690S` has already extracted the official `libtorch-win-shared-with-deps-2.9.1+cu126.zip` to `D:\third_party\libtorch`. On a machine without a GPU, place the CPU-only package at the same path or set `VZ_LIBTORCH_DIR` separately.

Self-tests can target a device:

```text
vz_run_self_test("{\"workDir\":\"D:/tmp/vz-self\",\"device\":\"cpu\"}")
vz_run_self_test("{\"workDir\":\"D:/tmp/vz-self\",\"device\":\"cuda\"}")
vz_run_self_test("{\"workDir\":\"D:/tmp/vz-self\",\"device\":\"auto\"}")
vz_run_detection_self_test("{\"workDir\":\"D:/tmp/vz-det\",\"device\":\"cpu\"}")
vz_run_classification_self_test("{\"workDir\":\"D:/tmp/vz-cls\",\"device\":\"cuda\"}")
vz_run_location_self_test("{\"workDir\":\"D:/tmp/vz-loc\",\"device\":\"cpu\"}")
vz_run_ocr_self_test("{\"workDir\":\"D:/tmp/vz-ocr\",\"device\":\"cuda\"}")
vz_run_unsuper_seg_self_test("{\"workDir\":\"D:/tmp/vz-useg\",\"device\":\"cpu\"}")
vz_run_unsuper_cls_self_test("{\"workDir\":\"D:/tmp/vz-ucls\",\"device\":\"cuda\"}")
vz_run_vlm_adapter_self_test("{\"workDir\":\"D:/tmp/vz-vlm\",\"device\":\"cpu\"}")
vz_run_vlm_adapter_self_test("{\"workDir\":\"D:/tmp/vz-vlm\",\"device\":\"cuda\"}")
```

Do not place executables, DLLs, or models from other commercial software in this directory.
