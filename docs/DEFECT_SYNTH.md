# 缺陷圖生成（牙傷／紅鏽）

本文件說明如何在 VzAiStudio 用本機模型，把 OK 螺絲圖生成逼真的 NG 訓練圖。客戶影像預設不送雲端。模型、權重、LoRA 與 Python venv 一律放在 repo 以外，預設 `D:\Models\DefectSynth`，可用環境變數 `VZ_DEFECT_SYNTH_ROOT` 覆寫。慣例對齊既有的 `D:\Models\DETR`／`VZ_DETR_EXTERNAL_ROOT`。

既有的「瑕疵貼紙增強（Copy-Paste）」維持不變，本工具是另一條生成路徑。

## 選用模型與理由

| 角色 | 選用 | 理由 |
|---|---|---|
| 看圖 | Ollama `qwen3-vl:8b-instruct` | 專案已接通本機 Ollama；可判斷灰階螺絲／彩色工件、建議牙傷或紅鏽、以及牙紋區位置。 |
| 生成／微調 | Stable Diffusion 1.5 Inpainting + LoRA（rank 8，FP16） | 原生支援遮罩修補；工業小樣本已有 SD1.5 inpainting LoRA 先例。RTX 2080 Ti 11GB、sm_75 不支援 BF16，SDXL LoRA 訓練在 11GB 上不穩，FLUX 更大，故不採用。 |

### VRAM 估計（2080 Ti 11GB，FP16）

| 作業 | 估計峰值 | 設定 |
|---|---|---|
| SD 1.5 inpainting 推論 | 約 3.5～5 GB | 512×512、25 steps、FP16 |
| SD 1.5 inpainting LoRA 訓練 | 約 4～7 GB | batch=1、rank 8、gradient checkpointing、FP16 |
| Ollama Qwen3-VL 8B（Q4） | 約 6～8 GB | 與生成分開跑，避免同時佔滿 11GB |

請勿在訓練 LoRA 時同時開 Ollama 大模型。

第二階段裁切尺寸（牙傷 112×552、紅鏽 112×112）小於原圖。本工具在原圖（牙傷約 782×582 灰階、紅鏽約 658×492 RGB）上生成，再交給既有流程裁切。推論時會把工作解析度放到 512 再貼回原尺寸。

## 授權表

本專案為廠內自用 AGPL 開源。下列元件不進 git，由使用者自行下載。

| 元件 | 用途 | 程式授權 | 權重授權 | 來源 |
|---|---|---|---|---|
| Ollama | 本機看圖服務 | MIT | 不適用 | https://github.com/ollama/ollama |
| Qwen3-VL-8B-Instruct（`qwen3-vl:8b-instruct`） | 判斷 OK 圖與建議缺陷位置 | Apache-2.0 | Apache-2.0 | https://github.com/QwenLM/Qwen3-VL ；https://ollama.com/library/qwen3-vl:8b-instruct |
| Stable Diffusion 1.5 Inpainting | 遮罩內生成缺陷 | CreativeML OpenRAIL-M | CreativeML OpenRAIL-M | https://huggingface.co/stable-diffusion-v1-5/stable-diffusion-inpainting （原 `runwayml/stable-diffusion-inpainting` 鏡像） |
| Hugging Face Diffusers | 載入與推論 inpainting | Apache-2.0 | 不適用 | https://github.com/huggingface/diffusers |
| PEFT | LoRA 微調 | Apache-2.0 | 不適用 | https://github.com/huggingface/peft |
| Transformers | 文字編碼器 | Apache-2.0 | 不適用 | https://github.com/huggingface/transformers |
| Accelerate | 訓練輔助 | Apache-2.0 | 不適用 | https://github.com/huggingface/accelerate |
| PyTorch | GPU 運算（請裝 CUDA 11.8 輪子） | BSD-3-Clause | 不適用 | https://pytorch.org |
| Pillow / NumPy | 讀寫影像 | HPND／BSD-3-Clause | 不適用 | https://python-pillow.org ；https://numpy.org |
| Hugging Face Hub | 下載權重 | Apache-2.0 | 不適用 | https://github.com/huggingface/huggingface_hub |

