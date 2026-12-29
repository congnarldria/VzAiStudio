# stage5-nightly 交接筆記

寫於 2026-12-28 晚間（Windows 雲端機，無 GPU）。分支 `stage5-nightly` 已用一般 push 推上 `origin/stage5-nightly`。沒有開 PR，沒有 force push，沒有動 `main`。

目前遠端 HEAD：`84ddc82`（修正 Windows 上 DETR 自我測試的 JSON 路徑跳脫，並在文件寫明 `vz_run_detr_self_test`）。

這台機器：.NET SDK 10.0.405、MSVC 14.44、CPU LibTorch 2.9.1（`C:\third_party\libtorch-cpu`）。沒有 `nvcuda.dll`。原生建置目錄是 `build\native-cpu`（不進 git）。

## 已合併的分支

起點是 `stage5-integration`（`09a4128`）。全部用 `git merge --no-ff`，順序如下：

| 順序 | 分支 | 合併時的遠端 SHA | 合併 commit |
|---|---|---|---|
| 1 | `stage5-acceptance` | `3978910` | `3f07245` |
| 2 | `stage5-xanylabeling` | `62f17d9` | `bbb10da` |
| 3 | `stage5-efficientad` | `7252e1b` | `f642007` |
| 4 | `stage5-classweight` | `73d6ace` | `d0a593a` |
| 5 | `stage5-yolo` | `20034e8` | `eeaaf64` |
| 6 | `stage5-cpushare` | `ef78742` | `8559a8f` |
| 7 | `stage5-samgpu` | `1bb0879` | `72f8c40` |
| 8 | `stage5-detr` | `17a99e9` | `7268b32` |

合併之後另有三個修正 commit：

- `c9cc978`：PatchCore 變數 `far` 改名 `farDist`；`SetCpuThreads` 立刻套用到目前執行緒；CpuShare.Probe 同時支援 `net472` 與 `net10.0`。
- `d610ae5`：SAM 的 CUDA 12.8／cuDNN 9 DLL 改放到獨立 `sam-cuda` 子資料夾，避免與 LibTorch cu126 搶同一行程的 CUDA 執行期。
- `84ddc82`：`vz_detr_self_test` 把 Windows 路徑寫進 JSON 前先跳脫反斜線；`docs/DETR_DETECTION.md` 補上 `vz_run_detr_self_test`。

## 衝突檔與解法

兩邊功能都保留。

### stage5-acceptance（`3f07245`）

沒有衝突。

### stage5-xanylabeling（`bbb10da`）

- `VzAiStudio.sln`：acceptance 新增 FlowCli 與 HeadlessTests，xanylabeling 新增 CoreHostTests。兩邊專案、組態與 NestedProjects 全部保留。

### stage5-efficientad（`f642007`）

- `README.md`：保留外部標註工具文件連結，並加上 PatchCore 與 EfficientAD 文件連結。

### stage5-classweight（`d0a593a`）

沒有衝突。`VzAiStudio.ClassWeight.Tests` 仍不在方案檔裡，要單獨建置與測試。

### stage5-yolo（`eeaaf64`）

- `THIRD_PARTY_NOTICES`：外部標註工具維持第 13 節，YOLO11 改列第 14 節。
- `src/VzAiStudio.Native/README.md`：EfficientAD 與 YOLO11 的架構說明都保留。

### stage5-cpushare（`8559a8f`）

- `VzAiStudio.sln`：同時保留 YoloTests 與 CpuShare.Tests。方案裡只留一份 `VzAiStudio.FlowCli`（沿用 acceptance 的 GUID）。
- `samples/VzAiStudio.FlowCli/Program.cs`：以 acceptance 為底，保留 `export-flow`、`compare`（不一致結束碼 3）與 `bench`，再把 `--concurrent` 與 `--threads auto|N` 加進 bench。
- `samples/VzAiStudio.FlowCli/VzAiStudio.FlowCli.csproj`：保留 acceptance 的 `net10.0` 專案，才能繼續跑 export-flow 與 compare。
- `src/VzAiStudio.Core/Models/StudioPreferencesDocument.cs`：保留外部標註路徑的 Clamp，並加上 CPU 執行緒模式與執行緒數的 Clamp。
- `src/VzAiStudio.Core/Training/HardwareRuntime.cs`：保留 acceptance 的 `ForceInfer`，並採用 cpushare 的推論自動執行緒（0 表示自動分配）。
- `src/VzAiStudio.Native/include/vz_native_api.h`：保留 `vz_eval_segmentation_loss`，並改用 cpushare 的 CPU 執行緒說明。
- `src/VzAiStudio.Native/src/vz_seg_stub.cpp`：保留 `eval_segmentation_loss` stub，並讓 `set_cpu_threads` 走 `cpu_share_set_mode`。
- `src/VzAiStudio.Native/src/vz_seg_torch.cpp`：同時保留 `vz_yolo_torch.h` 與 `vz_cpu_share.h`。

### stage5-samgpu（`72f8c40`）

