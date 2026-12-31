# stage5-nightly 交接筆記

寫於 2026-12-29（Windows 雲端機，無 GPU）。分支 `stage5-nightly` 以一般 push 推上 `origin/stage5-nightly`。沒有開 PR，沒有 force push，沒有動 `main`。

## stage5-nightly3：合併 template、docs-autolabel、main

本段寫於 2026-12-29。分支 `stage5-nightly3` 從 `origin/stage5-nightly2` 的 `ef6de34` 開出。依序用 `git merge --no-ff` 併入：

| 順序 | 分支 | 合併時的遠端 SHA | 合併 commit |
|---|---|---|---|
| 1 | `stage5-template` | `dac1431` | `41bc32b` |
| 2 | `stage5-docs-autolabel` | `f0efd00` | `f0a5779` |
| 3 | `main` | `72f401a` | `5d7f826` |

沒有 rebase，沒有 force push，沒有開 PR，沒有動 `main`。合併後 `origin/main` 是本分支祖先，之後可以把 `main` 快轉到 `stage5-nightly3`。目標框架維持 `net10.0-windows`，沒有把 `EnableWindowsTargeting` 寫進 csproj。產品版號維持 `0.1.0.0`。

### 衝突與解法

- 併入 template：`MainWindow.xaml.cs` 的 `CloseEmbeddedWorkspace` 同時保留 nightly2 的 `ReleaseSam` 與 template 的 `_skipFlushOnClose`。流程模板走內嵌工作區；套用、確認、類別衝突仍用對話框。
- 併入 docs-autolabel：`docs/CPU_ONLY_GUIDE.md` 採用「SAM 互動標註」用語，並保留 nightly2 的 CUDA 12.8 與 cuDNN 9.10.2 說明。
- 併入 main：公開文件採 docs-autolabel 的三語結構與 main 的 AGPL／Windows 建置說明；去廠商字樣以 main 與 docs-autolabel 已清過的寫法為準。`README`、`OVERVIEW`、`docs` 以 grep 確認指定廠商字樣為 0 筆。內嵌工作區以 main 的 `2e4ece9` 為準，並保留後續把各模組改成 UserControl 內嵌的寫法。
- `VzAiStudio.SamWorker.csproj` 拿掉自寫的 `0.15.0`，改由 `Directory.Build.props` 提供 `0.1.0.0`。

### 2080 Ti 一次跑完

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\verify_nightly3_2080ti.ps1 -OutputDir .\artifacts\nightly3-2080ti
```

`scripts/verify_nightly2_2080ti.ps1` 仍可用。無 `nvcuda.dll` 時 SAM worker CUDA 段標示略過，行程不得崩潰。

### 雲端無 GPU 已核對的結果

這台沒有 `nvcuda.dll`。原生 CPU Release 重編成功，原生 DLL 版本 `0.1.0.0`。C# 方案與 ClassWeight.Tests Release 都是 0 錯誤。

- `VzAiStudio.Tests`：通過 972
- 隔離測試 `StudioUserDataIsolationTests`：通過 5
- SAM／worker 相關（`SamAnnotationTests`、`SamWorkerProtocolTests`）：通過 26
- 流程模板測試：`VzAiStudio.Tests` 通過 14；Headless 的 `FlowTemplateExportTests` 含在 Headless 結果內
- `VzAiStudio.ClassWeight.Tests`：通過 8
- `VzAiStudio.YoloTests`：通過 4
- `VzAiStudio.HeadlessTests`：通過 21、略過 1（CUDA 比對，原因是 CPU LibTorch）
- `VzAiStudio.CoreHostTests`：通過 7
- `VzAiStudio.CpuShare.Tests`：通過 8
- CpuShare.Probe net472：`physical=4`、`locked=0`、`models=1`、`applied=4`、`omp=2`、結束碼 0
- 無 `nvcuda.dll` 時 FlowCli `--help` 正常結束。SamWorker 無參數時印用法，沒有崩潰。
- `scripts/verify_nightly3_2080ti.ps1 -SkipBuild -SkipFullTests` 與 `scripts/verify_nightly2_2080ti.ps1 -SkipBuild -SkipFullTests`：cuda 通過、tests 通過、samworker 因沒有 nvcuda 略過，結束碼 0。

CUDA 是否修好仍須在 RTX 2080 Ti 用上面的腳本複驗。

## stage5-detrfix：子模組圖寫死 device=cpu、逾時、複驗腳本建置

本段寫於 2026-12-29。分支 `stage5-detrfix` 從 `origin/stage5-nightly2` 的 `ef6de34` 開出。沒有開 PR，沒有 force push，沒有動 `main`。目標框架維持 `net10.0-windows`。不用 Python，不編譯 `.cu`。

2080 Ti 實機錯誤是：

```
pos_embed = torch.to(..., device=torch.device("cpu"))
Expected all tensors to be on the same device, but found at least two devices, cuda:0 and cpu!
```

用 C++ LibTorch 載入 `RtDetrR18.train.torchscript.pt` 後掃描所有子模組方法圖，根模組 `forward` 沒有 Device 常數；真正寫死的是：

- `root.m.encoder.forward`：`prim::Constant[value="cpu"]`，接著 `aten::arange` 與 `aten::to` 產生 `pos_embed`
- `root.m.decoder.forward`：同樣的 cpu 常數
- D-FINE 的 encoder／decoder／integral 也一樣

上一輪 `move_script_module_to_device` 只改根模組方法圖，也沒改 `aten::to` 的 Device 常數，所以搬 named attributes 沒有效果。`map_location` 也搬不動這種圖常數。

這次載入後會遞迴改寫所有子模組圖，把 Device 常數換成輸入張量的 `prim::device`，再掃描；CPU 上若仍有寫死常數就失敗。微調預設 7200 秒逾時，自我測試預設 900 秒。複驗腳本 DETR 段改非同步讀輸出：有 GPU 時上限 150 秒，無 GPU 時上限 900 秒。建置腳本會用 vswhere 找 cmake、自動選本機 Visual Studio 產生器、失敗即停，並核對 DLL 時間戳。

2080 Ti 複驗：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\verify_nightly2_2080ti.ps1 -OutputDir .\artifacts\nightly2-2080ti
```

