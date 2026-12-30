# 無顯卡／CPU-only 執行說明 / CPU-only execution guide

[繁體中文](#繁體中文) | [English](#english)

---

## 繁體中文

VzAiStudio 把 **CPU 當成一等公民**。任何機器即使沒有 NVIDIA 顯卡、也沒有 `nvcuda.dll`，都必須能啟動、訓練與推理。

### 裝置模式

- `Auto`：有可用 CUDA 就用 GPU；否則自動改用 CPU，並顯示「未偵測到可用 CUDA 顯卡，自動改用 CPU 執行」。
- `CUDA`：沒有可用顯卡時誠實回報錯誤，不會假裝成功。
- `CPU`：強制 float32，並停用 FP16。

YOLO11 偵測與實例分割同樣可在 CPU 以 FP32 訓練與推論。權重須由使用者自行放到 `%LOCALAPPDATA%\VzAiStudio\models\yolo\`，見 [`YOLO11.md`](YOLO11.md)。

SAM 互動標註使用 ONNX Runtime GPU 套件，但仍以 CPU 執行提供者（FP32）為完整可用路徑。Auto／CUDA 只有在偵測到 `nvcuda.dll`、且找得到 CUDA 12.8 以上與 cuDNN 9 的執行期 DLL 時，才讓 encoder 走 CUDA；失敗會回退 CPU。沒有 `nvcuda.dll` 不得崩潰。LibTorch cu126 附帶的 CUDA 12.6 DLL 不能直接給 SAM 使用。SAM 的 CUDA 12.8 DLL 放在 `%LOCALAPPDATA%\VzAiStudio\runtime\sam-cuda` 或程式目錄的 `sam-cuda`，以完整路徑預載並用 `AddDllDirectory` 與 LibTorch 的 `lib` 隔開，不改系統 PATH。同一個行程只能有一套 cuDNN 9：若 LibTorch 已載入 9.10.2，SAM 會重用那一套，不會再載另一個 minor。權重須由使用者自行放到 `%LOCALAPPDATA%\VzAiStudio\models\sam\`，見 [`SAM_ANNOTATION.md`](SAM_ANNOTATION.md)。

「設定 → 硬體選擇」可分別設定訓練與推理的裝置模式、最大 GPU 數量、多卡優先權與 CPU 執行緒數。  
**最大 GPU 數量設為 0 時，一律強制走 CPU（FP32，停用 FP16）。**

### 多模型 CPU 執行緒分配

同一行程同時開啟多個 CPU 模型時，不再使用舊的「多模型 CPU 時 intra=1」硬性規定。改為：

1. 啟動時偵測**實體核心數**（Windows 以 `GetLogicalProcessorInformationEx` 計算 `RelationProcessorCore`，不含超執行緒），寫入 `studio.log`。
2. 若機器已設定 `OMP_NUM_THREADS` 或 `MKL_NUM_THREADS`，依機器設定，不自動分配。
3. 否則在載入 LibTorch／OpenMP 前，先把預設執行緒設成實體核心的一半。
4. 每次 CPU 推論前，在**該條推論執行緒**上把 intra-op 設成 `max(1, 實體核心 ÷ 目前開著的 CPU 模型數)`。GPU 模型不計入。inter-op 固定為 1。
5. 不加跨模型全域鎖，不手動設定 `ProcessorAffinity`。

偏好設定與 `.vzmodel` 的 `runtime_config.json` 提供「CPU 執行緒：自動（核心÷模型數）／固定 N」，預設為自動。

SDK `VzModelSession.Open` 的 `cpuIntraThreads` 預設是 `0`，同樣表示自動，不是 1。工作站推理在模組與硬體都未指定執行緒時，也走自動分配。`FlowCli bench` 未指定 `--threads` 時必須與 SDK 一致，使用 auto；`--threads N` 才固定 N。`bench.json` 的 `cpuIntraOp` 記錄實際套用的 intra-op 執行緒數，`cpuThreadMode` 記錄 `auto` 或 `fixed`。

LibTorch 2.9.1 的 `at::set_num_threads` 會寫入行程共用設定，新執行緒之後會吃到最後一次的值。因此推論路徑改在該執行緒呼叫 `omp_set_num_threads`，讓兩條推論執行緒各自保有自己的數字。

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

YOLO11 detection and instance segmentation can also train and infer on the CPU in FP32. Place weights yourself under `%LOCALAPPDATA%\VzAiStudio\models\yolo\`; see [`YOLO11.md`](YOLO11.md).

SAM smart labeling uses the ONNX Runtime GPU package, but the CPU execution provider (FP32) remains a fully usable path. Auto / CUDA send the encoder to CUDA only when `nvcuda.dll` is present and CUDA 12.8+ plus cuDNN 9 runtime DLLs can be found; failures fall back to CPU. Missing `nvcuda.dll` must not crash the process. CUDA 12.6 DLLs bundled with LibTorch cu126 cannot be used directly by SAM. SAM CUDA 12.8 DLLs live in `%LOCALAPPDATA%\VzAiStudio\runtime\sam-cuda` or a `sam-cuda` folder next to the program, are preloaded by full path, and are isolated from LibTorch `lib` with `AddDllDirectory` without changing the system PATH. One process can have only one cuDNN 9 set: if LibTorch already loaded 9.10.2, SAM reuses that set and does not load another minor version. Place weights yourself under `%LOCALAPPDATA%\VzAiStudio\models\sam\`; see [`SAM_ANNOTATION.md`](SAM_ANNOTATION.md).

**Settings → Hardware** can set the device mode, maximum GPU count, multi-GPU priority, and CPU thread count separately for training and inference.  
**When the maximum GPU count is 0, execution is always forced onto the CPU (FP32, FP16 disabled).**

### Multi-model CPU thread allocation

When one process opens several CPU models at once, the old hard rule of “intra=1 for multi-model CPU” is no longer used. Instead:

1. At startup, detect the **physical core count** (on Windows, `GetLogicalProcessorInformationEx` with `RelationProcessorCore`, excluding hyper-threads) and write it to `studio.log`.
2. If the machine already sets `OMP_NUM_THREADS` or `MKL_NUM_THREADS`, follow that setting and do not auto-allocate.
3. Otherwise, before loading LibTorch / OpenMP, set the default thread count to half the physical cores.
4. Before each CPU inference, set intra-op on **that inference thread** to `max(1, physical cores ÷ currently open CPU models)`. GPU models are not counted. inter-op stays 1.
5. Do not add a cross-model global lock, and do not set `ProcessorAffinity` by hand.

Preferences and `.vzmodel` `runtime_config.json` offer “CPU threads: auto (cores ÷ models) / fixed N”, defaulting to auto.

SDK `VzModelSession.Open` defaults `cpuIntraThreads` to `0`, which also means auto, not 1. Workstation inference also uses auto allocation when neither the module nor hardware settings specify a thread count. `FlowCli bench` without `--threads` must match the SDK and use auto; `--threads N` pins N. `bench.json` records the applied intra-op thread count in `cpuIntraOp` and `auto` or `fixed` in `cpuThreadMode`.

LibTorch 2.9.1 `at::set_num_threads` writes process-wide state, so later threads pick up the last value. The inference path therefore calls `omp_set_num_threads` on that thread so two inference threads keep their own numbers.

### Build

1. On a machine without a GPU, install **CPU-only LibTorch**.
2. Run `scripts/build-native-cpu.ps1`.
3. The build produces a single `VzAiStudio.Native.dll`. Do not add another native DLL, enable the CUDA language, or compile `.cu` files.

If you use a CUDA LibTorch build, MSVC delay-loads `torch_cuda.dll` / `c10_cuda.dll`. That delay-load is expected, not an error. The program checks that `nvcuda.dll` exists before loading CUDA-dependent DLLs, so a machine without the NVIDIA driver should not crash during DLL initialization. For GPU-less deployment, CPU-only LibTorch is still recommended.

### Paths

Windows Traditional Chinese paths must go through `utf8_to_path` / `path_to_utf8`, and weight I/O must use the `std::ostream` / `std::istream` overloads.