- `THIRD_PARTY_NOTICES`：保留外部標註（第 13 節）與 YOLO11（第 14 節），並採用 samgpu 更新後的 ONNX Runtime GPU／CUDA／cuDNN 說明。
- `docs/CPU_ONLY_GUIDE.md`：保留 YOLO11 的 CPU 說明，並改用 samgpu 的 SAM 說明（GPU 套件、CUDA 12.8＋cuDNN 9、不可重用 LibTorch cu126 的 CUDA 12.6）。

### stage5-detr（`7268b32`）

- `README.md`：保留外部標註、PatchCore、EfficientAD 連結，並加上 DETR 說明連結。
- `THIRD_PARTY_NOTICES`：保留 YOLO11、外部標註，並把 RT-DETR／D-FINE 列為第 15 節。
- `DetectionEnums.cs`：YOLO11n／YOLO11s 維持 3／4，RT-DETR-R18／D-FINE-N 改為 5／6。
- `DetectionTrainingViewModel.cs` 與 `DetectionTrainingWindow.xaml`：架構清單同時列出 YOLO 與 DETR，提示與開始訓練條件兩邊都保留。
- `VzModuleModelExporter.cs`：沿用讀取 architecture 字串寫入 backbone 的寫法。
- `DetectionTrainingService.cs`：訓練 JSON 同時寫入 `yoloWeights`、`mosaic` 與 DETR 的 `fineTuneScope`、`learningRate`、`detrWeights`。
- `InferenceSpeedEstimatorService.cs`：YOLO 與 DETR 都用 640×640；weights 優先 DETR，否則 YOLO。
- `NativeSegmentationBridge.cs`：同時保留 YOLO 自我測試與 DETR 自我測試。
- `vz_det_torch.cpp`：同時 include YOLO 與 DETR 標頭；訓練／推論／速度預估先判斷 YOLO 再判斷 DETR。

## 建置結果

- 原生 DLL：Release、CPU LibTorch，不編譯 `.cu`。`build\native-cpu\Release\VzAiStudio.Native.dll` 約 1.75 MB，依賴 `torch_cpu.dll` 與 `c10.dll`。
- 第一次原生建置失敗，原因是 `vz_patchcore_torch.cpp` 第 376、388 行的變數名 `far` 被 Windows `far` 巨集吃掉。MSVC 報 `error C2513`、`C2059`、`C2143`。已改名 `farDist`（與其他分支約定相同）。
- 改名後原生 DLL 與 `vz_detr_self_test.exe` 都建得過。
- C# 方案 Debug 與 Release 在 detr 合併後建置過，0 錯誤。目標框架維持 `net10.0-windows`。
- 測試輸出目錄不要放 `torch_cpu.dll`／`c10.dll` 副本。若同時把 LibTorch 放進 PATH，行程會因「Key already registered with the same priority: C10」崩潰。只靠 `VZ_LIBTORCH_DIR` 與 PATH 載入。

## 測試結果（截至這份筆記）

完整主測試只在 **samgpu／detr 合併之前**、且 CPU 執行緒修正之前跑過一次：

- `VzAiStudio.Tests` Release：失敗 1、通過 852、略過 0、合計 853，耗時約 42 分 58 秒。
- 唯一失敗是 `VzNativeBridge_SetAndGetCpuThreads_Works`，見下一節。
- 同一次執行裡，`IncrementalReplay_StratifiedDeterministic_AndPreventsForgettingOnCpu` 有通過。使用者要求 Windows 上至少重跑 3 次，合併後還沒重跑。

CPU 執行緒修正之後，只重跑了該項測試：通過 1、失敗 0。

samgpu 合併後：

- `SamProviderSelectorTests`：通過 14、失敗 0。涵蓋無 GPU 時 CPU 回退、專用 `sam-cuda` 資料夾優先、準備搜尋路徑不改 PATH。

detr 合併後、文件修正之前：

- `VzAiStudio.CpuShare.Tests`：通過 8
- `VzAiStudio.ClassWeight.Tests`：通過 8
- `VzAiStudio.YoloTests`：通過 4
- `VzAiStudio.CoreHostTests`：通過 7
- `VzAiStudio.HeadlessTests`：通過 9
- 一組子集（含 DETR 文件測試）：失敗 1、通過 26。失敗項是 `DetrDetectionTests.文件記載轉檔指令與_BatchNorm_凍結`，訊息 `Not found: "vz_run_detr_self_test"`。文件已在 `84ddc82` 補上該字串，這項測試還沒重跑。

CpuShare.Probe net472：`physical=4`、`locked=0`、`models=1`、`applied=4`、`omp=2`、結束碼 0。`omp=2` 是載入時把預設執行緒設成實體核心的一半；Probe 仍成功結束。

### DETR 原生自我測試

Windows 上以 CPU、合成資料執行 `vz_detr_self_test.exe`，權重目錄 `C:\cursor\stores\bot\vzaistudio-weights\detr`（SHA256 已核對，權重不進 git）。第一次失敗是因為 `C:\tmp\...` 寫進 JSON 時 `\t` 被當成定位字元；跳脫後重跑成功，結束碼 0。四組結果：

