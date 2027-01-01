# DETR 六大系列即時模型整合說明

本文件說明 VzAiStudio 已接入的六大即時 DETR 系列模型（**D-FINE、DEIM、RT-DETRv2、RT-DETRv4、RF-DETR、LW-DETR**）之選用方式、授權標註、單通道灰階／彩色影像處理、TorchScript 轉檔流程、以及 Windows 本機驗證指令。

> 本機外部模型與虛擬環境根目錄預設為 `D:\Models\DETR`（repo 以外，不進 git），可用環境變數 `VZ_DETR_EXTERNAL_ROOT` 覆寫；轉檔完成的 TorchScript 放置於 `%LOCALAPPDATA%\VzAiStudio\models\detr\`（可用 `VZ_DETR_MODELS_DIR` 覆寫）。產品執行時僅使用 C# 與 LibTorch C++，不呼叫 Python。

---

## 一、模型清冊與授權一覽

| 家族 | 支援尺寸（Enum） | 預設輸入 | 授權與備註 | 外部 venv（`D:\Models\DETR\` 下） |
|---|---|---:|---|---|
| **RT-DETR v1** | `RtDetrR18` | 640×640 | Apache-2.0（COCO；亦支援以 `--weights` 指定同架構 O365 替代權重） | `_shared_rtdetr_venv` |
| **D-FINE** | `DFineN` / `DFineS` / `DFineM` / `DFineL` / `DFineX` | 640×640 | Apache-2.0（COCO；亦支援以 `--weights` 指定同架構 O365／O365+COCO 替代權重） | `_shared_rtdetr_venv` |
| **DEIM v1** | `DeimN` / `DeimS` / `DeimM` / `DeimL` / `DeimX` | 640×640 | Apache-2.0（DEIM v1 D-FINE 骨幹 COCO 權重，不含 DEIMv2；X 版亦支援 O365→COCO 替代權重） | `_shared_rtdetr_venv` |
| **RT-DETRv2** | `RtDetrV2R18` / `R34` / `R50` / `R101` | 640×640 | Apache-2.0（COCO；R18/R50/R101 亦支援 COCO+O365 替代權重） | `_shared_rtdetr_venv` |
| **RT-DETRv4** | `RtDetrV4S` / `M` / `L` / `X` | 640×640 | 程式碼 Apache-2.0／**權重授權未明示**（蒸餾訓練依賴自訂授權 DINOv3 教師模型） | `_shared_rtdetr_venv` |
| **RF-DETR（檢測）** | `RfDetrNano` / `Small` / `Medium` / `Large` | 384 / 512 / 576 / 704 | **Apache-2.0**（輸入為 32 的倍數） | `RF-DETR\venv` |
| **RF-DETR（PML 檢測）** | `RfDetrAtto` / `Femto` / `Pico` / `XLarge` / `2XLarge` | 380 / 384 / 560 / 700 / 880 | **PML-1.0**（需 `rfdetr[plus]`；僅限廠內自用，對外散布前須移除或改授權） | `RF-DETR\venv` |
| **LW-DETR** | `LwDetrTiny` / `Small` / `Medium` / `Large` / `XLarge` | 640×640 | 程式碼 Apache-2.0／**公開權重經 Objects365 預訓練**；走純 PyTorch fallback，無須編譯 CUDA 擴充 | `LW-DETR\venv` |
| **RF-DETR-Seg（分割）** | `RfDetrSegNano` / `Small` / `Medium` / `Large` / `XLarge` / `2XLarge` | 312 / 384 / 432 / 504 / 624 / 768 | **Apache-2.0**（推論 C++ 路徑已接入分割模組；微調缺口見第五節） | `RF-DETR\venv` |

---

## 二、單通道灰階與彩色影像處理（兩階段螺絲檢測）

目標產線資料為兩階段分割／檢測流程（Seg1 透過 ViewConverter 裁切螺絲，Seg2 檢測缺陷），其中：
- **牙傷影像**：1 通道灰階（782×582）
- **紅鏽影像**：3 通道 RGB（658×492）

所有六大 DETR 模型在 VzAiStudio 內皆支援 **1 通道灰階** 與 **3 通道彩色**：
1. 轉檔時一律保留 3 通道輸入，**不需依類別數或灰階重複轉檔**。
2. **RF-DETR／LW-DETR** 的 ImageNet 正規化 `(x - mean) / std` 已於轉檔時數學等價折進第一層 `padding=0` 的 ViT patch embedding 卷積權重與偏置，因此與 RT-DETR／D-FINE／DEIM／RT-DETRv2／RT-DETRv4 一樣直接吃 `[0, 1]` 浮點影像。
3. LibTorch 載入時（`vz_detr_torch.cpp`），當節點設定為灰階或收到 1 通道影像時，會自動把第一層 3 通道卷積（包含 CNN `stem`/`conv1` 與 ViT `patch_embed`/`projection`）沿輸入通道平均成 1 通道。

---

## 三、如何選用、訓練與推論

1. **一次性轉檔**：在 Windows 電腦使用下方第四節指令，將官方 `.pth`／`.pt` 轉成 `<Arch>.infer.torchscript.pt` 與 `<Arch>.train.torchscript.pt`。
2. **在介面選擇模型**：開啟檢測訓練視窗，於「模型架構」下拉選單選取目標 DETR 模型（選項後方已標註授權與預設輸入尺寸）。若尚未轉檔，介面會顯示缺檔提示、權重授權與轉檔指令並停用開始按鈕。
3. **微調訓練**：支援「只微調偵測頭」或「微調全網」，LibTorch 載入時自動依檢測節點類別數重建分類頭（`enc_score_head`／`dec_score_head` 或 `class_embed`／`enc_out_class_embed`）並凍結 BatchNorm。
4. **推論與匯出**：推論輸出直接走既有檢測框後處理、NMS、mAP／檢出／過殺評估與 `.vzmodel` 流程匯出。

### 已知問題與本整合的自動處理
- **RT-DETRv4 GPU 裝置錯配**：官方 `hybrid_encoder.py` 以 `setattr` 存放 `pos_embed` 而未註冊為 buffer，在 GPU 上會報 `cuda:0` 與 `cpu` 混用。`tools/convert_detr_torchscript.py` 轉檔前會自動將 `pos_embed*` 轉為 PyTorch buffer，不改動官方 repo。
- **LW-DETR CUDA 擴充相依**：`tools/convert_detr_torchscript.py` 自動攔截 `MultiScaleDeformableAttention` 並改走官方內附的純 PyTorch `ms_deform_attn_core_pytorch`（`F.grid_sample`），且載入權重明確指定 `weights_only=False`，無須編譯 CUDA 擴充即可匯出 TorchScript。
- **`stage5-detrfix` 裝置常數掃描**：轉檔腳本內建與 `vz_jit_device.cpp` 一致的子模組圖掃描與 `batch=2` 動態批次檢查，確保載入至 RTX 2080 Ti CUDA 時不會殘留無法改寫的 `device="cpu"` 常數。

---

## 四、Windows 本機（DESKTOP-VBD690S）轉檔與單輪煙霧驗證指令

> 以下指令請在 PowerShell 執行（先設 `TORCH_HOME=D:\Models\DETR\_torch_cache`）。若要使用同架構的 O365 替代權重，加上 `--weights <路徑> --skip-hash` 即可。

```powershell
$env:TORCH_HOME = "D:ModelsDETR_torch_cache"
$env:VZ_DETR_EXTERNAL_ROOT = "D:ModelsDETR"
$OUT = "$env:LOCALAPPDATAVzAiStudiomodelsdetr"

