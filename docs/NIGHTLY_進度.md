# stage5-nightly 交接筆記

寫於 2026-12-29 凌晨（Windows 雲端機，無 GPU）。分支 `stage5-nightly` 以一般 push 推上 `origin/stage5-nightly`。沒有開 PR，沒有 force push，沒有動 `main`。

## 本輪 2080 Ti 修正（第 1、2、3、4、6 項）

第 5 項（工作站／SDK compare、stride、JSON inf）改由 `stage5-compare-fix` 處理。本分支沒有留下讀圖、前處理、compare、export-flow 的修改。

本輪一般 push 的 commit：

| 項 | commit | 摘要 |
|---|---|---|
| 1 | `c9ac281` | SAM CUDA 版本把 NVIDIA `6,14,11,12080` packed 還原成 12.8 |
| 2 | `2e10638` | LibTorch 與 SAM 同行程重用 cuDNN 9；安裝改 9.10.2 |
| 3 | `39f04ae` | YOLO11 CUDA BN 檢查：凍結證明、mixed batch、CUDA 容許差 5e-3 |
| 4 | `682a1b1` | RT-DETR 把參數、buffer 與動態 `pos_embed` 搬到模型裝置 |
| 6 | `d2dca8e` | 少數類加權短訓練改單執行緒，並以 IoU／Recall 判定 |

本輪依指示只跑相關子集，沒有重跑完整測試：

- `TryParseVersion`：通過 14
- `SamProviderSelectorTests`：通過 29
- `Yolo11DetectionTests`：通過 4（CPU BN）
- `vz_detr_self_test` CPU：結束碼 0
- `DetrDetectionTests`：通過 8
- `SegmentationClassWeightTests`：兩專案各通過 8

原生 Release（CPU LibTorch）建置 0 錯誤。GPU 行為只能在 2080 Ti 複驗，步驟見下方「2080 Ti 複驗」。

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
| 9 | `stage5-sdkfix` | `10b4a23` | `c7e6dd0` |

合併之後另有這些修正 commit：

- `c9cc978`：PatchCore 變數 `far` 改名 `farDist`；`SetCpuThreads` 立刻套用到目前執行緒；CpuShare.Probe 同時支援 `net472` 與 `net10.0`。
- `d610ae5`：SAM 的 CUDA 12.8／cuDNN 9 DLL 改放到獨立 `sam-cuda` 子資料夾，避免與 LibTorch cu126 搶同一行程的 CUDA 執行期。
- `84ddc82`：`vz_detr_self_test` 把 Windows 路徑寫進 JSON 前先跳脫反斜線；`docs/DETR_DETECTION.md` 補上 `vz_run_detr_self_test`。
- `3ae989f`：把 RTX 2080 Ti 驗收腳本加入 `tools/acceptance/`，預設分支改為 `stage5-nightly`。
- `166f201`：背景載入的 BMP 先複製成獨立凍結點陣圖，綜合判定不再因執行緒擁有權失敗。
- `ceb371e`：內嵌分割訓練分頁在缺少 YOLO11 權重時顯示繁中提示。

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

### stage5-sdkfix（`c7e6dd0`）

在 detr 之後合併。`far` 巨集兩邊都已改成同一個名稱 `farDist`。

- `docs/SECONDARY_DEVELOPMENT.md`：同時保留 cpushare 的 `cpuThreadMode`／`cpuThreads`，以及 sdkfix 的 `labelDecisionMode` 與 `keepRawNativeJson`。
- `VzModuleModelExporter.cs`：同時保留 Detection 與 Flow 的 using。
- `vz_patchcore_torch.cpp`：保留 `farDist`，並加上 sdkfix 的註解。
- `VzFlowEngine.cs`：同時保留階段耗時欄位與依階段名稱保存的 `RawByStage`。
- `VzModelSession.cs`：`Open` 預設仍是 cpushare 的自動執行緒 0；`Run` 同時套用 CPU 執行緒分配，並依 `keepRawNativeJson` 決定是否清空 `RawNativeJson`。

## 建置結果

- 原生 DLL：Release、CPU LibTorch，不編譯 `.cu`。`build\native-cpu\Release\VzAiStudio.Native.dll` 約 1.75 MB，依賴 `torch_cpu.dll` 與 `c10.dll`。sdkfix 合併後已重編。
- 第一次原生建置失敗，原因是 `vz_patchcore_torch.cpp` 的變數名 `far` 被 Windows `far` 巨集吃掉。已改名 `farDist`。
- C# 方案 Debug 與 Release 在 sdkfix 合併、BMP 修正與 YOLO 內嵌提示之後都建過，0 錯誤。目標框架維持 `net10.0-windows`。
- 測試輸出目錄不要放 `torch_cpu.dll`／`c10.dll` 副本。若同時把 LibTorch 放進 PATH，行程會因「Key already registered with the same priority: C10」崩潰。只靠 `VZ_LIBTORCH_DIR` 與 PATH 載入。