CreativeML OpenRAIL-M 含使用限制條款，下載與使用前請自行閱讀模型卡。LoRA 衍生權重仍受基底模型授權拘束。

## 安裝步驟

環境：Windows 10、Python 3.12、RTX 2080 Ti。請在「x64 Native Tools」或一般 PowerShell 執行。

```powershell
# 1. 建立 repo 外 venv（預設 D:\Models\DefectSynth）
powershell -ExecutionPolicy Bypass -File .\tools\defect_synth\setup_venv.ps1

# 若要改根目錄：
# $env:VZ_DEFECT_SYNTH_ROOT = "D:\Models\DefectSynth"
# powershell -ExecutionPolicy Bypass -File .\tools\defect_synth\setup_venv.ps1 -Root $env:VZ_DEFECT_SYNTH_ROOT

# 沒有顯卡時改裝 CPU 版 PyTorch：
# powershell -ExecutionPolicy Bypass -File .\tools\defect_synth\setup_venv.ps1 -Cpu

# 2. 下載 SD 1.5 inpainting 權重（只下載公開模型，不上傳客戶影像）
powershell -ExecutionPolicy Bypass -File .\tools\defect_synth\download_models.ps1

# 3. 本機 Ollama
ollama pull qwen3-vl:8b-instruct
```

目錄配置：

```
D:\Models\DefectSynth\
  venv\                 Python 3.12 虛擬環境
  sd15-inpaint\         SD 1.5 inpainting 權重
  lora\thread\          牙傷 LoRA
  lora\rust\            紅鏽 LoRA
  _hf_cache\            Hugging Face 快取
```

請勿把上述目錄複製進 git。

沒有 CUDA 時，訓練與推論會自動改走 CPU／FP32。也可加 `--cpu`。縮小驗證可用 `--resolution 256 --steps 50`。C# 呼叫 Python 時可用環境變數 `VZ_DEFECT_SYNTH_CPU=1`、`VZ_DEFECT_SYNTH_RESOLUTION`、`VZ_DEFECT_SYNTH_STEPS`。

## 資料準備

1. 一批 OK 圖：牙傷用 1 通道灰階（約 782×582），紅鏽用 RGB（約 658×492）。
2. 10～30 張已標好的真實缺陷圖。每張影像旁放同名遮罩：`檔名.mask.png`（非 0 為缺陷）、或 `masks\檔名.png`、或 `.defect.vzrle`。牙傷子類型可選：在缺陷資料夾放 `subtypes.csv`，欄位為 `檔名,子類型`，子類型寫 `dent`／`壓傷` 或 `break`／`斷裂`。沒寫到的樣本使用通用牙傷提示詞。
3. 標註慣例：
   - 紅鏽只塗深褐色中間層，不要標淺黃高光或灰金屬。
   - 牙傷不標牙頂均勻反光。
   - 遮罩必須實心填滿，不可以是矩形框。

可選：若專案已有個體／端面分割，可在工具視窗按「從目前專案定位節點讀取遮罩」，生成時會把缺陷限制在前景內。

## LoRA 訓練

正式訓練會佔用 2080 Ti，請在確認資料無誤後再跑。牙傷與紅鏽請分開訓練。

```powershell
$env:VZ_DEFECT_SYNTH_ROOT = "D:\Models\DefectSynth"
$py = "D:\Models\DefectSynth\venv\Scripts\python.exe"

# 牙傷
& $py .\tools\defect_synth\train_lora.py --dataset "D:\Data\thread_ng" --kind thread --root $env:VZ_DEFECT_SYNTH_ROOT --steps 1000 --rank 8 --lr 0.0001 --resolution 512 --fp16

# 紅鏽
& $py .\tools\defect_synth\train_lora.py --dataset "D:\Data\rust_ng" --kind rust --root $env:VZ_DEFECT_SYNTH_ROOT --steps 800 --fp16
```

未微調就生成，缺陷通常會太假。介面在未勾選 mock 時會要求 LoRA 目錄存在。

冒煙（小圖、mock、不載入正式權重）：

```powershell
python .\tools\defect_synth\smoke_test.py
```

## 生成與挑圖