# 1. D-FINE（M / L 優先實測）
D:ModelsDETR_shared_rtdetr_venvScriptspython.exe toolsconvert_detr_torchscript.py --family dfine --variant m --out-dir $OUT
D:ModelsDETR_shared_rtdetr_venvScriptspython.exe toolsconvert_detr_torchscript.py --family dfine --variant l --out-dir $OUT

# 2. DEIM v1（以 S 為例）
D:ModelsDETR_shared_rtdetr_venvScriptspython.exe toolsconvert_detr_torchscript.py --family deim --variant s --out-dir $OUT

# 3. RT-DETRv2（以 R18 為例）
D:ModelsDETR_shared_rtdetr_venvScriptspython.exe toolsconvert_detr_torchscript.py --family rtdetrv2 --variant r18vd --out-dir $OUT

# 4. RT-DETRv4（以 S 為例）
D:ModelsDETR_shared_rtdetr_venvScriptspython.exe toolsconvert_detr_torchscript.py --family rtdetrv4 --variant s --out-dir $OUT

# 5. RF-DETR 檢測（以 Small 與 Seg-Nano 為例）
D:ModelsDETRRF-DETRenvScriptspython.exe toolsconvert_detr_torchscript.py --family rfdetr --variant small --out-dir $OUT
D:ModelsDETRRF-DETRenvScriptspython.exe toolsconvert_detr_torchscript.py --family rfdetr-seg --variant nano --out-dir $OUT

# 6. LW-DETR（以 Tiny 為例，走純 PyTorch fallback）
D:ModelsDETRLW-DETRenvScriptspython.exe toolsconvert_detr_torchscript.py --family lwdetr --variant tiny --out-dir $OUT
```

### 單輪訓練煙霧測試（建置最新原生 DLL 後執行）
```powershell
# 1. 檢查所有已轉檔 TorchScript 是否通過 vz_jit_device 裝置改寫掃描
dotnet test testsVzAiStudio.TestsVzAiStudio.Tests.csproj --filter "DetrDetectionTests|DetrModelsCatalogTests"

