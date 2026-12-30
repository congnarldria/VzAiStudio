# VzAiStudio

VzAiStudio 是獨立開發的 Windows 工業視覺工作站，用來做螺絲等零件的缺陷檢測、標注、訓練與推論。技術棧為 C# WPF（`net10.0-windows`）、C／C++ 原生 DLL，以及 LibTorch C++。

本程式並非阿丘科技官方軟體，不含官方授權鎖，也不讀寫 `.vfmodel`。模型與專案格式為 VzAiStudio 自有格式。

## 授權

Copyright (C) 2026 仁杰 盧 (congnarldria)

本專案以 **GNU Affero General Public License v3.0（AGPL-3.0）** 釋出。完整條文見 [`LICENSE`](LICENSE)。

您可以依 AGPL-3.0 重製、修改與散布本程式。若您修改本程式並讓使用者透過網路與其互動，必須依授權第 13 條向那些使用者提供對應原始碼。

第三方元件與其授權見 [`THIRD_PARTY_NOTICES`](THIRD_PARTY_NOTICES)。LibTorch 等執行期相依不會放入本倉庫，建置時請自行安裝。

請勿把現場零件影像、資料集、模型權重或 `.env` 金鑰提交進 git。相關副檔名與目錄已寫入 [`.gitignore`](.gitignore)。

## 文件

- 專案格式：[`docs/project-format.md`](docs/project-format.md)
- 無顯卡／CPU 執行：[`docs/CPU_ONLY_GUIDE.md`](docs/CPU_ONLY_GUIDE.md)
- C# 二次開發：[`docs/SECONDARY_DEVELOPMENT.md`](docs/SECONDARY_DEVELOPMENT.md)
- 產線 Runtime SDK：[`docs/SDK_GUIDE.md`](docs/SDK_GUIDE.md)
- 產線範例：`samples/VzAiStudio.RuntimeConsole`（.NET Framework 4.7.2 x64）、`samples/VzAiStudio.RuntimeViewer`（net10.0-windows）
- 多模型 CPU 執行緒：見 [`docs/CPU_ONLY_GUIDE.md`](docs/CPU_ONLY_GUIDE.md) 與 `samples/VzAiStudio.FlowCli`
- SAM 智能標注：[`docs/SAM_ANNOTATION.md`](docs/SAM_ANNOTATION.md)
- 外部標註工具（X-AnyLabeling／ISAT）：[`docs/EXTERNAL_LABELING.md`](docs/EXTERNAL_LABELING.md)
- PatchCore：[`docs/PATCHCORE.md`](docs/PATCHCORE.md)
- EfficientAD：[`docs/EFFICIENTAD.md`](docs/EFFICIENTAD.md)
- RT-DETR／D-FINE 檢測：[`docs/DETR_DETECTION.md`](docs/DETR_DETECTION.md)
- 原生 DLL：[`src/VzAiStudio.Native/README.md`](src/VzAiStudio.Native/README.md)
- YOLO11 偵測與實例分割：[`docs/YOLO11.md`](docs/YOLO11.md)
- 授權受限資源移除指南：[`docs/授權受限資源移除指南.md`](docs/授權受限資源移除指南.md)
