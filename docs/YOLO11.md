# YOLO11 偵測與實例分割

VzAiStudio 可在檢測節點選用 **YOLO11n／YOLO11s**，在分割節點選用 **YOLO11n-seg／YOLO11s-seg**。訓練與推論都在單一原生庫 `VzAiStudio.Native` 內以 LibTorch C++ 執行。產品執行時**不**呼叫 Python，也**不**依賴 `ultralytics`。

Python 只用於一次性轉檔腳本 `tools/convert_yolo_torchscript.py`。

## 授權

- 本倉庫以 **GNU Affero General Public License v3.0（AGPL-3.0）** 釋出。
- Ultralytics YOLO11 **程式碼與官方權重**同樣是 **AGPL-3.0**。
- 本倉庫**不**散布 YOLO 權重、TorchScript 或任何 `.pt` 檔。請使用者自行下載官方權重並遵守 AGPL-3.0。

官方來源：

- 程式：<https://github.com/ultralytics/ultralytics>
- 權重發布：<https://github.com/ultralytics/assets/releases/tag/v8.3.0>

## 權重放置位置

Windows：

```
%LOCALAPPDATA%\VzAiStudio\models\yolo\
```

Linux（本開發環境與無 `LOCALAPPDATA` 時）：

```
~/.local/share/VzAiStudio/models/yolo/
```

可用環境變數 `VZ_YOLO_MODELS_DIR` 覆寫目錄。

缺少權重或尚未轉檔時，訓練視窗會以繁體中文提示上述路徑、來源網址與 SHA256，並停用開始訓練。不會產生假曲線或假框。

## 官方權重與 SHA256

請從下列網址下載，並核對 SHA256。雜湊不符時產品會拒絕載入。

| 檔名 | 網址 | SHA256 |
|---|---|---|
| `yolo11n.pt` | https://github.com/ultralytics/assets/releases/download/v8.3.0/yolo11n.pt | `0ebbc80d4a7680d14987a577cd21342b65ecfd94632bd9a8da63ae6417644ee1` |
| `yolo11s.pt` | https://github.com/ultralytics/assets/releases/download/v8.3.0/yolo11s.pt | `85a76fe86dd8afe384648546b56a7a78580c7cb7b404fc595f97969322d502d5` |
| `yolo11n-seg.pt` | https://github.com/ultralytics/assets/releases/download/v8.3.0/yolo11n-seg.pt | `55ed65c56c91713d23e8402371c6c49a6fd84f257f7dce452e8d70e41dcbe152` |
| `yolo11s-seg.pt` | https://github.com/ultralytics/assets/releases/download/v8.3.0/yolo11s-seg.pt | `1caa81c0195412efa411b632bcfb8c184939dddb6ae41f6a80c41b211ff257c3` |

授權皆為 AGPL-3.0。

## 轉檔

轉檔環境需要 Python、PyTorch 2.9.1 與 ultralytics（僅轉檔用）：

```
pip install -r tools/requirements-yolo-convert.txt
python tools/convert_yolo_torchscript.py --variant n --download
python tools/convert_yolo_torchscript.py --variant s --download
python tools/convert_yolo_torchscript.py --variant n-seg --download
python tools/convert_yolo_torchscript.py --variant s-seg --download
```

轉檔會：

1. 下載或讀取官方 `.pt`，核對 SHA256。
2. 保留 COCO 80 類與 3 通道輸入。
3. 輸出推論用與訓練用兩種 TorchScript。訓練用模組在啟用梯度下記錄，並關閉 in-place 激活。
4. 寫入 sidecar JSON（來源網址、SHA256、授權）。

產物檔名：

| 架構 | 推論用 | 訓練用 |
|---|---|---|
| YOLO11n | `Yolo11n.infer.torchscript.pt` | `Yolo11n.train.torchscript.pt` |
| YOLO11s | `Yolo11s.infer.torchscript.pt` | `Yolo11s.train.torchscript.pt` |
| YOLO11n-seg | `Yolo11nSeg.infer.torchscript.pt` | `Yolo11nSeg.train.torchscript.pt` |
| YOLO11s-seg | `Yolo11sSeg.infer.torchscript.pt` | `Yolo11sSeg.train.torchscript.pt` |