有 GPU 時 DETR 段必須結束碼 0，不可再出現 `pos_embed`／`cuda:0 and cpu`，也不可卡住超過 150 秒。

### 雲端無 GPU 已核對的結果

這台沒有 `nvcuda.dll`。原生 CPU Release 建置成功，`build\native-cpu\Release\VzAiStudio.Native.dll` 為 1,807,872 bytes。C# 方案與 ClassWeight.Tests Release 都是 0 錯誤、0 警告。

- 圖裝置自我測試：小模組改寫前有寫死 Device 常數，改寫後為 0；載入 4 份官方 TorchScript 後掃描到 12 個常數，改寫後全部清掉。
- `VzAiStudio.Tests`：通過 934、失敗 0。機器若預先設了 `OMP_NUM_THREADS=2`，`VzNativeBridge_SetAndGetCpuThreads_Works` 會讀到 2 而不是 1；清掉該環境變數後通過。
- `VzAiStudio.ClassWeight.Tests`：通過 8
- `VzAiStudio.YoloTests`：通過 4
- `VzAiStudio.HeadlessTests`：通過 20、略過 1（CUDA 比對）
- `VzAiStudio.CoreHostTests`：通過 7
- `VzAiStudio.CpuShare.Tests`：通過 8
- `scripts/verify_cuda_2080ti.ps1 -SkipFullTests`：結束碼 0。無 nvcuda 時探測回報 `cudaAvailable=false`，DETR CPU 自我測試結束碼 0，沒有崩潰。

CUDA 微調是否修好仍須在 RTX 2080 Ti 用上面的腳本複驗。


## stage5-nightly2：合併 cudafix2、testfix2、samworker

本段寫於 2026-12-29。分支 `stage5-nightly2` 從 `stage5-nightly` 的 `427adc6` 開出。依序用 `git merge --no-ff` 併入：

| 順序 | 分支 | 合併時的遠端 SHA | 合併 commit |
|---|---|---|---|
| 1 | `stage5-cudafix2` | `9846967` | `c05b70a` |
| 2 | `cursor/stage5-testfix2-5e53` | `1f320b7` | `c26449d` |
| 3 | `stage5-samworker` | `eda228b` | `3150c14` |

沒有 rebase，沒有 force push，沒有開 PR，沒有動 `main`。目標框架維持 `net10.0-windows`，沒有把 `EnableWindowsTargeting` 寫進 csproj。

### 衝突與解法

- `tests/VzAiStudio.Tests/VzAiStudio.Tests.csproj`、`tests/VzAiStudio.ClassWeight.Tests/VzAiStudio.ClassWeight.Tests.csproj`：cudafix2 已拿掉舊的 vz-native-build 複製目標；testfix2 新增 `NativeRuntimeDiag.cs` 與 `CopyNewestNativeDll.targets`。兩邊都保留。
- `src/VzAiStudio.Core/Segmentation/Sam/SamManifest.cs`：cudafix2 的 `ParseManifest` 與 samworker 的 `SamManifestReader` 整合成單一實作。實際解析只留在 `SamManifestReader.Parse`；`ParseManifest` 轉呼叫同一處。巢狀 `source`／`encoder`／`decoder`／`resizeMode` 優先，仍接受扁平 `sourceUrl`／`encoderSha256`。兩邊測試都保留。
- `App.xaml.cs`、`SamCudaRuntime.cs` 自動合併：啟動不預載 LibTorch 12.6；標註預設走獨立 worker 的 CUDA 12.8；行程內路徑只有尚未使用 LibTorch CUDA 時才可用 CUDA，否則以繁中狀態退回 CPU。
- DLL 複製：`Directory.Build.targets` 仍以 repo 內 `build\native-cuda`／`build\native-cpu` 優先，並把 `onnxruntime*.dll` 放到輸出根目錄。測試的 `CopyNewestNativeDll.ps1` 改成只從 repo 新建檔挑選；舊的 `D:\third_party\vz-native-build` 不可覆蓋。App 輸出另複製 SamWorker 與其 DLL。

