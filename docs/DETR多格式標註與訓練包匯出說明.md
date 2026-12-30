# DETR 多格式標註匯出與一鍵訓練包使用說明

本文件說明 VzAiStudio 在 `feature/detr-export` 分支新增的兩項匯出功能：

1. **多格式標註匯出**：保留並沿用既有 `AnnotationInterchangeService`（Mask PNG、YOLO 檢測、COCO 檢測），新增 **COCO 分割（Mask 轉無失真多邊形／RLE 保底）** 與 **YOLO 分割（YOLO-Seg 多邊形）**。
2. **一鍵匯出 DETR 訓練包**：將專案影像與標註依設定比例與固定種子確定性切分，直接輸出可直接訓練的資料夾與設定檔，支援 **RF-DETR / RF-DETR-Seg** 與 **D-FINE / DEIM / RT-DETRv2 / RT-DETRv4**。

兩項功能皆僅透過既有 API 唯讀專案標註，不更動 VzAiStudio 內部標註存檔格式。

---

## 一、UI 操作步驟

1. 開啟已標註的 VzAiStudio 專案。
2. 點選上方選單：**批量標註匯入／匯出（Mask PNG／YOLO／COCO）**。
3. **多格式標註匯出**：
   - 選擇「目標模組」（分割或檢測）與「格式」：
     - `Mask PNG（分割）`：沿用既有 `ExportMaskPng`。
     - `YOLO（檢測）`：沿用既有 `ExportYolo`。
     - `COCO（檢測）`：沿用既有 `ExportCoco`，輸出 `instances.json`。
     - `COCO 分割（Mask 轉多邊形／RLE）`：輸出 `instances_segmentation.json`。
     - `YOLO 分割（多邊形）`：輸出每張圖的正規化多邊形 `.txt` 與 `classes.txt`。
   - 按「匯出」並選擇輸出資料夾。
4. **一鍵匯出 DETR 訓練包**：
   - 在同一視窗按下「**一鍵匯出 DETR 訓練包...**」。
   - 選擇來源模組（檢測或分割）、目標訓練框架結構、訓練集比例（預設 `0.8`）、測試集比例（預設 `0.0`，僅 RF-DETR 適用）與隨機種子（預設 `42`）。
   - 按「選擇輸出資料夾並匯出」即可完成打包。

---

## 二、小缺陷不失真設計（COCO 分割）

螺絲牙傷與紅鏽常出現極細微（1×1 像素或 1px 細線）或帶孔洞的缺陷。本實作（`MaskContourTracer`）採以下策略：

- **像素格線邊界追蹤（Grid-Edge Boundary Tracing）**：沿像素角點格線 `(x, y) .. (x+1, y+1)` 追蹤前景與背景有向邊界，並只移除嚴格共線的中間點（零幾何誤差）。即使是 1×1 像素點也會輸出精確單位正方形（4 頂點、8 座標），不會退化或消失。
- **反柵格化 IoU 驗證與 RLE 保底**：匯出前會以 `pycocotools` 的多邊形聯集語意反柵格化並計算 IoU（門檻 `0.999`）。若區域含內孔（`pycocotools` 對多邊形清單採聯集而非 XOR）或反柵格化 IoU 低於門檻，會自動降級輸出精確的 **COCO 未壓縮 RLE**（欄優先／Fortran order，`iscrowd: 0`），確保像素 100% 無失真。

---

## 三、一鍵訓練包目錄結構與官方來源對照

### 1. RF-DETR / RF-DETR-Seg

```text
<輸出資料夾>/
├── train/
│   ├── _annotations.coco.json
│   └── <影像檔...>
├── valid/
│   ├── _annotations.coco.json
│   └── <影像檔...>
├── test/
│   ├── _annotations.coco.json
│   └── <影像檔...>
└── dataset_info.json
```

- 類別 ID 為連續 **1 起算**（`1 .. num_classes`）。
- 若測試集比例設為 `0`，會自動將 `valid` 鏡像至 `test`，避免訓練腳本在收尾評估找不到 `test/_annotations.coco.json`。
- 參考來源：RF-DETR 官方文件 [Dataset Formats](https://rfdetr.roboflow.com/learn/train/dataset-formats/)。

### 2. D-FINE / DEIM / RT-DETRv2 / RT-DETRv4

```text
<輸出資料夾>/
├── images/
│   ├── train/
│   └── val/
├── annotations/
│   ├── instances_train.json
│   └── instances_val.json
└── configs/
    ├── custom_detection.yml
    └── dataset_info.json
```

- 類別 ID 為連續 **0 起算**（`0 .. num_classes - 1`），且自動產生的 `configs/custom_detection.yml` 已寫入 `num_classes` 與 `remap_mscoco_category: False`。
- 原因：D-FINE、DEIM、RT-DETRv2 與 RT-DETRv4 的 `CocoDetection` 在 `remap_mscoco_category: False` 時直接將 `category_id` 作為 PyTorch 類別索引；若用 1 起算會觸發索引越界錯誤。
- 參考來源：
  - D-FINE：[`configs/dataset/custom_detection.yml`](https://github.com/Peterande/D-FINE/blob/master/configs/dataset/custom_detection.yml) 與 [`src/data/dataset/coco_dataset.py`](https://github.com/Peterande/D-FINE/blob/master/src/data/dataset/coco_dataset.py)
  - DEIM：[`configs/dataset/custom_detection.yml`](https://github.com/ShihuaHuang95/DEIM/blob/main/configs/dataset/custom_detection.yml)
  - RT-DETRv2：[`rtdetrv2_pytorch/configs/dataset/coco_detection.yml`](https://github.com/lyuwenyu/RT-DETR/blob/main/rtdetrv2_pytorch/configs/dataset/coco_detection.yml) 與 [`coco_dataset.py`](https://github.com/lyuwenyu/RT-DETR/blob/main/rtdetrv2_pytorch/src/data/dataset/coco_dataset.py)
  - RT-DETRv4：[`configs/dataset/custom_detection.yml`](https://github.com/RT-DETRs/RT-DETRv4/blob/main/configs/dataset/custom_detection.yml)