## 測試結果

sdkfix 合併後、YOLO 內嵌提示修正前：

- `VzAiStudio.Tests` Release：失敗 0、通過 875、略過 0、合計 875，耗時約 1 小時 2 分。
- 子集（SdkFix、CPU 執行緒、DETR 文件、SAM）：通過 26、失敗 0。
- `VzAiStudio.CpuShare.Tests`：通過 8
- `VzAiStudio.ClassWeight.Tests`：通過 8
- `VzAiStudio.YoloTests`：通過 4
- `VzAiStudio.CoreHostTests`：通過 7
- `VzAiStudio.HeadlessTests`：通過 9
- `IncrementalReplay_StratifiedDeterministic_AndPreventsForgettingOnCpu` 連續 3 次都通過。
- CpuShare.Probe net472：`physical=4`、`locked=0`、`models=1`、`applied=4`、`omp=2`、結束碼 0。
- `VzAiStudio.SdkFixVerify` net472：`SDKFIX_VERIFY_OK`，結束碼 0。CPU 訓練 6 epoch，`lastLoss=0.886868`。

YOLO 內嵌提示修正並重編 Release 之後：

- `VzAiStudio.Tests` Release：失敗 0、通過 880、略過 0、合計 880，耗時 55 分 42 秒。
- 其中包含新增的 `EmbeddedTrainingTab_ShowsYoloMissingWeightHint`。重編後再單獨跑該項與 ImageLoader 相關測試，通過 2、失敗 0。

先前唯一失敗過的 `VzNativeBridge_SetAndGetCpuThreads_Works` 已在 `c9cc978` 修好，後續整包測試沒有再失敗。

### DETR 原生自我測試

Windows 上以 CPU、合成資料執行 `vz_detr_self_test.exe`，權重目錄 `C:\cursor\stores\bot\vzaistudio-weights\detr`（SHA256 已核對，權重不進 git）。結束碼 0。四組結果：

| 架構 | 通道 | gradOk | firstLoss | lastLoss | bestIoU | logitDiff | runningMeanUnchanged |
|---|---|---|---|---|---|---|---|
| RtDetrR18 | Color | true | 1207.3 | 379.986 | 0.855222 | 2.38419e-07 | true |
| RtDetrR18 | Gray | true | 1187.54 | 589.509 | 0.774674 | 4.76837e-06 | true |
| DFineN | Color | true | 1767.66 | 1242.01 | 0.92408 | 0.000124931 | true |
| DFineN | Gray | true | 2138.1 | 1218.28 | 0.932645 | 8.84533e-05 | true |

四組都滿足：gradCheck 通過、20 epoch／batch 4 合成資料 loss 下降、bestIoU ≥ 0.3、logitDiff < 1e-3、`running_mean` 不變。

### Windows 巨集檢查

已掃過 `src/VzAiStudio.Native` 全部 `.cpp`／`.h`：

- `near`、`far`：已無識別字。PatchCore 現在是 `farDist`。sdkfix 合併後仍是這個名稱。
- `ERROR`：沒有大寫識別字；程式裡是小寫 `error` 變數與字串。
- `small`：只出現在 EfficientAD 的字串 `"small"`，不是識別字。
- `min`／`max`：程式碼使用 `std::min`／`std::max`，或 LibTorch 的 `.min()`／`.max()`。CMake 對 MSVC 定義 `NOMINMAX`；會 include `windows.h` 的標頭也先定義 `NOMINMAX`。

## WPF 截圖