### 2080 Ti 一次跑完

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\verify_nightly2_2080ti.ps1 -OutputDir .\artifacts\nightly2-2080ti
```

腳本以 `scripts` 的上一層當倉庫根目錄，可在任意路徑的 git worktree 執行，不會 `git checkout`，也不寫死 `D:\VzAiStudio`。建置只做一次，後面的 `verify_cuda_2080ti.ps1`、`verify_tests_2080ti.ps1`、`verify_samworker_2080ti.ps1` 加 `-SkipBuild`。每段輸出寫到 `-OutputDir`，最後印總表（通過／失敗／略過與原因）。整段超過 40 分鐘時改用 `-Segment Cuda`、`-Segment Tests`、`-Segment SamWorker`。無 `nvcuda.dll` 時 SAM worker CUDA 段標示略過，行程不得崩潰。

### 雲端無 GPU 已核對的結果

這台沒有 `nvcuda.dll`。原生 CPU Release 重編成功，`build\native-cpu\Release\VzAiStudio.Native.dll` 為 1,790,464 bytes。C# 方案與 ClassWeight.Tests Release 都是 0 錯誤、0 警告。App、FlowCli、各測試輸出的 Native.dll 大小與時間都對上這份 repo 新建檔。App 輸出根目錄有 `onnxruntime.dll`，並有 `sam-worker\VzAiStudio.SamWorker.exe` 與其 DLL。

- `VzAiStudio.Tests`：失敗 1、通過 932、合計 933，耗時 54 分 12 秒。失敗項是既有的 `RustLabChroma_Performance_Release_Cpu_Under5Ms`（782×582 中位數 5.37 ms，上限 5 ms）。同一項重跑三次都通過。
- 隔離測試 `StudioUserDataIsolationTests`：通過 5
- SAM／worker 相關（`SamAnnotationTests`、`SamWorkerProtocolTests`）：通過 26
- `VzAiStudio.ClassWeight.Tests`：通過 8
- `VzAiStudio.YoloTests`：通過 4
- `VzAiStudio.HeadlessTests`：通過 20、略過 1（CUDA 比對，原因是 CPU LibTorch）
- `VzAiStudio.CoreHostTests`：通過 7
- `VzAiStudio.CpuShare.Tests`：通過 8
- CpuShare.Probe net472：`physical=4`、`locked=0`、`models=1`、`applied=4`、`omp=2`、結束碼 0
- 無 `nvcuda.dll` 時 FlowCli `--help` 與 SamWorker 用法說明都正常結束，沒有崩潰。`vz_prepare_cuda_runtime` 結束碼 0，`cudaAvailable=false`。
- `scripts/verify_nightly2_2080ti.ps1 -SkipBuild -SkipFullTests`：cuda 通過、tests 通過、samworker 因沒有 nvcuda 略過，結束碼 0。

CUDA 是否修好仍須在 RTX 2080 Ti 用上面的腳本複驗。

## stage5-cudafix2：2080 Ti 五項修正與診斷腳本

本段寫於 2026-12-29。分支 `stage5-cudafix2` 從 `stage5-nightly` 的 `427adc6` 開出。雲端這台沒有 GPU，也沒有 `nvcuda.dll`。下面的無 GPU 結果只能證明 CPU-only 不崩潰、讀取器與建置輸出正確；CUDA 是否修好必須在 RTX 2080 Ti 用 `scripts/verify_cuda_2080ti.ps1` 複驗，不可只靠雲端測試宣稱 GPU 已修好。

### 怎麼跑

在 2080 Ti 機器：

```powershell
cd D:\VzAiStudio
git fetch origin stage5-cudafix2
git checkout stage5-cudafix2
git pull origin stage5-cudafix2
git rev-parse HEAD
$env:VZ_LIBTORCH_DIR = "D:\third_party\libtorch"
$env:PATH = "D:\third_party\libtorch\lib;" + $env:PATH
powershell -ExecutionPolicy Bypass -File .\scripts\verify_cuda_2080ti.ps1
```

可選參數：`-LibTorchDir D:\third_party\libtorch`、`-SkipBuild`、`-SkipFullTests`。腳本會把 CUDA 原生 DLL 建到 `build\native-cuda`，方案建置優先複製這裡的 DLL，舊的 `D:\third_party\vz-native-build` 不可覆蓋新建檔。不要手動設 `CUBLAS_WORKSPACE_CONFIG`。不要把 `sam-cuda` 加到 PATH 前面。

雲端無 GPU 時可加 `-SkipFullTests` 先看診斷輸出；完整測試仍要另外跑。結束碼 0 表示腳本列出的檢查都過。有 `nvcuda` 時，CUDA 項失敗會印已載入 DLL 完整路徑、目前 `CUBLAS_WORKSPACE_CONFIG`（Win32 與 CRT）、以及 DETR 錯誤裡的張量裝置。

### 每一項的預期輸出

0. 環境：印出 HEAD、分支、LibTorch 路徑、原生建置目錄。有 GPU 時 `nvcuda=存在 ...\nvcuda.dll`；無 GPU 時 `nvcuda=不存在（CPU-only，不得崩潰）`。
1. 建置：`結束碼[cmake-configure]=0`、`結束碼[cmake-build]=0`、`結束碼[dotnet-sln]=0`。印出 `build\native-cuda\Release\VzAiStudio.Native.dll` 的完整路徑、大小、版本、時間。
2. 輸出 DLL：App、FlowCli、Tests 的 `VzAiStudio.Native.dll` 大小與時間必須對上 repo 內新建檔，不可對上舊的 `vz-native-build`。App 輸出根目錄必須有 `onnxruntime.dll`。缺任何一項會印「失敗：...」且腳本結束碼 1。
3. 完整測試：六個測試專案結束碼都是 0。無 `nvcuda` 時也必須跑完且不崩潰。
4. CUBLAS 與原生探測：`CRT getenv CUBLAS_WORKSPACE_CONFIG=:4096:8`，`Win32 CUBLAS_WORKSPACE_CONFIG=:4096:8`。診斷 JSON 含 `cublasWin32`、`cublasCrt`、已載入模組完整路徑。有 GPU 時 `probe` JSON 的 `cudaAvailable` 必須是 true；無 GPU 時應為 false，行程不可崩潰。`結束碼[probe]=0`。
5. YOLO BN：JSON 必須帶 `"yolo":true,"bnEval":true`。有 GPU 時 `結束碼[yolo-bn]=0`，不可再出現 `0xC0000409`。失敗時會再印診斷 JSON 與 CRT CUBLAS。無 GPU 時跑 CPU 對照，缺 TorchScript 可以失敗，但行程不可當掉。
6. DETR 自我測試：腳本用 JSON 傳 `"device":"cuda"`（無 GPU 則 `"cpu"`），不可因 PowerShell 吃掉引號而變成「JSON 物件鍵必須是字串」。有 GPU 時不可再回報「未偵測到可用 CUDA 顯卡」，不可再出現 `pos_embed` 留在 CPU 的裝置不一致，`結束碼[detr-self-test]=0`。啟動時會先印 `CUDA診斷：{...}`。
7. sam.json 巢狀格式：`Probe_AcceptsNestedVzsamManifestAndFlatManifest` 必須通過，`結束碼[sam-json]=0`。巢狀 `source`／`encoder.sha256` 與舊的 `sourceUrl`／`encoderSha256` 都要能讀。
8. SAM：有 GPU 時，另開尚未載入 LibTorch 的行程做 SAM，狀態列應顯示 CUDA 12.8 與「實際裝置：CUDA 12.8。」不可因為預載 LibTorch 12.6 而退回 CPU。同一工作站行程若已跑過 LibTorch CUDA，SAM 應以繁中說明退回 CPU，並顯示「實際裝置：CPU。」與退回原因，結束碼 0。無 GPU 時 SAM 走 CPU，不可因缺少輸出根目錄的 `onnxruntime.dll` 以 `0xE0434352` 崩潰。App 啟動後核對 `studio.log` 是否印出 Native／onnxruntime 的完整路徑、大小與版本。
9. 總結：`失敗項數=0`，腳本結束碼 0。

### 雲端無 GPU 已核對的結果

- 原生 CPU Release 建置成功，未編譯 `.cu`。
- C# 方案 Release：0 錯誤、0 警告。目標框架維持 `net10.0-windows`。
- App、FlowCli、各測試輸出的 `VzAiStudio.Native.dll` 都是 repo `build\native-cpu\Release` 新建檔（1,790,464 bytes）。App 輸出根目錄有 `onnxruntime.dll`。
- 無 `nvcuda.dll` 時，`vz_prepare_cuda_runtime` 與 `vz_probe_device` 結束碼 0，CRT 與 Win32 的 CUBLAS 都是 `:4096:8`，`cudaAvailable=false`，行程沒有崩潰。FlowCli `--help` 結束碼 0。
- `VzAiStudio.Tests` 第一次：失敗 1、通過 921、合計 922。失敗項是既有的 `RepVgg_CpuInferenceSpeed_BeforeAndAfterReparam_AndVsStandardUNet`（256×256 速度對照受雲端排程抖動影響）。同一項重跑兩次都通過。其餘套件：ClassWeight 8、Yolo 4、Headless 20、CoreHost 7、CpuShare 8，全部通過。
- 測試前後真實 `%LOCALAPPDATA%\VzAiStudio` 都不存在，models 沒有被建立或刪除。



## 本輪合併 cudafix 與 testfix

起點是 `fdcd157`。依序用 `git merge --no-ff` 併入：

| 順序 | 分支 | 合併時的遠端 SHA | 合併 commit |
|---|---|---|---|
| 12 | `stage5-cudafix` | `fd80f68` | `b351cfd` |
| 13 | `stage5-testfix` | `73ec06b` | `993facd` |

兩個分支都從 `fdcd157` 開出。這次只做併入與驗證，沒有加新功能。

兩邊修正都保留：

- cudafix：`VZ_STUDIO_HOME`／`StudioAppPaths`、DLL 搜尋釘選、`CUBLAS_WORKSPACE_CONFIG=:4096:8`、DETR 快取生命期。測試改走獨立暫存目錄，不再刪除真實 `%LOCALAPPDATA%\VzAiStudio\models`。同一個行程只保留一份 LibTorch cu126 的 `cudart64_12.dll`；LibTorch 已載入 12.6 之後，SAM 不得再換 12.8。
- testfix：EfficientAD 缺少或不是 teacher 權重時明確失敗、ClassWeight 短訓練只用 CPU 且 ClassWeight.Tests 不平行、圖庫快取改驗證解碼次數與磁碟命中、FlowCli bench 未指定 `--threads` 時與 SDK 相同使用 auto。

沒有衝突。重疊檔自動合併後兩邊都在：

- `src/VzAiStudio.Core/Training/EfficientAdSupport.cs`：保留 `StudioAppPaths.ModelsRoot()`，並納入 teacher 檔案驗證。
- `tests/VzAiStudio.ClassWeight.Tests/VzAiStudio.ClassWeight.Tests.csproj`：保留 Runtime 參考與 `StudioTestIsolation.cs`，並納入原生 DLL 複製目標。

GPU 行為只能在 2080 Ti 複驗，步驟見下方「2080 Ti 複驗」。

## 先前合併 compare-fix 與 latency

起點是 `7909458`。依序用 `git merge --no-ff` 併入：

| 順序 | 分支 | 合併時的遠端 SHA | 合併 commit |
|---|---|---|---|
| 10 | `stage5-compare-fix` | `5c7f0bc` | `f8ff961` |
| 11 | `stage5-latency` | `804b607` | `2488663` |

合併後另有：

- `0276b47`：分割後處理 5 ms 時限改取五輪最佳平均，避免雲端機排程抖動誤判失敗。Release 門檻仍是小於 5 ms。

兩邊功能都保留：

- nightly：YOLO 關閉 cuDNN benchmark／TF32 並要求決定性演算法、DETR 的 `move_script_module_to_device`、SAM cuDNN 重用、SAM 版本解析。
- compare-fix：工作站列出所有階段、`--device` 傳遞、JSON inf／NaN、共用 BMP 解碼。
- latency：cuDNN benchmark 預設關、TorchScript profiling 關、逐段預熱、bench 逐次 CSV。

cuDNN 設定統一在 `vz_torch_runtime`：推論預設關閉 benchmark（`VZ_CUDNN_BENCHMARK=1` 可恢復舊行為），YOLO BatchNorm 檢查改呼叫同一處的決定性設定。

這台機器：.NET SDK 10.0.405、MSVC 14.44、CPU LibTorch 2.9.1（`C:\third_party\libtorch-cpu`）。沒有 `nvcuda.dll`。原生建置目錄是 `build\native-cpu`（不進 git）。目標框架維持 `net10.0-windows`，沒有把 `EnableWindowsTargeting` 寫進 csproj。不編譯 `.cu`，不用 Python。

GPU 行為只能在 2080 Ti 複驗，步驟見下方「2080 Ti 複驗」。

## 先前 2080 Ti 修正（第 1、2、3、4、6 項）

| 項 | commit | 摘要 |
|---|---|---|
| 1 | `c9ac281` | SAM CUDA 版本把 NVIDIA `6,14,11,12080` packed 還原成 12.8 |
| 2 | `2e10638` | LibTorch 與 SAM 同行程重用 cuDNN 9；安裝改 9.10.2 |
| 3 | `39f04ae` | YOLO11 CUDA BN 檢查：凍結證明、mixed batch、CUDA 容許差 5e-3 |
| 4 | `682a1b1` | RT-DETR 把參數、buffer 與動態 `pos_embed` 搬到模型裝置 |
| 6 | `d2dca8e` | 少數類加權短訓練改單執行緒，並以 IoU／Recall 判定 |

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
| 10 | `stage5-compare-fix` | `5c7f0bc` | `f8ff961` |
| 11 | `stage5-latency` | `804b607` | `2488663` |
| 12 | `stage5-cudafix` | `fd80f68` | `b351cfd` |
| 13 | `stage5-testfix` | `73ec06b` | `993facd` |

合併之後另有這些修正 commit：

- `c9cc978`：PatchCore 變數 `far` 改名 `farDist`；`SetCpuThreads` 立刻套用到目前執行緒；CpuShare.Probe 同時支援 `net472` 與 `net10.0`。
- `d610ae5`：SAM 的 CUDA 12.8／cuDNN 9 DLL 改放到獨立 `sam-cuda` 子資料夾，避免與 LibTorch cu126 搶同一行程的 CUDA 執行期。
- `84ddc82`：`vz_detr_self_test` 把 Windows 路徑寫進 JSON 前先跳脫反斜線；`docs/DETR_DETECTION.md` 補上 `vz_run_detr_self_test`。
- `3ae989f`：把 RTX 2080 Ti 驗收腳本加入 `tools/acceptance/`，預設分支改為 `stage5-nightly`。
- `166f201`：背景載入的 BMP 先複製成獨立凍結點陣圖，綜合判定不再因執行緒擁有權失敗。
- `ceb371e`：內嵌分割訓練分頁在缺少 YOLO11 權重時顯示繁中提示。
- `0276b47`：分割後處理 5 ms 時限改取五輪最佳平均，避免雲端機排程抖動誤判失敗。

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

### stage5-compare-fix（`f8ff961`）

沒有衝突。自動合併後仍保留 nightly 的 YOLO BN 決定性設定、DETR `move_script_module_to_device`、SAM cuDNN 重用與版本解析，並納入 compare-fix 的工作站全階段列出、`--device`、有限 JSON 與共用 BMP 解碼。

### stage5-latency（`2488663`）

- `src/VzAiStudio.Native/src/vz_torch_runtime.cpp`：同時保留 nightly 的 `#include <string>` 與 SAM CUDA 12.8 預載，以及 latency 的 `#include <mutex>`、Windows 標頭、TorchScript profiling 預設關閉與 `configure_infer_runtime_once`。
- cuDNN 不再由 `vz_seg_torch.cpp` 與 `vz_yolo_torch.cpp` 各自呼叫 `setBenchmarkCuDNN`。推論預設關閉 benchmark，YOLO BN 檢查的 TF32／決定性旗標也改由 `vz_torch_runtime` 設定。

