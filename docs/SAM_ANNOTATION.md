# SAM 智能標注

分割標注畫面可用 SAM（Segment Anything）依正點、負點或框產生遮罩草稿。草稿不會立刻寫入標注：可接受、用筆刷／橡皮擦修正，或捨棄。接受後寫入目前類別，顏色沿用專案標註色（預設綠 `#2ECC71`）。

產品執行時只用 C# 與 Microsoft.ML.OnnxRuntime，不呼叫 Python、PySide6 或 Rust。

## 權重（使用者自行下載，不進 git）

權重與 `sam.json` 放到：

```
%LOCALAPPDATA%\VzAiStudio\models\sam\
```

也可設環境變數 `VZ_SAM_MODELS_DIR` 指向同一結構的資料夾。找不到檔案、授權不允許商用、或 SHA256 不符時，SAM 按鈕會停用，旁邊顯示原因，不會假裝已載入。

建議使用 Apache-2.0 的 MobileSAM ONNX（CPU 也跑得動）：

| 檔案 | 來源 | SHA256 |
|---|---|---|
| encoder.onnx | https://huggingface.co/enzim/MobileSAM-ONNX | f04642fac98b9b61597adec652b3f94f5165fafdcb2d2f6cda50615dcf075c2e |
| decoder.onnx | https://huggingface.co/enzim/MobileSAM-ONNX | b2f74183732e1bd499ec8087d8338f4bcd46272dde4d927831ad6488ccd622c0 |

原始模型：

- MobileSAM：https://github.com/ChaoningZhang/MobileSAM ，權重 `weights/mobile_sam.pt`，授權 Apache-2.0
- Segment Anything（SAM）：https://github.com/facebookresearch/segment-anything ，授權 Apache-2.0
- EfficientSAM：https://github.com/yformer/EfficientSAM ，授權 Apache-2.0

把 `docs/sam.example.json` 複製成上述資料夾的 `sam.json`。若改用其他允許商用的匯出檔，請一併改檔名、SHA256、來源 URL 與 `encoderInput`（`normalized` 或 `raw255`）。

只接受 Apache-2.0、MIT、BSD-2-Clause、BSD-3-Clause。含非商業（NC）條款的權重會被拒絕。

## 操作

1. 按左側「SAM 智能標注」。
2. 左鍵點正點（綠＋），右鍵或 Shift＋左鍵點負點（紅－），左鍵拖曳拉框。
3. 第一次處理該影像時會跑 encoder，進度列可按停止。之後同一張圖只跑 decoder。
4. 草稿出現後，可改選筆刷／橡皮擦修正草稿。
5. Enter 或「接受草稿」寫入目前類別；Shift＋Enter 從目前類別扣除；Esc 或「捨棄草稿」取消。

## 裝置

- 預設 CPU 執行提供者，FP32。
- 硬體設定為 Auto／CUDA 且偵測到 `nvcuda.dll`（Linux 為 libcuda）時才嘗試 CUDA。
- CUDA 工作階段建立失敗會回退 CPU，並以繁體中文顯示狀態。沒有 NVIDIA 驅動不得崩潰。
- 目前 NuGet 參考是 CPU 版 `Microsoft.ML.OnnxRuntime`。若要真的走 CUDA，需改參考 `Microsoft.ML.OnnxRuntime.Gpu`（不可與 CPU 套件同時參考），並自行安裝對應 CUDA／cuDNN。即使換成 GPU 套件，SAM 仍預設先建立 CPU；CUDA 失敗一樣回退。

Linux 建置請用：

```
dotnet build -p:EnableWindowsTargeting=true
```

不要把 `EnableWindowsTargeting` 寫進 `.csproj`，目標框架維持 `net10.0-windows`。