| 架構 | 通道 | gradOk | firstLoss | lastLoss | bestIoU | logitDiff | runningMeanUnchanged |
|---|---|---|---|---|---|---|---|
| RtDetrR18 | Color | true | 1207.3 | 379.986 | 0.855222 | 2.38419e-07 | true |
| RtDetrR18 | Gray | true | 1187.54 | 589.509 | 0.774674 | 4.76837e-06 | true |
| DFineN | Color | true | 1767.66 | 1242.01 | 0.92408 | 0.000124931 | true |
| DFineN | Gray | true | 2138.1 | 1218.28 | 0.932645 | 8.84533e-05 | true |

四組都滿足：gradCheck 通過、20 epoch／batch 4 合成資料 loss 下降、bestIoU ≥ 0.3、logitDiff < 1e-3、`running_mean` 不變。

### Windows 巨集檢查

已掃過 `src/VzAiStudio.Native` 全部 `.cpp`／`.h`：

- `near`、`far`：已無識別字。PatchCore 現在是 `farDist`。
- `ERROR`：沒有大寫識別字；程式裡是小寫 `error` 變數與字串。
- `small`：只出現在 EfficientAD 的字串 `"small"`，不是識別字。
- `min`／`max`：程式碼使用 `std::min`／`std::max`，或 LibTorch 的 `.min()`／`.max()`。CMake 對 MSVC 定義 `NOMINMAX`；會 include `windows.h` 的標頭也先定義 `NOMINMAX`。
- 目前沒有發現其他會讓 MSVC 編不過的 Windows 巨集衝突。

## CPU 執行緒測試失敗的細節與判斷

測試：`VzAiStudio.Tests.VzRuntimeSchedulerTests.VzNativeBridge_SetAndGetCpuThreads_Works`

```
Assert.Equal() Failure: Values differ
Expected: 1
Actual:   2
```

測試先呼叫 `SetCpuThreads(1, 1)`，再讀 `GetCpuThreads()`，期望 intra-op 為 1。實際讀到 2。

判斷：這是真 bug，不是缺 GPU 或缺權重，也沒有放寬測試門檻。

原因：合併 `stage5-cpushare` 之後，`set_cpu_threads` 只呼叫 `cpu_share_set_mode`，沒有立刻把數字套用到目前執行緒。`GetCpuThreads` 讀的是目前執行緒的 OpenMP 執行緒數。這台機器實體核心 4，載入原生庫時預設把執行緒設成一半，也就是 2。所以 Set(1) 之後 Get 仍回 2。

修正（`c9cc978`）：`vz_seg_torch.cpp` 與 stub 的 `set_cpu_threads` 在改模式之後立刻呼叫 `cpu_share_apply_infer_threads()`。修正後單獨重跑該測試已通過。主測試套件在修正後、以及 samgpu／detr 合併後，都還沒整包重跑。

## 還沒做的步驟

1. detr 合併與後續修正之後，重編 C# Debug／Release，並重跑全部測試專案（含 WPF 測試、ClassWeight、CpuShare、Probe net472）。
2. `IncrementalReplay` 在 Windows 上至少再跑 3 次。
3. 重跑 `DetrDetectionTests.文件記載轉檔指令與_BatchNorm_凍結`，確認文件字串已補上。
4. 啟動 `VzAiStudio.App`，用 UI 自動化截圖：主畫面與流程列、圖庫小圖＋↑↓、檢視→即時記錄、分割訓練類別權重表與 loss 下拉、偵測／分割 YOLO11 無權重繁中提示、非監督 EfficientAD、節點右鍵外部標註匯出／匯入、清空標註、無 GPU 時繁中 CPU 回退、SAM 無 GPU 時繁中 CPU 回退。
5. 用內建新建工程＋合成圖片做小型 CPU 分割訓練冒煙，匯出整條流程 `.vzmodel`，再用 FlowCli `compare`。
6. 把 `/cursor/stores/bot/vzaistudio-acceptance/` 的 `accept_2080ti.ps1` 與 `README_驗收.md` 加進 `tools/acceptance/`，並依先前指示修改：預設分支改 `stage5-nightly`；第一次只備份然後停止；步驟 d 改成 FlowCli 自動跑兩個工程；加 `-WeightsDir` 與 `-InstallSamGpuRuntime`。備份邏輯不要動。語法檢查與假 repo／假工程乾跑。UTF-8 with BOM，且只能有一個 BOM。
7. 回報發佈檔大小變化，以及 `-InstallSamGpuRuntime` 的下載網址、大小與需要的 DLL 清單。已知 samgpu 重建前 App Release 輸出約 343,257,385 bytes，之後約 1,130,861,354 bytes；主要增量是 `onnxruntime_providers_cuda.dll`（424,721,248 bytes）與 OnnxRuntime GPU 執行期。
8. 驗證完成後再一般 push `stage5-nightly`。不要開 PR，不要 force push，不要動 `main`。

這台沒有 GPU，下列項目只能在 RTX 2080 Ti 上驗：CUDA 推論、SAM CUDA 提供者、OnnxRuntime CUDA DLL 與 LibTorch cu126 同行程實際載入、GPU 整條流程耗時。
