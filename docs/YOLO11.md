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

## 不要提交的檔案

請勿把 `*.pt`、TorchScript、客戶影像或金鑰提交進 git。`.gitignore` 已排除 `*.pt`。