### stage5-cudafix（`b351cfd`）

沒有衝突。

### stage5-testfix（`993facd`）

沒有衝突。`EfficientAdSupport.cs` 與 `VzAiStudio.ClassWeight.Tests.csproj` 自動合併，cudafix 與 testfix 的修改都保留。

## 建置結果

- 本輪 cudafix 與 testfix 合併後，原生 Release 以 CPU LibTorch 重編，0 錯誤，不編譯 `.cu`。`build\native-cpu\Release\VzAiStudio.Native.dll` 為 1,773,056 bytes。
- C# 方案與方案外的 ClassWeight.Tests、CpuShare.Probe、SdkFixVerify，Release 都是 0 錯誤、0 警告。目標框架維持 `net10.0-windows`。
- 先前 compare-fix 與 latency 合併後，原生 Debug 與 Release 都以 CPU LibTorch 重編，0 錯誤。C# Debug 與 Release 也都是 0 錯誤。
- 第一次原生建置失敗，原因是 `vz_patchcore_torch.cpp` 的變數名 `far` 被 Windows `far` 巨集吃掉。已改名 `farDist`。
- 測試輸出目錄不要放 `torch_cpu.dll`／`c10.dll` 副本。若同時把 LibTorch 放進 PATH，行程會因「Key already registered with the same priority: C10」崩潰。只靠 `VZ_LIBTORCH_DIR` 與 PATH 載入。

