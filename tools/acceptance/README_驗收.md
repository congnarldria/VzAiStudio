# stage5-nightly 晚間 RTX 2080 Ti 驗收說明

對象：DESKTOP-VBD690S（Windows 10、RTX 2080 Ti、使用者 vz）。

腳本：`tools/acceptance/accept_2080ti.ps1`

整合分支：`stage5-nightly`

## 這支腳本會做什麼

1. 備份 `D:\VzAiStudio` 目前狀態到 `D:\VzAiStudio_runs\backup_<時間>\`。
2. 取得遠端 `stage5-nightly`，列出本機尚未推上 `origin/main` 的 commit 差異。
3. 第一次執行到這裡就停止。人工確認後加上 `-ContinueAfterReview`，才切到新的本機分支 `accept/stage5-nightly-<時間>`，不改 `main`。
4. 用 `VZ_LIBTORCH_DIR=D:\third_party\libtorch`（2.9.1+cu126）重編 `VzAiStudio.Native.dll`，不編譯 `.cu`。
5. `dotnet build` Release，再跑完整測試。
6. 若有 `-WeightsDir`，先核對 `SHA256SUMS.txt`（若存在），再把 `yolo`、`efficientad`、`detr` 放到 `%LOCALAPPDATA%\VzAiStudio\models\`。
7. 若有 `-InstallSamGpuRuntime`，從 NVIDIA 官方 redist 下載 CUDA 12.8 與 cuDNN 9 的 Windows x64 zip，核對官方 JSON 的 SHA256，只把需要的 DLL 解到 `%LOCALAPPDATA%\VzAiStudio\runtime\sam-cuda`。
8. 用 FlowCli 自動跑兩個工程：`export-flow`、`compare`（不一致就停下並顯示繁中）、`bench`（CUDA 與 CPU 各一次），再 `bench --concurrent` 兩個模型，`--threads` 分別 `auto` 與 `8`，都用 `--device cpu`，每種組合 1 次。輸出在 `D:\VzAiStudio_runs\accept_<時間>\`。

任何一步失敗就停止，並把原因寫進 `D:\VzAiStudio_runs\accept_<時間>\accept.log`。

## 不會做的事

- 不刪除任何檔案。
- 不 `git reset`、不丟棄未提交修改、不 force push、不 push。
- 不切換或改寫 `main`。
- 不碰 `D:\VizionVisionServer64-master`、`D:\VizionVisionServer-master`、`D:\AQROSE Training Only`、`D:\VzAiStudio\.venv`、`recent-projects.json`。
- 不安裝整套 CUDA Toolkit，不改系統 PATH，不動既有的 cu126 與 `D:\third_party\libtorch`。
- Git 固定使用 `C:\Program Files\Git\cmd\git.exe`，並設定 `GIT_TERMINAL_PROMPT=0`、`GCM_INTERACTIVE=never`。

## 執行順序

在 repo 根目錄執行。不要為了放腳本去改 `D:\VzAiStudio` 以外的禁止路徑。

第一次只做備份和差異清單：

```powershell
powershell -ExecutionPolicy Bypass -File .\tools\acceptance\accept_2080ti.ps1
```

打開 `D:\VzAiStudio_runs\backup_<時間>\未推commit差異.txt`。

目前已知 `D:\VzAiStudio` 的 HEAD 是 `2e4ece9`，其上有 3 個未推 commit：`ca2f2d9`、`a0471b8`、`2e4ece9`。腳本不會自動丟掉它們。它們會留在原本分支，以及備份分支 `backup/before-accept-<時間>`。

請人工判斷這 3 個 commit 是否含有驗收時必須帶上的修改。若要帶上，需另外決定 cherry-pick，腳本不會自動做。

若工作樹還有未提交修改，備份會包含：

- `status.txt`
- `unstaged.patch`
- `staged.patch`
- `files\` 底下的變更檔案複本
- `git stash create` 產生的物件編號（只建立備份物件，不改工作樹，也不放進 stash 清單）
- 指向目前 HEAD 的備份分支

確認後再跑：

```powershell
powershell -ExecutionPolicy Bypass -File .\tools\acceptance\accept_2080ti.ps1 -ContinueAfterReview
```

若此時工作樹仍有未提交修改，腳本會在切分支前停止，避免把這些修改帶進驗收分支。請先人工決定這些修改要留在哪裡。

可加上權重與 SAM GPU 執行期：

```powershell
powershell -ExecutionPolicy Bypass -File .\tools\acceptance\accept_2080ti.ps1 -ContinueAfterReview -WeightsDir D:\VzAiStudio_weights -InstallSamGpuRuntime
```

`-WeightsDir` 底下應有 `yolo`、`efficientad`、`detr` 子資料夾。若子資料夾或根目錄有 `SHA256SUMS.txt`，會先核對再複製。

## 建置與測試

原生建置目錄預設 `D:\third_party\vz-native-build`。建好的 `VzAiStudio.Native.dll` 會複製到：

- `src\VzAiStudio.App\bin\Release\net10.0-windows\`
- `tests\VzAiStudio.Tests\bin\Release\net10.0-windows\`
- FlowCli 輸出目錄

測試 log：

- `accept_<時間>\native-build.log`
- `accept_<時間>\dotnet-build-release.log`
- `accept_<時間>\dotnet-test.log`
- `accept_<時間>\tests\full.trx`

晚上在 2080 Ti 上要以完整測試結果為準。

## 步驟 d：FlowCli 自動一條龍

工程：

- `D:\VzAiStudio\Projects\ThreadDamage_2Stage_20261229`
- `D:\VzAiStudio\Projects\RedRust_2Stage_20261229`

每個工程會：

1. `FlowCli export-flow --project <工程> --out <accept_時間\工程名\工程名.vzmodel> --eval`
2. `FlowCli compare --device cpu`。結束碼 3 表示工作站與 SDK 不一致，腳本會用繁中說明並停止。
3. `FlowCli bench`。這個子命令會先量 CUDA、再量 CPU，各一次，`--repeat 1`。

兩個模型都匯出後：

```powershell
FlowCli bench --concurrent <牙傷.vzmodel> <紅鏽.vzmodel> --threads auto --repeat 1 --device cpu
FlowCli bench --concurrent <牙傷.vzmodel> <紅鏽.vzmodel> --threads 8 --repeat 1 --device cpu
```

目標：

- GPU 整條流程 ≤ 50 ms
- 純 CPU 整條流程 ≤ 150 ms

先前雲端紀錄的 CPU 整條流程曾超過目標。晚上要以 2080 Ti 這台的實測為準，不要沿用舊數字當通過。

## `-InstallSamGpuRuntime` 下載清單

清單來自 NVIDIA 官方、不需登入：

- CUDA：https://developer.download.nvidia.com/compute/cuda/redist/redistrib_12.8.1.json
- cuDNN：https://developer.download.nvidia.com/compute/cudnn/redist/redistrib_9.10.2.json

| 套件 | 網址 | 大小（bytes） | 解出的 DLL |
|---|---|---|---|
| CUDA Runtime | https://developer.download.nvidia.com/compute/cuda/redist/cuda_cudart/windows-x86_64/cuda_cudart-windows-x86_64-12.8.90-archive.zip | 3037735 | `cudart64_12.dll` |
| cuBLAS | https://developer.download.nvidia.com/compute/cuda/redist/libcublas/windows-x86_64/libcublas-windows-x86_64-12.8.4.1-archive.zip | 563660944 | `cublas64_12.dll`、`cublasLt64_12.dll` |
| cuFFT | https://developer.download.nvidia.com/compute/cuda/redist/libcufft/windows-x86_64/libcufft-windows-x86_64-11.3.3.83-archive.zip | 190568498 | `cufft64_11.dll` |
| NVRTC | https://developer.download.nvidia.com/compute/cuda/redist/cuda_nvrtc/windows-x86_64/cuda_nvrtc-windows-x86_64-12.8.93-archive.zip | 305588898 | `nvrtc64_120_0.dll`、`nvrtc-builtins64_128.dll` |
| nvJitLink | https://developer.download.nvidia.com/compute/cuda/redist/libnvjitlink/windows-x86_64/libnvjitlink-windows-x86_64-12.8.93-archive.zip | 257345522 | `nvJitLink_120_0.dll` |
| cuDNN 9.10.2（CUDA 12） | https://developer.download.nvidia.com/compute/cudnn/redist/cudnn/windows-x86_64/cudnn-windows-x86_64-9.10.2.21_cuda12-archive.zip | 683336095 | `cudnn64_9.dll`、`cudnn_ops64_9.dll`、`cudnn_cnn64_9.dll`、`cudnn_adv64_9.dll`、`cudnn_graph64_9.dll`、`cudnn_heuristic64_9.dll`、`cudnn_engines_precompiled64_9.dll`、`cudnn_engines_runtime_compiled64_9.dll` |

選擇 9.10.2 的原因：LibTorch 2.9.1+cu126 自帶 cuDNN 9.10.2。同一個行程只能載入一套 `cudnn64_9.dll`。若先跑 LibTorch CUDA 再跑 SAM，而 `sam-cuda` 仍是 9.8.0，ORT 會無法載入 `cudnn_engines_precompiled64_9.dll`（0x8007007F）並退回 CPU。安裝腳本改下載與 LibTorch 相同的 9.10.2；若行程已載入 cuDNN 9.x，執行期也會直接重用，不改 PATH，不安裝完整 Toolkit。

產品探測清單見 `src/VzAiStudio.Sam/SamCudaRuntime.cs` 的 `RequiredWindowsFiles`。`nvJitLink_120_0.dll` 是 cuBLAS 的相依，所以一併放入 `sam-cuda`。

下載後的 zip 快取在 `D:\VzAiStudio_runs\sam-gpu-runtime-cache\`。DLL 只放到 `%LOCALAPPDATA%\VzAiStudio\runtime\sam-cuda`。

## 步驟 c2：SAM 權重

完整測試後，腳本會從 https://huggingface.co/enzim/MobileSAM-ONNX（Apache-2.0）下載 encoder.onnx／decoder.onnx 到 %LOCALAPPDATA%\VzAiStudio\models\sam\，核對 SHA256，並把 docs\sam.example.json 複製成 sam.json。

## 介面驗收建議

在驗收分支建置出的程式上檢查：

- 檢視 → 即時記錄，以及 Ctrl+L、F12。
- 分割標注的「清空目前影像標注」與「清空此節點全部標注」。
- 影像 → 公開資料集匯入／預訓練與授權。
- 分割訓練參數裡的「從既有模型初始化（母模型微調）」。
- 圖庫的小圖／詳細切換，以及上下鍵切圖。
- SAM 智能標注按鈕。沒有權重時應顯示找不到權重，不應假裝已載入。沒有 GPU 時應顯示繁中 CPU 回退，且不崩潰。

確認沒問題之前，不要把驗收分支併回 `main`，也不要 push 到 `main`。