1. 啟動本機 Ollama。
2. 開啟 VzAiStudio，選單 **工具 → 缺陷圖生成（牙傷／紅鏽）...**。
3. 選 OK 圖資料夾、輸出資料夾；缺陷種類可選自動／牙傷／紅鏽。
4. 正式生成請取消「使用 mock 修補」。沒有 GPU 或只做流程測試時可保持勾選。
5. 按「開始生成」。每張 OK 圖會：
   - 呼叫 `http://localhost:11434` 的 `qwen3-vl:8b-instruct`；看圖模型不能用時，改從真實缺陷遮罩借用單一連通區域，對齊牙頂亮帶；
   - 介面可選「牙傷－壓傷」「牙傷－斷裂」「牙傷－通用」「紅鏽」，也可輸入並儲存自訂提示詞。觸發詞由程式自動補上；
   - 用 inpainting 畫缺陷；
   - 寫出 `synth_*.bmp`、`.mask.png`、`.defect.vzrle`、`.overlay.bmp`、`.synth.json`。
6. 右側並排原圖、生成圖、遮罩疊圖。逐張「保留」或「剔除」。
7. 只有保留的圖可以「匯入保留圖到目前專案」或「匯出保留圖與標註」。

匯入使用既有 `ImportImages` 與 `SegmentationService.SaveCanvas`，內部仍是 `labels/{nodeId}/masks/{imageId}/{viewId}.defect.vzrle`。匯出資料夾含既有 X-AnyLabeling／Labelme JSON，之後可用「從外部標註工具匯入」。

合成圖辨識：檔名前綴 `synth_`、影像備註 `synthetic=true`、旁路 `.synth.json`。

工廠模式禁止匯入標註。

## 2080 Ti 實測指令

下列指令請在使用者的 Windows 10 + RTX 2080 Ti 上執行。雲端 VM 不跑正式訓練。

```powershell
# 確認顯卡與驅動
nvidia-smi

# 環境
$env:VZ_DEFECT_SYNTH_ROOT = "D:\Models\DefectSynth"
powershell -ExecutionPolicy Bypass -File .\tools\defect_synth\setup_venv.ps1 -Root $env:VZ_DEFECT_SYNTH_ROOT
powershell -ExecutionPolicy Bypass -File .\tools\defect_synth\download_models.ps1 -Root $env:VZ_DEFECT_SYNTH_ROOT
ollama pull qwen3-vl:8b-instruct

# 確認 PyTorch 看得到 2080 Ti，且使用 FP16
& "$env:VZ_DEFECT_SYNTH_ROOT\venv\Scripts\python.exe" -c "import torch; print(torch.__version__, torch.cuda.is_available(), torch.cuda.get_device_name(0), torch.cuda.get_device_capability(0))"

# 正式 LoRA（請先準備 10～30 張已標註缺陷）
& "$env:VZ_DEFECT_SYNTH_ROOT\venv\Scripts\python.exe" .\tools\defect_synth\train_lora.py --dataset "D:\Data\thread_ng" --kind thread --root $env:VZ_DEFECT_SYNTH_ROOT --steps 800 --fp16
& "$env:VZ_DEFECT_SYNTH_ROOT\venv\Scripts\python.exe" .\tools\defect_synth\train_lora.py --dataset "D:\Data\rust_ng" --kind rust --root $env:VZ_DEFECT_SYNTH_ROOT --steps 800 --fp16

# 單張推論抽樣
& "$env:VZ_DEFECT_SYNTH_ROOT\venv\Scripts\python.exe" .\tools\defect_synth\infer_inpaint.py --image "D:\Data\ok\screw.bmp" --mask "D:\Data\plan\screw.mask.png" --output "D:\Data\out\synth_screw.bmp" --kind thread --root $env:VZ_DEFECT_SYNTH_ROOT --require-lora --seed 1

# 建置
powershell -ExecutionPolicy Bypass -File .\scripts\build-windows.ps1 -Configuration Release
```

訓練時請關閉其他佔 GPU 的程式。若 VRAM 不足，把 `--rank` 維持 8、解析度維持 512，不要改 BF16。

## 隱私

- 看圖只連本機 Ollama。
- 生成與訓練只讀本機磁碟。
- 下載腳本只抓公開權重。