## 測試結果

本輪 cudafix 與 testfix 合併後（Release）：

- `VzAiStudio.Tests`：失敗 0、通過 921、略過 0、合計 921，耗時 42 分 6 秒。
- 隔離測試 `StudioUserDataIsolationTests`：通過 5、失敗 0。
- `VzAiStudio.YoloTests`：通過 4
- `VzAiStudio.HeadlessTests`：通過 20
- `VzAiStudio.CoreHostTests`：通過 7
- `VzAiStudio.CpuShare.Tests`：通過 8
- `VzAiStudio.ClassWeight.Tests`：通過 8
- CpuShare.Probe net472：`physical=4`、`locked=0`、`models=1`、`applied=4`、`omp=2`、結束碼 0。
- `VzAiStudio.SdkFixVerify` net472：`SDKFIX_VERIFY_OK`，結束碼 0。CPU 訓練 6 epoch，`lastLoss=0.820939`。
- 測試前真實 `%LOCALAPPDATA%\VzAiStudio` 不存在。全部測試套件跑完後仍不存在，models 沒有被建立或刪除。其後 `SdkFixVerify` 與 CpuShare.Probe 以一般行程寫入 `logs\studio.log`，這是產品記錄，不是測試刪除使用者資料。

先前完整測試數字如下，保留備查。

