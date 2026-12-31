# VzAiStudio

版本 0.1.0.0

語言： [繁體中文](README.md) · [English](README.en.md) · [日本語](README.ja.md)

自動標註：現況與方向： [OVERVIEW.md](OVERVIEW.md) · [English](OVERVIEW.en.md) · [日本語](OVERVIEW.ja.md)

VzAiStudio 是獨立開發的 Windows 工業視覺工作站，用來做螺絲等零件的缺陷檢測、標注、訓練與推論。技術棧為 C# WPF（`net10.0-windows`）、C／C++ 原生 DLL，以及 LibTorch C++。

本程式為獨立開發的工作站，不含外部授權鎖。模型與專案格式為 VzAiStudio 自有格式，不能被其他軟體載入。

## 開發方式

本專案的程式碼全部由 AI 撰寫，沒有人工撰寫的程式碼。仁杰（congnarldria）負責需求、決策和實機測試。

- 開發工具：Cursor 的 Grok Build 雲端代理，以及 Grok Bot。
- 使用模型：主要是 Grok（grok-4.7 系列），少量使用 Claude（claude-opus-5-5）。作者的 Cursor 帳單中，只有超額用量有按模型分；以這部分計算，Grok 約占 97%（US$122.23），Claude 約占 3%（US$3.38）。方案內含的用量沒有按模型分。
- 本專案從 2026-12-23 開始開發，期間使用 Cursor Ultra 方案，每月 US$200。
- 作者 2026 年 7 月到 12 月的 Cursor 帳單累計 US$665.37，其中包含其他專案，不只本專案。

## 授權

Copyright (C) 2026 仁杰 盧 (congnarldria)

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU Affero General Public License as published
by the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU Affero General Public License for more details.

You should have received a copy of the GNU Affero General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.

本專案以 **GNU Affero General Public License v3.0（AGPL-3.0）** 釋出。完整條文見 [`LICENSE`](LICENSE)，著作權聲明見 [`NOTICE`](NOTICE)。

您可以依 AGPL-3.0 重製、修改與散布本程式。若您修改本程式並讓使用者透過網路與其互動，必須依授權第 13 條向那些使用者提供對應原始碼。

與 NVIDIA CUDA Toolkit 可再散布執行期元件、cuDNN、TensorRT（若使用）以及 LibTorch／PyTorch C++ 二進位（含 CUDA 建置）連結、合併與一起散布的額外許可，見 [`AGPL-LINKING-EXCEPTION.md`](AGPL-LINKING-EXCEPTION.md)。該例外只適用於著作權屬於 仁杰 盧 的程式碼。

第三方元件與其授權見 [`THIRD_PARTY_NOTICES`](THIRD_PARTY_NOTICES)。LibTorch 等執行期相依不會放入本倉庫，建置時請自行安裝。

Windows 雲端／無顯卡機器可用 [`scripts/setup-windows.ps1`](scripts/setup-windows.ps1) 安裝 .NET 10 SDK、Visual Studio 2022 Build Tools（MSVC／Windows SDK）與 CPU LibTorch 2.9.1，再用 [`scripts/build-windows.ps1`](scripts/build-windows.ps1) 建置原生 DLL 與方案。目標框架維持 `net10.0-windows`。

請勿把現場零件影像、資料集、模型權重或 `.env` 金鑰提交進 git。相關副檔名與目錄已寫入 [`.gitignore`](.gitignore)。

## 自動標註

分割標注可對目前影像、指定編號或隨機抽樣產生像素級遮罩草稿，人工按「接受草稿」後才寫入標注。本地來源是本機已訓練分割模型，以及「自動像素標記（免訓練，CPU）」；產線也可把影像送到內網 AI 標註閘道（目前主機只做自動像素標記）。OpenRouter 免付費與付費預標已提供：預設端點是 OpenRouter，也可改自訂 OpenAI 相容 Base URL。視覺模型只回傳缺陷框，遮罩來自 SAM，或在框內自動像素標記。未填 API 金鑰時，介面會顯示「尚未設定 API 金鑰」並引導到設定頁。每個工程第一次送圖前會要求同意。本機 Ollama 分割預標已接通（需自行啟動 Ollama 並下載模型，預設 `qwen3-vl:8b-instruct`）；MM-Grounding-DINO 與 YOLOE-26 只有目錄與介面，目前無法執行。客戶影像請優先留在本機。完整說明見 [`docs/AUTO_LABELING.md`](docs/AUTO_LABELING.md)。

## 文件

- 本機說明頁：[`docs/help/index.html`](docs/help/index.html)
- 自動標註：現況與方向：[`OVERVIEW.md`](OVERVIEW.md)
- 自動標註說明：[`docs/AUTO_LABELING.md`](docs/AUTO_LABELING.md)
- SAM 互動標註：[`docs/SAM_ANNOTATION.md`](docs/SAM_ANNOTATION.md)
- 外部標註工具（X-AnyLabeling／ISAT）：[`docs/EXTERNAL_LABELING.md`](docs/EXTERNAL_LABELING.md)
- 缺陷圖生成（牙傷／紅鏽）：[`docs/DEFECT_SYNTH.md`](docs/DEFECT_SYNTH.md)
- 專案格式：[`docs/project-format.md`](docs/project-format.md)
- 無顯卡／CPU 執行：[`docs/CPU_ONLY_GUIDE.md`](docs/CPU_ONLY_GUIDE.md)
- 多模型 CPU 執行緒：見 [`docs/CPU_ONLY_GUIDE.md`](docs/CPU_ONLY_GUIDE.md) 與 `samples/VzAiStudio.FlowCli`
- C# 二次開發：[`docs/SECONDARY_DEVELOPMENT.md`](docs/SECONDARY_DEVELOPMENT.md)
- 產線 Runtime SDK：[`docs/SDK_GUIDE.md`](docs/SDK_GUIDE.md)
- 產線範例：`samples/VzAiStudio.RuntimeConsole`（.NET Framework 4.7.2 x64）、`samples/VzAiStudio.RuntimeViewer`（net10.0-windows）
- 原生 DLL：[`src/VzAiStudio.Native/README.md`](src/VzAiStudio.Native/README.md)
- YOLO11 偵測與實例分割：[`docs/YOLO11.md`](docs/YOLO11.md)
- RT-DETR／D-FINE 檢測：[`docs/DETR_DETECTION.md`](docs/DETR_DETECTION.md)
- PatchCore：[`docs/PATCHCORE.md`](docs/PATCHCORE.md)
- EfficientAD：[`docs/EFFICIENTAD.md`](docs/EFFICIENTAD.md)
- 推論延遲：[`docs/LATENCY.md`](docs/LATENCY.md)
- 測試報告：[`docs/test-reports/README.md`](docs/test-reports/README.md)
- 變更紀錄：[`CHANGELOG.md`](CHANGELOG.md)
- 授權受限資源移除指南：[`docs/授權受限資源移除指南.md`](docs/授權受限資源移除指南.md)
