# VzAiStudio

VzAiStudio 是獨立開發的 Windows 工業視覺工作站，用來做螺絲等零件的缺陷檢測、標注、訓練與推論。技術棧為 C# WPF（`net10.0-windows`）、C／C++ 原生 DLL，以及 LibTorch C++。

本程式並非阿丘科技官方軟體，不含官方授權鎖，也不讀寫 `.vfmodel`。模型與專案格式為 VzAiStudio 自有格式。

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

## 文件

- 專案格式：[`docs/project-format.md`](docs/project-format.md)
- 無顯卡／CPU 執行：[`docs/CPU_ONLY_GUIDE.md`](docs/CPU_ONLY_GUIDE.md)
- C# 二次開發：[`docs/SECONDARY_DEVELOPMENT.md`](docs/SECONDARY_DEVELOPMENT.md)
- 原生 DLL：[`src/VzAiStudio.Native/README.md`](src/VzAiStudio.Native/README.md)
