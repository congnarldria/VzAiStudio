# PatchCore 良品異常偵測

非監督分割與非監督分類的「模型模式」可選 **PatchCore 良品記憶庫**。只用標為 OK 的影像建立特徵記憶庫，沒有 epoch 訓練。

## 權重放置

骨幹權重不在儲存庫內。依序尋找 `<根目錄>/patchcore/<backbone>.vzbb`：

1. 環境變數 `VZ_WEIGHTS_DIR`
2. 程式目錄下的 `weights`
3. `%LOCALAPPDATA%\VzAiStudio\weights`
4. `D:\third_party\vz-weights`

也可以在工作台按「指定權重...」選擇。找不到時會拒絕訓練，不會改用隨機權重。

| 檔案 | 來源 | 來源 SHA256 | 轉檔後 SHA256 |
|---|---|---|---|
| resnet18.vzbb | https://download.pytorch.org/models/resnet18-f37072fd.pth | f37072fd47e89c5e827621c5baffa7500819f7896bbacec160b1a16c560e07ec | f0a91d2682b7b40f9cfb14bc0070e3dfc18d226637940d258b4eac11b4032232 |
| wide_resnet50_2.vzbb | https://download.pytorch.org/models/wide_resnet50_2-95faca4d.pth | 95faca4d11227dddf8633dbb5ff6c8a9003c1aa5b8945c73834b8007b10950b8 | 02e813094d5060f401f1685dbfa8836e9c555a85f18638d8de2b342e7aac44c2 |

授權：torchvision 為 BSD-3-Clause。torchvision 另提醒預訓練權重可能受訓練資料（ImageNet-1K）條款影響，見 `THIRD_PARTY_NOTICES`。轉檔只保留 conv1～layer3 並折疊 BatchNorm。C++ 前向輸出與 torchvision 的最大絕對差小於 1e-6。

## 演算法與預設值

1. 保留長寬比縮放到約 65,536 像素（例如 256×256、512×128），縮小時抗鋸齒。可手動指定寬高。
2. 取 layer2、layer3 特徵，做 3×3 平均池化，layer3 放大後與 layer2 合併。
3. 以固定隨機投影降維：ResNet18 由 384 降到 192，WideResNet50 由 1536 降到 256。
4. 候選特徵上限為 GPU 150,000、CPU 60,000，超過時每張圖等比例隨機抽取。
5. greedy k-center coreset，預設比例 0.1，上限 3,000 筆。
6. 推論時取每個位置到記憶庫的最近歐氏距離，在特徵格點上做高斯平滑。
7. 最多抽 40 張 OK 圖做留一校準。門檻 T＝max(第 95 百分位, 平均＋2 倍標準差)×1.05。
8. 線性映射到 0～1，T 對應 0.5。影像得分就是熱圖最大值，因此沿用既有閾值、後處理與評估。訓練成功後工作台會把閾值重設為 0.5。

資料增強只支援水平翻轉、垂直翻轉與旋轉 180°。

與 Anomalib 的差異：不使用 9 近鄰重新加權，讓影像得分和缺陷區域一致；加了特徵降維與記憶庫上限；門檻只由 OK 圖估計。

## 行為

- 少於 3 張 OK 圖時改用次近鄰距離粗估門檻，建議至少 20 張。
- 中途停止不會覆寫既有模型。沒有中斷續訓。API 的增量訓練會把新特徵併入原記憶庫再重新取樣。
- 1ch 與 3ch 都可輸入。全部訓練圖為 1ch 時模型記為灰階。原生 JSON 組態可加 `stride`（每列位元組數）。
- CPU 與 GPU 一律使用 FP32。舊版原生 DLL 會在訓練前被擋下。
- 非監督分類與分割共用同一套引擎，沿用 `vz_train_unsuper_*`／`vz_infer_unsuper_*`，沒有新增 C API。

## 檔案格式

容器為 8 位元組 `VZPATCH1`、4 位元組小端序標頭長度、UTF-8 JSON 標頭，接著依標頭 `tensors` 順序排列 little-endian float32。

訓練設定的 `modelMode` 增加 `PatchCore`，參數放在 `patchCore`。訓練後的 `model.vzuseg.pt`／`model.vzucls.pt` 內含骨幹、投影矩陣、記憶庫與校準值，產線不需要另外的權重。`model-meta.json` 的 `architecture` 為 `patchcore`。

## 限制

- 適合外觀穩定的工件。工件在畫面中很小時應先裁切。
- 與 OK 圖很接近的缺陷可能漏檢，請用實際 NG 圖在得分分布圖上調整閾值。
- EfficientAD 是另一個可選演算法，見 `docs/EFFICIENTAD.md`。