類別數不在轉檔時改寫。訓練開始時 LibTorch 依節點類別數重建分類頭最後一層卷積。灰階專案在載入時把第一層 3 通道卷積沿輸入通道平均成 1 通道。

## 推論

- 前處理：letterbox，空白填 114，輸入固定 640×640。
- 偵測：DFL（`reg_max=16`）解碼、依分數過濾、NMS，輸出既有檢測流程的 `classId`／`score`／`x`／`y`／`w`／`h`。類別編號從 1 起算。
- 分割：以 32 個 mask 原型與係數組合個體遮罩，再寫入既有分割機率圖。後續連通元件仍可產出個體 rect 與缺陷 rect。
- 分割節點的 `numClasses` 含背景，YOLO 前景類別數為 `numClasses - 1`。
- CPU 使用 FP32。Auto 在沒有可用 CUDA 時回退 CPU，並顯示既有繁體中文狀態。沒有 `nvcuda.dll` 不得崩潰。

訓練完成後的節點權重仍是 `model.vzdet.pt`／`model.vzseg.pt`，可走既有流程匯出 `.vzmodel` 與 SDK 推論。

訓練用 TorchScript 是在 **train 模式**描跡的，BatchNorm 的 `training` 旗標會被寫死。訓練後即使呼叫 `eval()`，推論仍可能用當批統計並改寫 `running_mean`。因此訓練結束時會把權重載回 **eval 模式**描跡的推論產物再存檔；續訓則重新載入訓練用 TorchScript，再複製檢查點權重。推論時同一張圖的 batch 1 與 batch 2 logits 差必須小於 `1e-3`，且 `running_mean` 不可改變。

## 微調

LibTorch 實作：

- TaskAlignedAssigner
- 分類 BCE
- CIoU 框損失
- DFL 損失
- 分割 mask BCE 與 Dice

資料增強：水平／垂直翻轉、縮放平移、HSV／亮度。訓練 JSON 預設開啟 Mosaic（樣本少於 4 張時自動略過）。自我測試為求穩定關閉 Mosaic。

進度、停止按鈕與即時記錄沿用既有訓練機制。

## CPU-only

YOLO11 與其他模組相同：可選 Auto／CUDA／CPU。CPU 強制 FP32。請使用 LibTorch 2.9.1（Windows 產品文件記載 `+cu126`；無顯卡可用 CPU 套件）。不要編譯任何 `.cu`。

## RTX 2080 Ti 今晚驗收

本節給 `DESKTOP-VBD690S`（RTX 2080 Ti、LibTorch `2.9.1+cu126` 在 `D:\third_party\libtorch`）今晚驗收用。請在 **stage5-yolo** 上操作。不要開 PR，不要 force push。

### 1. 取得程式與轉檔

```bat
git fetch origin stage5-yolo
git checkout stage5-yolo
git pull origin stage5-yolo
```