# 2. 跑既有原生 DETR 自我測試（gradCheck + 合成資料收斂，可指定 cpu 或 cuda）
python toolsun_detr_self_test.py --models-dir $OUT --device cuda
```

---

## 五、RF-DETR-Seg 實例分割推論

分割訓練視窗的「模型架構」可選 `RfDetrSegNano`～`RfDetrSeg2XLarge`。原生路徑在 `vz_detr_seg_torch.cpp`：載入 `<Arch>.infer.torchscript.pt`，輸出 `(logits, boxes, masks)`，再解碼成每個實例的類別、分數、原圖框與二值遮罩。

- 彩色輸入維持 3 通道；1 通道灰階會複製成 3 通道後再送進模型。
- RF-DETR 以正方形拉伸對齊原圖，正規化 `cxcywh` 與低解析度遮罩會還原到原圖寬高。
- 實例遮罩會寫入既有分割機率圖，下游 OK/NG、缺陷面積與個體框沿用原流程；JSON 另含每個實例的 `maskRle`。
- 選取 RF-DETR-Seg 後按訓練，目前會安裝預訓練推論權重到節點，**不會**用分割標註做微調。
- 推論會依權重路徑、修改時間、檔案大小與裝置快取模型，CPU 與 CUDA 可同時常駐。快取命中不再重跑裝置改寫。
- 首次載入會先做一次假輸入暖機。JSON 分開記錄 `loadMs`、`warmupMs`、`preprocessMs`、`modelForwardMs`、`decodeMs`；`elapsedMs`／`forwardMs` 是暖機後的單張前向與解碼時間。
- CPU 加速：轉檔會另外產出 `<Arch>.cpu.infer.torchscript.pt` 與同名 `.json`。Nano 的 CPU 輸入是 168（12 的倍數）。CPU 推論若找得到這份權重就改用它；CUDA 仍用原本解析度。既有 312 的 TorchScript 不能直接改輸入尺寸。
- 自動預載：SDK 載入專案或模型封裝、一鍵推理、分割視窗開始推理、工廠模式開始推理時，會先載入 RF-DETR-Seg 並暖機。`.vzmodel` 流程仍沿用既有 Open 預熱。
- 預訓練權重若 logits 通道數大於產品前景類別數，會掃完全部通道；微調後通道數相符時才照產品類別解碼。通道數不足時誠實失敗，不默默截斷。
- 測試可用環境變數 `VZ_RFDETR_SEG_MODELS_DIR` 指定真正的權重目錄。找不到官方 TorchScript 時，自我測試會標示「略過」。
- **交件前必須用官方權重跑過 CPU 路徑**，不可只靠合成模型。`optimize_for_inference` 會讓 RF-DETR-Seg 子模組找不到 `forward`，不可套用。
- 有官方權重時，再用 COCO 範例圖確認有非空實例：

```powershell
$env:VZ_RFDETR_SEG_MODELS_DIR = "$env:LOCALAPPDATA\VzAiStudio\models\detr"
$env:VZ_RFDETR_SEG_SAMPLE_IMAGE = "D:\path\to\coco-sample.jpg"
dotnet test tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj -c Release --filter RfDetrSegNativeTests
```

### 2080 Ti 實測與已知限制

實測條件：`571e82c`、Nano、`numClasses=2`、快取命中、先暖機 3 次再跑 20 次。數字格式是「平均／最大」，單位 ms。測試圖是 COCO 640×480 和合成圖。

- CUDA：wall 平均 23.5～43.0。200 次裡有 199 次 ≤50，最大一次 59.07（合成灰階 112×112）。
- CPU：wall 平均 198～237，最大 324，沒有達到 150 ms 的目標。瓶頸在模型前向（約 197～232），解碼只占 0.07～17.65。
- 首次呼叫（含載入與暖機）：CPU 約 0.95～1.12 s，CUDA 約 1.19～1.31 s，會超過 1 秒上限。現在會在載入流程或開始檢測前自動預載／暖機，讓正式第一張不必再付這段時間。
- COCO 圖在 CPU 與 CUDA、彩色與灰階下都輸出 8～10 個非空且各自獨立的遮罩，尺寸等於原圖。
- 定位：可選的實驗架構，不影響現有的產線模型。後續待辦：微調訓練。CPU 加速與自動預載已另開分支處理，2080 Ti 需再依下方指令重測。
- 授權：RF-DETR-Seg Nano 是 Apache-2.0。

### 微調仍缺的項目

1. `tools/convert_detr_torchscript.py` 對 `rfdetr-seg` 目前只匯出 infer TorchScript，沒有可反向傳播的 train 圖。
2. 原生端尚未實作：語意 Mask PNG 連通元件轉實例框＋遮罩、Hungarian 匹配、分類／框／mask 的 BCE＋Dice 損失。
3. 尚未依分割節點類別數重建 RF-DETR-Seg 分類頭。
4. COCO 預訓練類別與產線缺陷類別尚未對齊；未微調前，分數與類別只適合作推論通路驗證。

Windows 驗證指令：

```powershell
dotnet test tests\VzAiStudio.CoreHostTests\VzAiStudio.CoreHostTests.csproj -c Release --filter RfDetrSeg
python tools\convert_detr_torchscript.py --family rfdetr-seg --variant nano --out-dir "$env:LOCALAPPDATA\VzAiStudio\models\detr"
$env:VZ_RFDETR_SEG_MODELS_DIR = "$env:LOCALAPPDATA\VzAiStudio\models\detr"
$env:VZ_RFDETR_SEG_SAMPLE_IMAGE = "D:\path\to\coco-sample.jpg"
dotnet test tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj -c Release --filter RfDetrSegNativeTests
```

