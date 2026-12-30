# 無顯卡／CPU-only 執行說明 / CPU-only execution guide

[繁體中文](#繁體中文) | [English](#english) | [日本語](#日本語)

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

自動分配時，若設定環境變數 `VZ_CPU_SHARE_MODELS` 為正整數，會取它與目前行程 CPU 模型數中較大的值來分配核心（上限 256）。多個獨立行程同時推論時，請在各行程啟動前設定相同的整機 CPU 模型數；未設定時只看目前行程。也可用 `VzCpuShare.SetPeerModels` 設定。

### CPU 多模型壓力測試

- `FlowCli stress`：指定多個 .vzmodel 或工程及各自的影像資料夾，使用 auto、cpushare 或固定執行緒數，在同一行程或獨立行程中持續推論。輸出耗時 CSV 與延遲、記憶體、CPU 統計，並比較同時執行與單獨執行的結果。用 `FlowCli stress --help` 查看參數。
- `scripts/cpu_stress_2080ti.ps1`：依序測試 auto、cpushare 與固定 4 執行緒，每種設定、每種執行方式預設 35 分鐘，結果寫到 `-OutputDir` 並產生繁體中文 `REPORT.md`。

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\cpu_stress_2080ti.ps1 -OutputDir D:uns\cpu-stress
```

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

With automatic allocation, if the environment variable `VZ_CPU_SHARE_MODELS` is set to a positive integer, cores are allocated using the larger of that value and the number of CPU models in the current process (up to 256). When several separate processes run inference concurrently, set the same machine-wide CPU model count before starting each process; if unset, only the current process is counted. It can also be set with `VzCpuShare.SetPeerModels`.

### CPU multi-model stress testing

- `FlowCli stress`: specify multiple .vzmodel files or projects and their image folders, and run continuous inference in one process or in separate processes using auto, cpushare, or a fixed thread count. It outputs a timing CSV and latency, memory, and CPU statistics, and compares concurrent and individual results. Run `FlowCli stress --help` to see the parameters.
- `scripts/cpu_stress_2080ti.ps1`: sequentially tests auto, cpushare, and a fixed 4 threads. Each configuration and process mode runs for 35 minutes by default. Results are written to `-OutputDir`, along with a Traditional Chinese `REPORT.md`.

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\cpu_stress_2080ti.ps1 -OutputDir D:uns\cpu-stress
```

### Build

1. On a machine without a GPU, install **CPU-only LibTorch**.
2. Run `scripts/build-native-cpu.ps1`.
3. The build produces a single `VzAiStudio.Native.dll`. Do not add another native DLL, enable the CUDA language, or compile `.cu` files.

If you use a CUDA LibTorch build, MSVC delay-loads `torch_cuda.dll` / `c10_cuda.dll`. That delay-load is expected, not an error. The program checks that `nvcuda.dll` exists before loading CUDA-dependent DLLs, so a machine without the NVIDIA driver should not crash during DLL initialization. For GPU-less deployment, CPU-only LibTorch is still recommended.

### Paths

Windows Traditional Chinese paths must go through `utf8_to_path` / `path_to_utf8`, and weight I/O must use the `std::ostream` / `std::istream` overloads.

---

## 日本語

### 複数プロセスでの CPU スレッド割り当てと負荷テスト

CPU スレッドを自動で割り当てる場合、既定では現在のプロセスで開いている CPU モデル数を使用します。環境変数 `VZ_CPU_SHARE_MODELS` に正の整数を設定すると、その値と現在のプロセスの CPU モデル数のうち大きい方を使ってコアを分配します（上限 256）。複数の独立したプロセスで同時に推論する場合は、各プロセスの起動前に、コンピューター全体の CPU モデル数を同じ値に設定してください。`VzCpuShare.SetPeerModels` で設定することもできます。

- `FlowCli stress`：複数の .vzmodel またはプロジェクトと、それぞれの画像フォルダーを指定し、auto、cpushare、固定スレッド数のいずれかで、同一プロセスまたは別プロセス内で連続して推論します。処理時間の CSV と、レイテンシ、メモリー、CPU の統計を出力し、同時実行時と単独実行時の結果を比較します。パラメーターは `FlowCli stress --help` で確認できます。
- `scripts/cpu_stress_2080ti.ps1`：auto、cpushare、固定 4 スレッドを順にテストします。既定では各設定と実行方式ごとに 35 分間実行します。結果は `-OutputDir` に書き込まれ、繁体字中国語の `REPORT.md` が生成されます。

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\cpu_stress_2080ti.ps1 -OutputDir D:uns\cpu-stress
```
