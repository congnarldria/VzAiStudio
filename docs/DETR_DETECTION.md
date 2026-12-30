# 檢測節點：RT-DETR 與 D-FINE

檢測節點可選新一代 DETR 系架構：

- **RT-DETR-R18**（官方倉庫 [lyuwenyu/RT-DETR](https://github.com/lyuwenyu/RT-DETR)，Apache-2.0）
- **D-FINE-N**（官方倉庫 [Peterande/D-FINE](https://github.com/Peterande/D-FINE)，Apache-2.0）

產品執行時只用 C# 與 LibTorch C++。一次性權重轉換可用 Python，腳本在 `tools/convert_detr_torchscript.py`，產品不依賴它。

既有 Simple／Medium／Complex CenterNet 路徑不變。

## 權重（使用者自行下載，不進 git）

放到：

```
%LOCALAPPDATA%\VzAiStudio\models\detr\
```

也可設環境變數 `VZ_DETR_MODELS_DIR`。只接受下列官方 COCO 權重。Objects365 權重不列入，因為資料集條款另計。禁用 Ultralytics 程式與權重。

| 架構 | 檔名 | 來源 URL | 授權 | SHA256 |
|---|---|---|---|---|
| RT-DETR-R18 | `rtdetr_r18vd_dec3_6x_coco_from_paddle.pth` | https://github.com/lyuwenyu/storage/releases/download/v0.1/rtdetr_r18vd_dec3_6x_coco_from_paddle.pth | Apache-2.0 | `3ba8b5c909c9a1c4f21e96d0a7251ab1a485093955ca327d0061fef8d33c66f0` |
| D-FINE-N | `dfine_n_coco.pth` | https://github.com/Peterande/storage/releases/download/dfinev1.0/dfine_n_coco.pth | Apache-2.0 | `41973938d2784d38a9836990d805b8392855ebf611aba55f0f7add90e110744c` |

缺檔、SHA256 不符、或尚未轉成 TorchScript 時，訓練與速度預估會停用，並顯示原因。不會假裝已載入。

舊版 `{Architecture}_c{類別數}_ch{通道}.torchscript.pt` 已不再使用。請用新指令重新轉檔。

## 一次性轉換

轉換需要官方原始碼（腳本可自動 clone 到使用者快取，不進入本倉庫）以及與產品相同的 PyTorch 2.9.1：

```
pip install -r tools/requirements-detr-convert.txt
python tools/convert_detr_torchscript.py --family dfine --variant n
python tools/convert_detr_torchscript.py --family rtdetr --variant r18vd
```

轉檔保留官方 COCO 80 類與 3 通道，不必依檢測節點類別數或灰階重複轉檔。

轉換產物：

- `{Architecture}.infer.torchscript.pt`：推論用，只輸出最終分類與框
- `{Architecture}.train.torchscript.pt`：訓練用，另外輸出各 decoder 層、D-FINE pre 層與編碼器 top-k 的分類／框。描跡前會關閉 in-place 激活、把 D-FINE 積分投影固定成 buffer，並依官方 DETR 做法凍結 BatchNorm，避免推論時用當批統計或改寫 `running_mean`。D-FINE 的 anchors 會依 batch 重複，batch=2 可以前向。

## 訓練與推論

- 輸入固定 640×640，與官方 `eval_spatial_size` 及 TorchScript 描跡尺寸一致。自訂寬高不會套用到 DETR。
- 訓練開始時，LibTorch 依檢測節點類別數重建 `enc_score_head`、各層 `dec_score_head` 與 `denoising_class_embed`，並固定亂數種子。
- 灰階在載入時把第一層 3 通道卷積權重沿輸入通道平均成 1 通道。
- 微調損失包含最終層、各 decoder 輔助層、D-FINE pre 層與編碼器輸出；每一組都做匈牙利匹配，以及 focal／L1／GIoU。這樣 `enc_score_head` 才會有梯度，top-k 查詢挑選才會跟著學。
- 載入訓練用模組後會先做一次無梯度前向，避免 D-FINE TorchScript 在連續反向傳播時尺寸不符。
- 可選只微調偵測頭，或微調全網。產品預設學習率為全網 `0.0001`、只微調頭 `0.0002`，骨幹為全網學習率的 `0.1` 倍，前兩輪 warmup。損失依官方做法對 focal／L1／GIoU 按 GT 數歸一。官方完整訓練流程（多尺度、denoising、EMA 等）尚未移植。
- 灰階檢查點若收到 3 通道影像，推論會先轉成灰階再跑。
- Linux 與 Windows 都可執行原生測試：建置 `vz_detr_self_test`（內部呼叫 `vz_run_detr_self_test`），或執行 `python tools/run_detr_self_test.py`。需提供 `modelsDir` 或 `VZ_DETR_MODELS_DIR`。它會對 RT-DETR／D-FINE 的彩色與灰階各跑 gradCheck、產品預設 20 epoch／batch 4 合成資料收斂，並檢查訓練後檢查點 batch 1／batch 2 logits 差小於 `1e-3` 且 `running_mean` 不變。
- 輸出框與分數走既有檢測結果顯示、NMS、mAP／檢出／過殺評估、`.vzmodel` 整條流程匯出，以及 SDK `Run` 回傳的每個框 `rect`。
- CPU 使用 FP32。Auto 在沒有 CUDA 時回退 CPU。

## 完成度

已完成：官方權重轉換、訓練用輔助輸出、LibTorch 推論、載入時重建分類頭與灰階、含編碼器輔助損失的微調、既有檢測後處理與匯出接線。

未完成：把官方 Python 訓練器整份移植成 C++（含 denoising 與多尺度）；更大的 R34／R50／D-FINE-S 以上變體。