本輪 compare-fix 與 latency 合併後：

- `VzAiStudio.Tests` Release：失敗 0、通過 916、略過 0、合計 916，耗時 59 分 56 秒。
- `VzAiStudio.Tests` Debug：失敗 0、通過 916、略過 0、合計 916，耗時 58 分 25 秒。
- `VzAiStudio.YoloTests` Debug／Release：各通過 4
- `VzAiStudio.HeadlessTests` Debug／Release：各通過 20
- `VzAiStudio.CoreHostTests` Debug／Release：各通過 7
- `VzAiStudio.CpuShare.Tests` Debug／Release：各通過 8
- `VzAiStudio.ClassWeight.Tests` Debug／Release：各通過 8
- `IncrementalReplay_StratifiedDeterministic_AndPreventsForgettingOnCpu` 連續 3 次都通過。
- CpuShare.Probe net472：`physical=4`、`locked=0`、`models=1`、`applied=4`、`omp=2`、結束碼 0。
- `VzAiStudio.SdkFixVerify` net472：`SDKFIX_VERIFY_OK`，結束碼 0。CPU 訓練 6 epoch，`lastLoss=0.799115`。
- `vz_detr_self_test` CPU：結束碼 0。四組都滿足 gradOk、loss 下降、bestIoU ≥ 0.3、logitDiff < 1e-3、`running_mean` 不變。

先前完整測試數字如下，保留備查。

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

雲端這台沒有 GPU。`stage5-cudafix2` 的一次跑完入口是 `scripts/verify_cuda_2080ti.ps1`，用法與每一項預期輸出見上方「stage5-cudafix2」一節。下面保留完整人工步驟，改以目前 `stage5-cudafix2` HEAD 為準，在 DESKTOP-VBD690S、RTX 2080 Ti、`D:\third_party\libtorch`（cu126）一次跑完。不要改系統 PATH，不要把 `sam-cuda` 加到 PATH 前面，不要裝完整 CUDA Toolkit。不要手動設 `CUBLAS_WORKSPACE_CONFIG`，行程會在初始化 cuBLAS 之前自己設成 `:4096:8`。複驗預設不要設 `VZ_CUDNN_BENCHMARK` 或 `VZ_JIT_PROFILING`。結束碼必須是 0，不可再出現 `0xC0000409`。

LibTorch 只從 `D:\third_party\libtorch\lib` 載入 CUDA 12.6。同一個行程只能有一份 `cudart64_12.dll`。LibTorch 已載入 12.6 之後，SAM 不得再換 12.8，應安全回退 CPU，且不得出現 Error 127 或混用 12.8／12.6。SAM 要走 CUDA 時，必須用尚未載入 LibTorch 的獨立行程。

準備：

