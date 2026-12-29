# EfficientAD 良品異常偵測

非監督分割與非監督分類的「模型模式」可選 **EfficientAD**，與 PatchCore 並列。只用標為 OK 的影像訓練 student 與 autoencoder。teacher 是凍結的 ImageNet 蒸餾 PDN。

論文：Batzner、Heckler、König，*EfficientAD: Accurate Visual Anomaly Detection at Millisecond-Level Latencies*，arXiv 2303.14535。

## 權重放置

teacher 權重不在儲存庫內。請自行下載後轉成 `.vzead`，放到：

1. `%LOCALAPPDATA%\VzAiStudio\models\efficientad\`（建議）
2. 環境變數 `VZ_WEIGHTS_DIR` 下的 `efficientad`
3. 程式目錄下的 `weights\efficientad`
4. `%LOCALAPPDATA%\VzAiStudio\weights\efficientad`

檔名：`teacher_small.vzead`、`teacher_medium.vzead`。也可以在工作台按「指定權重...」。找不到時訓練按鈕停用，並說明原因，不會改用隨機權重。

| 檔案 | 來源 | SHA256 |
|---|---|---|
| efficientad_pretrained_weights.zip | https://github.com/open-edge-platform/anomalib/releases/download/efficientad_pretrained_weights/efficientad_pretrained_weights.zip | c09aeaa2b33f244b3261a5efdaeae8f8284a949470a4c5a526c61275fe62684a |
| pretrained_teacher_small.pth | 上述 zip | a16ded54719674435576aee641152616a640dfc6dc2b83115dab6e226610ae7d |
| pretrained_teacher_medium.pth | 上述 zip | f7356663c8e00ada12ae01fb8c8aad0a1de2f800f8eadf252a46d29bbdfdf718 |
| teacher_small.vzead | 由上述 small.pth 轉出 | 029fc7e12f434376fdb60527639ca267173abdc8df62c6ee596cb950cd3c0d4f |
| teacher_medium.vzead | 由上述 medium.pth 轉出 | 0e201fd6f89534ea7c1639beef4fa2b7a65b5e7d6599f0c94e9bf42807f2f23c |

授權：Anomalib 原始碼與該 GitHub Release 由 Intel 以 Apache-2.0 提供。權重最初來自 Apache-2.0 的 https://github.com/nelson1425/EfficientAD 。teacher 以 ImageNet 蒸餾，ImageNet-1K 本身另有資料條款，出貨前建議由負責授權的人員確認。詳見 `THIRD_PARTY_NOTICES`。

轉檔（產品不依賴 Python）：

```text
python tools/convert_efficientad_teacher.py --zip efficientad_pretrained_weights.zip
python tools/convert_efficientad_teacher.py --pth pretrained_teacher_small.pth --size small --out teacher_small.vzead
python tools/convert_efficientad_teacher.py --pth pretrained_teacher_medium.pth --size medium --out teacher_medium.vzead
```

## 演算法與預設值

1. 預設 EfficientAD-S，可選 M。輸入預設 256×256。
2. 灰階影像以 1 通道原生進入網路；teacher 第一層卷積把 3 通道權重平均成 1 通道。
3. 訓練前用 OK 圖計算 teacher 特徵的通道平均與標準差。
4. 只用 OK 圖訓練。論文中的 ImageNette 懲罰項未使用，因為本產品非監督訓練只收 OK 圖，也不下載額外資料集。
5. 推論熱圖 = 0.5×（teacher-student）+ 0.5×（student-autoencoder）。
6. 以 OK 圖熱圖的 0.9 與 0.995 分位數做正規化，再線性映射到 0～1，校準門檻對應 0.5。影像得分是熱圖最大值。
7. CPU 與 GPU 一律 FP32。Auto 在沒有 CUDA 時回退 CPU。

資料增強支援水平翻轉、垂直翻轉與旋轉 180°。沒有中斷續訓。

## 檔案格式

容器為 8 位元組 `VZEFFAD1`、4 位元組小端序標頭長度、UTF-8 JSON 標頭，接著依標頭 `tensors` 順序排列 little-endian float32。訓練後的 `model.vzuseg.pt`／`model.vzucls.pt` 已含 teacher、student、autoencoder 與分位數，產線不需要另外的 teacher 檔。

訓練設定的 `modelMode` 增加 `EfficientAd`，參數放在 `efficientAd`。`model-meta.json` 的 `architecture` 為 `efficientad`。

## 限制

- 完整品質需要較多訓練步數；雲端只跑合成小圖的煙霧測試。
- 與 OK 圖很接近的缺陷可能漏檢，請用實際 NG 圖調整閾值。