已啟動 `VzAiStudio.App`，用 UI Automation 操作。截圖在 `C:\opt\cursor\artifacts\`（使用者看到的路徑是 `/opt/cursor/artifacts/`）：

- `wpf_main_flow.png`：主畫面與流程列
- `wpf_gallery_thumbs.png`、`wpf_gallery_thumb_up.png`、`wpf_gallery_thumb_down.png`：圖庫小圖與上下鍵切換
- `wpf_live_log.png`：檢視→即時記錄
- `wpf_class_weights.png`：分割訓練類別權重表
- `wpf_loss_dropdown.png`：損失函數下拉
- `wpf_yolo_detect_no_weights.png`：檢測選 YOLO11n，無權重繁中提示
- `wpf_yolo_seg_no_weights.png`：分割選 YOLO11n-seg，無權重繁中提示
- `wpf_efficientad.png`：非監督 EfficientAD 缺 teacher 權重提示
- `wpf_external_labeling_menu.png`：節點右鍵外部標註匯出／匯入
- `wpf_clear_annotation_done.png`：清空目前影像標注
- `wpf_cpu_fallback.png`：無 GPU 時分割訓練繁中 CPU 回退
- `wpf_sam_cpu_fallback.png`：SAM 無 GPU 時繁中 CPU 回退

內嵌分割訓練分頁原先沒有綁 `YoloHint`，選 YOLO11n-seg 時只停用訓練按鈕。已在 `SegmentationWorkspaceView.xaml` 補上提示，並重拍 `wpf_yolo_seg_no_weights.png`。

背景載入 BMP 後做綜合判定時，曾因點陣圖執行緒擁有權失敗。已在 `166f201` 修正。

## CPU 分割訓練冒煙與 FlowCli compare

用 SDK 內建 `VzSyntheticDemo` 建立「合成示範專案」，寫入合成 OK／NG 圖，把流程改成視圖轉換 → 分割 → 綜合判定，並在 CPU 上訓練 SmallDefect 4 epoch。

- 探測訊息：未偵測到可用 CUDA 顯卡，自動改用 CPU 執行
- loss：1.0503 → 0.9282
- 權重：`model.vzseg.pt`，2,007,313 bytes
- `FlowCli export-flow` 結束碼 0，產出 `flow.vzmodel`（2,010,663 bytes）
- `FlowCli compare --device cpu` 結束碼 0：2 張、不一致 0 張、最大個體矩形差 0 px、最大缺陷矩形差 0 px、最小遮罩 IoU 1

這次只訓 4 epoch，精度還低，OK 圖也被判成 NG。compare 比的是工作站與 SDK 是否一致，兩邊都是 NG，所以比對通過。這不是精度驗收。

工程與輸出在 `C:\tmp\vz-cpu-smoke-run\`，不進 git。

## 驗收腳本

已加入：

- `tools/acceptance/accept_2080ti.ps1`
- `tools/acceptance/README_驗收.md`

預設分支是 `stage5-nightly`。第一次只備份然後停止。步驟 d 改成 FlowCli 自動跑 `ThreadDamage_2Stage_20261229` 與 `RedRust_2Stage_20261229`。支援 `-WeightsDir` 與 `-InstallSamGpuRuntime`。備份邏輯沒改。檔案是 UTF-8 with BOM，且只有一個 BOM。語法檢查與假 repo／假工程乾跑已做過。

## 發佈大小與 SAM GPU 執行期

- samgpu 重建前，App Release 輸出約 343,257,385 bytes。
- 目前 App Release 輸出（遞迴）1,131,444,077 bytes，103 個檔案。
- 主要增量是 `runtimes\win-x64\native\onnxruntime_providers_cuda.dll`（424,721,248 bytes）與 OnnxRuntime GPU 執行期。

`-InstallSamGpuRuntime` 從 NVIDIA 官方 redist 下載，不需登入。清單見 `tools/acceptance/README_驗收.md`：

- CUDA JSON：https://developer.download.nvidia.com/compute/cuda/redist/redistrib_12.8.1.json
- cuDNN JSON：https://developer.download.nvidia.com/compute/cudnn/redist/redistrib_9.10.2.json
- 需要的 DLL：`cudart64_12.dll`、`cublas64_12.dll`、`cublasLt64_12.dll`、`cufft64_11.dll`、`nvrtc64_120_0.dll`、`nvrtc-builtins64_128.dll`、`nvJitLink_120_0.dll`、`cudnn64_9.dll`、`cudnn_ops64_9.dll`、`cudnn_cnn64_9.dll`、`cudnn_adv64_9.dll`、`cudnn_graph64_9.dll`、`cudnn_heuristic64_9.dll`、`cudnn_engines_precompiled64_9.dll`、`cudnn_engines_runtime_compiled64_9.dll`
- DLL 只放到 `%LOCALAPPDATA%\VzAiStudio\runtime\sam-cuda`

這台沒有 GPU，所以沒有實際下載整包 CUDA／cuDNN 做 CUDA 提供者載入。先前已核對 cudart zip 的官方 SHA256。

## 2080 Ti 複驗

雲端這台沒有 GPU。下面在 DESKTOP-VBD690S、RTX 2080 Ti、`D:\third_party\libtorch`（cu126）執行。不要改 PATH，不要裝完整 CUDA Toolkit。第 5 項 compare 由 `stage5-compare-fix` 負責。

先取這次的 `stage5-nightly`，用 CUDA LibTorch 重編原生 DLL，並安裝 SAM 執行期：

```powershell
cd D:\VzAiStudio
git fetch origin stage5-nightly
git checkout stage5-nightly
git pull origin stage5-nightly
$env:VZ_LIBTORCH_DIR = "D:\third_party\libtorch"
$env:PATH = "D:\third_party\libtorch\lib;" + $env:PATH
cmake -S src\VzAiStudio.Native -B D:\third_party\vz-native-build -G "Visual Studio 17 2022" -A x64 -DVZ_LIBTORCH_DIR=D:\third_party\libtorch
cmake --build D:\third_party\vz-native-build --config Release
Copy-Item D:\third_party\vz-native-build\Release\VzAiStudio.Native.dll src\VzAiStudio.App\bin\Release\net10.0-windows\ -Force
dotnet build VzAiStudio.sln -c Release
powershell -ExecutionPolicy Bypass -File .\tools\acceptance\accept_2080ti.ps1 -ContinueAfterReview -WeightsDir D:\VzAiStudio_weights -InstallSamGpuRuntime
```

第一次若尚未做過備份審查，先跑不加 `-ContinueAfterReview` 的腳本。

### 1. SAM CUDA 版本

確認 `%LOCALAPPDATA%\VzAiStudio\runtime\sam-cuda\cudart64_12.dll` 存在。在工作站把推理設成 CUDA 或 Auto，開 SAM。狀態列應顯示 CUDA 12.8，不可把版本讀成 6.14 後改走 CPU。

### 2. LibTorch 與 SAM 交錯 100 次

同一個工作站行程內：先用任一 LibTorch CUDA 模型推論一張圖，再做一次 SAM 智能標注。重複 100 次。每次 SAM encoder 都必須實際走 CUDA，不可在 LibTorch 已載入 cuDNN 9.10.2 之後退回 CPU，也不可出現 `0x8007007F`。

### 3. YOLO11 CUDA BatchNorm

權重需已轉成 TorchScript。在已建置的 Release 輸出目錄執行 YOLO BN 檢查，裝置用 `cuda`。通過條件：`runningMeanDelta` 為 0，`batch1vsBatch2LogitDiff` 與 `mixedBatchLogitDiff` 都小於 JSON 裡的 `logitTolerance`（CUDA 為 0.005）。`running_mean` 被改寫就是 BN 仍在 training，不可當成通過。

可用方案總管或下列方式呼叫已建置的橋接（路徑依本機調整）：

```powershell
$env:VZ_LIBTORCH_DIR = "D:\third_party\libtorch"
$env:PATH = "D:\third_party\libtorch\lib;D:\VzAiStudio\src\VzAiStudio.App\bin\Release\net10.0-windows;" + $env:PATH
dotnet test tests\VzAiStudio.YoloTests\VzAiStudio.YoloTests.csproj -c Release --nologo --filter "FullyQualifiedName~NativeBnEval_AfterTrain_BatchInvariantAndRunningMeanFrozen"
```

上面這條測試目前固定跑 CPU。2080 Ti 上請再對同一原生 API `RunYoloBnEvalTest(workDir, "cuda")` 跑一次，確認 CUDA JSON 通過。

### 4. RT-DETR CUDA `pos_embed`

```powershell
$env:VZ_LIBTORCH_DIR = "D:\third_party\libtorch"
$env:PATH = "D:\third_party\libtorch\lib;D:\third_party\vz-native-build\Release;" + $env:PATH
$env:VZ_DETR_MODELS_DIR = "$env:LOCALAPPDATA\VzAiStudio\models\detr"
New-Item -ItemType Directory -Force -Path D:\VzAiStudio_runs\detr-cuda | Out-Null
D:\third_party\vz-native-build\Release\vz_detr_self_test.exe '{"workDir":"D:\\VzAiStudio_runs\\detr-cuda","modelsDir":"C:\\Users\\vz\\AppData\\Local\\VzAiStudio\\models\\detr","device":"cuda"}'
```

結束碼必須是 0。CUDA 推論不可再出現 `pos_embed` 或其它張量留在 CPU 的裝置不一致。modelsDir 請改成這台實際的 DETR TorchScript 目錄。

### 6. 類別權重測試

```powershell
dotnet test tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj -c Release --nologo --filter "FullyQualifiedName~ShortCpuTrain_WeightedMinorityClass_HasHigherIoUThanUnweighted"
dotnet test tests\VzAiStudio.ClassWeight.Tests\VzAiStudio.ClassWeight.Tests.csproj -c Release --nologo --filter "FullyQualifiedName~ShortCpuTrain_WeightedMinorityClass_HasHigherIoUThanUnweighted"
```

兩條都應通過。

## 還沒做的步驟

1. 第 1～4 項的 GPU 行為，依上方「2080 Ti 複驗」在實機跑完。
2. 本輪沒有重跑完整測試；先前同一份第 1、2、3、4、6 項程式在雲端完整 Debug／Release 測試曾通過，但這次 push 只跑子集。
3. GPU 整條流程耗時（目標 ≤ 50 ms）與 2080 Ti 上的純 CPU 耗時（目標 ≤ 150 ms）。
4. 第 5 項 compare／stride／JSON inf 由 `stage5-compare-fix` 處理。

不要開 PR，不要 force push，不要動 `main`。