- 兩個真實專案：`D:\VzAiStudio\Projects\ThreadDamage_2Stage_20261229`、`D:\VzAiStudio\Projects\RedRust_2Stage_20261229`
- 每個專案一份「每張寬或高都不同」的影像資料夾，不要只用同一張圖重複跑
- YOLO／DETR／SAM／EfficientAD 權重已放到 `%LOCALAPPDATA%\VzAiStudio\models\`

依序執行，前一步失敗就停：

1. 取目前 `stage5-nightly` HEAD，用 CUDA LibTorch 重編原生 DLL，建置 Release，安裝 SAM 執行期，跑完整測試。
2. YOLO11 CUDA BatchNorm 檢查。
3. RT-DETR CUDA 自我測試，確認 `pos_embed` 已在模型裝置。
4. 同一工作站行程內，LibTorch CUDA 推論與 SAM 智能標注交錯 100 次。預期 SAM 安全回退 CPU、無 Error 127、結束碼 0。
5. SAM 獨立行程 CUDA。
6. 兩個真實專案各自 `export-flow` 後，用 `--device cuda` 做 compare。
7. 兩個真實專案各自做逐次 bench，門檻 1000 ms；CPU 用預設 auto 執行緒。

### 0. 取分支、建置、安裝執行期

```powershell
cd D:\VzAiStudio
git fetch origin stage5-cudafix2
git checkout stage5-cudafix2
git pull origin stage5-cudafix2
git rev-parse HEAD
git log -1 --oneline
$env:VZ_LIBTORCH_DIR = "D:\third_party\libtorch"
$env:PATH = "D:\third_party\libtorch\lib;" + $env:PATH
powershell -ExecutionPolicy Bypass -File .\scripts\verify_cuda_2080ti.ps1
```

若要逐步人工複驗，也可以自行建置：

```powershell
cmake -S src\VzAiStudio.Native -B build\native-cuda -G "Visual Studio 17 2022" -A x64 -DVZ_LIBTORCH_DIR=D:\third_party\libtorch
cmake --build build\native-cuda --config Release
dotnet build VzAiStudio.sln -c Release
powershell -ExecutionPolicy Bypass -File .\tools\acceptance\accept_2080ti.ps1 -ContinueAfterReview -WeightsDir D:\VzAiStudio_weights -InstallSamGpuRuntime
```

方案建置會優先把 `build\native-cuda\Release\VzAiStudio.Native.dll` 複製到 App、FlowCli 與測試輸出，不必再手動從 `D:\third_party\vz-native-build` 複製。第一次若尚未做過備份審查，先跑不加 `-ContinueAfterReview` 的腳本。建置必須 0 錯誤。`git rev-parse HEAD` 必須是這次推上 `origin/stage5-cudafix2` 的最新 commit。

先確認真實權重還在：

```powershell
Test-Path "$env:LOCALAPPDATA\VzAiStudio\models\sam"
Test-Path "$env:LOCALAPPDATA\VzAiStudio\models\yolo"
Test-Path "$env:LOCALAPPDATA\VzAiStudio\models\detr"
Test-Path "$env:LOCALAPPDATA\VzAiStudio\models\efficientad"
```

四條都應為 True。接著跑完整測試：

```powershell
dotnet build tests\VzAiStudio.ClassWeight.Tests\VzAiStudio.ClassWeight.Tests.csproj -c Release
dotnet test tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj -c Release --nologo
dotnet test tests\VzAiStudio.ClassWeight.Tests\VzAiStudio.ClassWeight.Tests.csproj -c Release --nologo
dotnet test tests\VzAiStudio.YoloTests\VzAiStudio.YoloTests.csproj -c Release --nologo
dotnet test tests\VzAiStudio.HeadlessTests\VzAiStudio.HeadlessTests.csproj -c Release --nologo
dotnet test tests\VzAiStudio.CoreHostTests\VzAiStudio.CoreHostTests.csproj -c Release --nologo
dotnet test tests\VzAiStudio.CpuShare.Tests\VzAiStudio.CpuShare.Tests.csproj -c Release --nologo
dotnet test tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj -c Release --nologo --filter "FullyQualifiedName~StudioUserDataIsolationTests"
```

測試跑完後再確認一次上面四個 `Test-Path`，真實 `%LOCALAPPDATA%\VzAiStudio\models` 必須還在，不可被測試刪除。

### 1. YOLO11 CUDA BatchNorm

```powershell
$env:VZ_LIBTORCH_DIR = "D:\third_party\libtorch"
$env:PATH = "D:\third_party\libtorch\lib;D:\VzAiStudio\build\native-cuda\Release;" + $env:PATH
$env:VZ_YOLO_MODELS_DIR = "$env:LOCALAPPDATA\VzAiStudio\models\yolo"
```

權重需已轉成 TorchScript。對原生 API `RunYoloBnEvalTest(workDir, "cuda")` 跑一次。通過條件：`runningMeanDelta` 為 0，`batch1vsBatch2LogitDiff` 與 `mixedBatchLogitDiff` 都小於 JSON 裡的 `logitTolerance`（CUDA 為 0.005）。`running_mean` 被改寫就是 BN 仍在 training，不可當成通過。不可再出現 `nvrtc-builtins64_128.dll`。結束碼必須是 0。

`VzAiStudio.YoloTests` 目前固定跑 CPU，只能當 CPU 對照，不能代替這一步。

### 2. RT-DETR CUDA 自我測試

```powershell
$env:VZ_LIBTORCH_DIR = "D:\third_party\libtorch"
$env:PATH = "D:\third_party\libtorch\lib;D:\VzAiStudio\build\native-cuda\Release;" + $env:PATH
$env:VZ_DETR_MODELS_DIR = "$env:LOCALAPPDATA\VzAiStudio\models\detr"
New-Item -ItemType Directory -Force -Path D:\VzAiStudio_runs\detr-cuda | Out-Null
$detrJson = '{"workDir":"D:\\VzAiStudio_runs\\detr-cuda","modelsDir":"C:\\Users\\vz\\AppData\\Local\\VzAiStudio\\models\\detr","device":"cuda"}'
$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = "D:\VzAiStudio\build\native-cuda\Release\vz_detr_self_test.exe"
$psi.Arguments = '"' + ($detrJson -replace '"','\"') + '"'
$psi.UseShellExecute = $false
$p = [System.Diagnostics.Process]::Start($psi)
$p.WaitForExit()
echo $p.ExitCode
```

獨立執行 `vz_detr_self_test.exe` 時必須設好 `VZ_LIBTORCH_DIR` 與 PATH，並用 JSON 指定 `"device":"cuda"`。位置參數預設仍是 CPU。結束碼必須是 0。CUDA 推論不可再出現 `pos_embed` 或其它張量留在 CPU 的裝置不一致。不可再回報「未偵測到可用 CUDA 顯卡」。`modelsDir` 請改成這台實際的 DETR TorchScript 目錄。位置參數呼叫只會跑 CPU，不能代替這一步。

### 3. SAM 與 LibTorch 同行程交錯 100 次

同一個工作站行程內：先用任一 LibTorch CUDA 模型推論一張圖，再做一次 SAM 智能標注。重複 100 次。

通過條件：

- 每次 LibTorch 推論都維持 CUDA，不可再出現 nvrtc 12.8／`nvrtc-builtins64_128.dll`
- 已載入模組裡 cudart、cublas、cublasLt 只能有一套，而且必須來自 `D:\third_party\libtorch\lib` 的 12.6
- SAM 因 cu126 與 ORT CUDA 12.8 無法共用同一份 cudart，應安全回退 CPU
- 不可出現 Error 127，也不可把 `sam-cuda` 插到 PATH 前面
- 100 次結束後行程結束碼必須是 0

可用工作站實際操作，或在同一行程內交替呼叫 LibTorch CUDA 推論與 SAM。不要為了讓 SAM 走到 CUDA 而把 `sam-cuda` 加到 PATH。這一步的預期就是 SAM 回退 CPU，不是 encoder 走 CUDA。

### 4. SAM 獨立行程 CUDA

另開一個尚未載入 LibTorch 的行程。確認 `%LOCALAPPDATA%\VzAiStudio\runtime\sam-cuda\cudart64_12.dll` 存在。把推理設成 CUDA 或 Auto，只做 SAM 智能標注，不要先跑任何 LibTorch 模型。

通過條件：狀態列顯示 CUDA 12.8，不可把版本讀成 6.14 後改走 CPU；SAM encoder 實際走 CUDA；結束碼 0；沒有 Error 127。這個行程結束後再回到工作站做後續步驟。

### 5. 兩個真實專案 compare

先匯出，再比對。`--device cuda` 必須傳到工作站與 SDK 兩端。通過條件：結束碼 0、不一致 0 張。結束碼 3 表示工作站與 SDK 不一致。

```powershell
$flow = "D:\VzAiStudio\samples\VzAiStudio.FlowCli\bin\Release\net10.0\VzAiStudio.FlowCli.exe"
$out = "D:\VzAiStudio_runs\nightly-retest"
New-Item -ItemType Directory -Force -Path $out | Out-Null