若 `%LOCALAPPDATA%\VzAiStudio\models\yolo\` 還沒有 TorchScript：

```bat
pip install -r tools/requirements-yolo-convert.txt
python tools/convert_yolo_torchscript.py --variant n --download
python tools/convert_yolo_torchscript.py --variant n-seg --download
```

預期：目錄內出現 `Yolo11n.infer.torchscript.pt`、`Yolo11n.train.torchscript.pt`、`Yolo11nSeg.infer.torchscript.pt`、`Yolo11nSeg.train.torchscript.pt`，且官方 `.pt` 的 SHA256 與上文表格一致。

### 2. 建置原生庫與 C#

```bat
cmake -S src/VzAiStudio.Native -B build/native -G "Visual Studio 18 2026" -A x64 -DVZ_LIBTORCH_DIR=D:/third_party/libtorch
cmake --build build/native --config Release
dotnet build src/VzAiStudio.App/VzAiStudio.App.csproj -c Release
dotnet build tests/VzAiStudio.YoloTests/VzAiStudio.YoloTests.csproj -c Release
```

預期：原生與 C# 都是 **0 錯誤**。把 `build\native\Release\VzAiStudio.Native.dll` 複製到測試輸出目錄，並把 `D:\third_party\libtorch\lib` 加入 `PATH`，或設定 `VZ_LIBTORCH_DIR=D:\third_party\libtorch`。

### 3. 先確認 CUDA 探測

啟動工作站後按「重新探測 GPU／LibTorch」。

預期：

- 有驅動與 CUDA 版 LibTorch 時，狀態應顯示可用 CUDA，裝置名稱含 NVIDIA／2080。
- 若改選 **CPU**，訓練與推論都走 FP32。
- 若改選 **Auto** 且暫時拿掉驅動，應自動回退 CPU，並顯示「未偵測到可用 CUDA 顯卡，自動改用 CPU 執行」。沒有 `nvcuda.dll` 不得崩潰。

### 4. 跑 YOLO 原生自我測試（CUDA）

```bat
dotnet test tests/VzAiStudio.YoloTests/VzAiStudio.YoloTests.csproj -c Release --filter "FullyQualifiedName~Yolo11DetectionTests" --logger "console;verbosity=detailed"
```

這組測試預設走 CPU。今晚 CUDA 驗收請再對原生庫呼叫：

```text
vz_run_detection_self_test("{\"workDir\":\"D:/tmp/vz-yolo-cuda\",\"device\":\"cuda\",\"yolo\":true}")
vz_run_detection_self_test("{\"workDir\":\"D:/tmp/vz-yolo-bn-cuda\",\"device\":\"cuda\",\"yolo\":true,\"bnEval\":true}")
```

預期 JSON 重點：

- `"ok":true`
- 分類頭梯度 `"allNonzero":true`
- 合成偵測 `lastLoss` 小於 `firstLoss`
- 3 通道與 1 通道推論都有候選框
- `"bnEval"` 內 `batch1vsBatch2LogitDiff` **小於 1e-3**，`runningMeanDelta` **等於 0**，`runningMeanCount` 大於 0
- 分割合成訓練 loss 下降，1／3 通道推論完成
- CUDA 路徑的 `device` 為 CUDA；CPU 對照組為 CPU

BatchNorm 專項也可只跑：

```bat
dotnet test tests/VzAiStudio.YoloTests/VzAiStudio.YoloTests.csproj -c Release --filter "FullyQualifiedName~NativeBnEval_AfterTrain_BatchInvariantAndRunningMeanFrozen" --logger "console;verbosity=detailed"
```

預期：測試通過，輸出含 `batch1vsBatch2LogitDiff` 小於 1e-3、`runningMeanDelta` 為 0。

### 5. 工作站畫面

1. 開檢測節點訓練視窗，模型選 **YOLO11n**。
2. 若故意把權重目錄改名，應看到繁體中文提示，寫明要放到 `%LOCALAPPDATA%\VzAiStudio\models\yolo\`，且開始訓練停用。
3. 權重就緒後，用少量已標註圖、裝置選 **CUDA**、訓練數輪。預期出現真實 loss 曲線，停止鈕可用，即時記錄有進度。
4. 訓練完對同一張圖推論。預期出現真實框，不是假框。
5. 分割節點改選 **YOLO11n-seg**，同樣確認缺權重提示、CUDA 訓練與推論遮罩。
6. 匯出 `.vzmodel` 後用 SDK 推論，個體 rect／缺陷 rect 應來自真實結果。

### 6. 今晚不必做的事

- 不要在驗收時重跑長時間完整資料集訓練。
- 不要把權重、DLL 或客戶影像提交進 git。
- 雲端 CPU 環境沒有 RTX 2080 Ti，CUDA 數字以這台 Windows 實機為準。

## 不要提交的檔案

請勿把 `*.pt`、TorchScript、客戶影像或金鑰提交進 git。`.gitignore` 已排除 `*.pt`。
