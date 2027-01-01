# 檢測節點：RT-DETR 與 D-FINE

檢測節點可選新一代 DETR 系架構：

- **RT-DETR-R18**（官方倉庫 [lyuwenyu/RT-DETR](https://github.com/lyuwenyu/RT-DETR)，Apache-2.0）
- **D-FINE-N**（官方倉庫 [Peterande/D-FINE](https://github.com/Peterande/D-FINE)，Apache-2.0）

產品執行時只用 C# 與 LibTorch C++。一次性權重轉換可用 Python，腳本在 `tools/convert_detr_torchscript.py`，產品不依賴它。轉檔在 CPU 上描跡時，encoder／decoder 子模組圖會寫進 `device="cpu"`。載入時由 `move_script_module_to_device` 走訪所有子模組方法圖，把寫死的 Device 常數改成參照輸入張量的 `prim::device`。只搬 named attribute 或只改根模組 forward 不夠。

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
- 灰階訓練與推論把亮度複製成 R=G=B 三通道，保留官方 3 通道首層卷積。舊檢查點若首層已是 1 通道，載入時仍沿用單通道。
- 微調損失包含最終層、各 decoder 輔助層、D-FINE pre 層與編碼器輸出；每一組都做匈牙利匹配，以及 focal／L1／GIoU。這樣 `enc_score_head` 才會有梯度，top-k 查詢挑選才會跟著學。
- 載入訓練用模組後會先做一次無梯度前向，避免 D-FINE TorchScript 在連續反向傳播時尺寸不符。
- 可選只微調偵測頭，或微調全網。產品預設學習率為全網 `0.0001`、只微調頭 `0.0002`，骨幹為全網學習率的 `0.1` 倍，前兩輪 warmup。損失依官方做法對 focal／L1／GIoU 按 GT 數歸一。官方完整訓練流程（多尺度、denoising、EMA 等）尚未移植。
- 灰階檢查點若收到 3 通道影像，推論會先轉成灰階；新模型再複製成三通道，舊的 1 通道首層則維持單通道。
- Linux 與 Windows 都可執行原生測試：建置 `vz_detr_self_test`（內部呼叫 `vz_run_detr_self_test`），或執行 `python tools/run_detr_self_test.py`。需提供 `modelsDir` 或 `VZ_DETR_MODELS_DIR`。它會對 RT-DETR／D-FINE 的彩色與灰階各跑 gradCheck、產品預設 20 epoch／batch 4 合成資料收斂，並檢查訓練後檢查點 batch 1／batch 2 logits 差小於 `1e-3` 且 `running_mean` 不變。微調與自我測試都有逾時與取消，不可無限等待。JSON 可加 `onlyArchitecture`／`onlyChannelMode` 只跑單一案例。設 `VZ_GPUFIX_DIAG=1` 時，自我測試會把裝置、記憶體格式、每輪 loss 與推論框寫到 stderr，不改變門檻 0.3。一次對照請跑 [`scripts/diag_gpufix_2080ti.ps1`](../scripts/diag_gpufix_2080ti.ps1)。
- CPU 上可跑 `vz_run_jit_device_graph_self_test`：先產生含 `device="cpu"` 的小模組，確認掃描抓得到寫死常數；載入後改寫子模組圖，若仍有 Device 常數就失敗。有官方 TorchScript 時會一併檢查 RT-DETR／D-FINE。

## 載入時的裝置常數

官方 TorchScript 是在 CPU 描跡的。實際圖裡會出現：

```
%pos_embed.1 : Tensor = aten::to(..., device=cpu)
```

`torch::jit::load(..., map_location=cuda)` 只搬得動參數與部分常數張量，搬不動這種寫死的 Device。上一輪只搬 named attributes，所以 2080 Ti 仍會在微調時出現 `cuda:0 and cpu`。

載入後會：

1. `jit::load` 搭配 `map_location` 載到目標裝置
2. 搬參數、buffer、named attributes、圖內張量常數
3. 遞迴改寫所有子模組方法圖，把 Device 常數換成輸入張量的裝置
4. 再掃描一次，若還有寫死的 Device 常數就以繁中失敗

不必為了裝置常數重轉權重。若第 4 步仍失敗，才需要重轉。Windows 上不用 Python 檢查圖的方式：建置本倉庫的 `VzAiStudio.Native`（CMake，只編 C++，不編 `.cu`），然後呼叫 `vz_run_jit_device_graph_self_test`，JSON 帶 `modelsDir`。產品執行時不呼叫 Python。

- 輸出框與分數走既有檢測結果顯示、NMS、mAP／檢出／過殺評估、`.vzmodel` 整條流程匯出，以及 SDK `Run` 回傳的每個框 `rect`。
- CPU 使用 FP32。Auto 在沒有 CUDA 時回退 CPU。

## 完成度

已完成：官方權重轉換、訓練用輔助輸出、LibTorch 推論、載入時重建分類頭與灰階、含編碼器輔助損失的微調、既有檢測後處理與匯出接線。

未完成：把官方 Python 訓練器整份移植成 C++（含 denoising 與多尺度）；更大的 R34／R50／D-FINE-S 以上變體。