& $flow export-flow --project D:\VzAiStudio\Projects\ThreadDamage_2Stage_20261229 --out $out\thread.vzmodel --eval
& $flow compare --project D:\VzAiStudio\Projects\ThreadDamage_2Stage_20261229 --images D:\VzAiStudio\Projects\ThreadDamage_2Stage_20261229\複驗影像_尺寸各異 --model $out\thread.vzmodel --out $out\thread-compare --device cuda

& $flow export-flow --project D:\VzAiStudio\Projects\RedRust_2Stage_20261229 --out $out\rust.vzmodel --eval
& $flow compare --project D:\VzAiStudio\Projects\RedRust_2Stage_20261229 --images D:\VzAiStudio\Projects\RedRust_2Stage_20261229\複驗影像_尺寸各異 --model $out\rust.vzmodel --out $out\rust-compare --device cuda
```

工作站端必須列出所有階段的檢出。影像資料夾請改成這台實際路徑。

### 6. 兩個真實專案逐次 bench（門檻 1000 ms，CPU 用預設 auto）

影像資料夾裡每一張的寬或高都要不同。`--duration 1800` 是同一行程連跑 30 分鐘。通過條件：預熱後最大值遠低於 1 秒，超過 1000 ms 的次數為 0。每次推論會寫入 `bench.csv` 或 `bench-concurrent.csv`。請核對 CSV 裡的 `image_w`／`image_h` 與 `crop_sizes` 確實在變。

CPU 不要加 `--threads`。未指定時與 SDK 相同，使用 auto。跑完後核對 `bench.json` 的 `cpuThreadMode` 為 `auto`，`cpuIntraOp` 是實際套用的 intra-op 執行緒數。

```powershell
$flow = "D:\VzAiStudio\samples\VzAiStudio.FlowCli\bin\Release\net10.0\VzAiStudio.FlowCli.exe"
$out = "D:\VzAiStudio_runs\nightly-retest"
$thread = "$out\thread.vzmodel"
$rust = "$out\rust.vzmodel"
$threadImg = "D:\VzAiStudio\Projects\ThreadDamage_2Stage_20261229\複驗影像_尺寸各異"
$rustImg = "D:\VzAiStudio\Projects\RedRust_2Stage_20261229\複驗影像_尺寸各異"

& $flow bench --model $thread --images $threadImg --out $out\thread-gpu --device cuda --duration 1800 --threshold-ms 1000
& $flow bench --model $rust --images $rustImg --out $out\rust-gpu --device cuda --duration 1800 --threshold-ms 1000
& $flow bench --model $thread --images $threadImg --out $out\thread-cpu --device cpu --duration 1800 --threshold-ms 1000
& $flow bench --model $rust --images $rustImg --out $out\rust-cpu --device cpu --duration 1800 --threshold-ms 1000
& $flow bench --concurrent $thread $rust --images $threadImg --out $out\concurrent-gpu --device cuda --duration 1800 --threshold-ms 1000 --threads 1
& $flow bench --concurrent $thread $rust --images $threadImg --out $out\concurrent-cpu --device cpu --duration 1800 --threshold-ms 1000
```

參考目標仍是 GPU 整條流程 ≤ 50 ms、純 CPU ≤ 150 ms；產線硬性門檻是預熱後單張不得超過 1000 ms。

## 還沒做的步驟

1. 依上方「2080 Ti 複驗」以目前 `stage5-cudafix2` HEAD 在實機一次跑完 `scripts/verify_cuda_2080ti.ps1`，再補 SAM 與 LibTorch 同行程交錯 100 次（預期 SAM 安全回退 CPU、無 Error 127、結束碼 0）、SAM 獨立行程 CUDA、兩個專案 compare，以及逐次 bench（門檻 1000 ms，CPU 用預設 auto 執行緒）。真實 `%LOCALAPPDATA%\VzAiStudio\models` 不可被測試刪除。
2. GPU 整條流程耗時（目標 ≤ 50 ms）與 2080 Ti 上的純 CPU 耗時（目標 ≤ 150 ms）。

不要開 PR，不要 force push，不要動 `main`。
