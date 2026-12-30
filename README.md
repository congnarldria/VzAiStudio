# VzAiStudio

[繁體中文](#繁體中文) | [English](#english)

---

## 繁體中文

VzAiStudio 是獨立開發的 Windows 工業視覺工作站，用來做螺絲等零件的缺陷檢測、標注、訓練與推論。技術棧為 C# WPF（`net10.0-windows`）、C／C++ 原生 DLL，以及 LibTorch C++。

本程式為獨立開發產品，不含授權鎖。模型與專案格式為 VzAiStudio 自有格式，不能被其他軟體載入。

### 授權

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

### 文件

- 專案格式：[`docs/project-format.md`](docs/project-format.md)
- 無顯卡／CPU 執行：[`docs/CPU_ONLY_GUIDE.md`](docs/CPU_ONLY_GUIDE.md)
- C# 二次開發：[`docs/SECONDARY_DEVELOPMENT.md`](docs/SECONDARY_DEVELOPMENT.md)
- 多模型 CPU 執行緒：見 [`docs/CPU_ONLY_GUIDE.md`](docs/CPU_ONLY_GUIDE.md) 與 `samples/VzAiStudio.FlowCli`
- SAM 智能標注：[`docs/SAM_ANNOTATION.md`](docs/SAM_ANNOTATION.md)
- 外部標註工具（X-AnyLabeling／ISAT）：[`docs/EXTERNAL_LABELING.md`](docs/EXTERNAL_LABELING.md)
- PatchCore：[`docs/PATCHCORE.md`](docs/PATCHCORE.md)
- EfficientAD：[`docs/EFFICIENTAD.md`](docs/EFFICIENTAD.md)
- RT-DETR／D-FINE 檢測：[`docs/DETR_DETECTION.md`](docs/DETR_DETECTION.md)
- 原生 DLL：[`src/VzAiStudio.Native/README.md`](src/VzAiStudio.Native/README.md)
- YOLO11 偵測與實例分割：[`docs/YOLO11.md`](docs/YOLO11.md)
- 授權受限資源移除指南：[`docs/授權受限資源移除指南.md`](docs/授權受限資源移除指南.md)
- 本機說明頁：[`docs/help/index.html`](docs/help/index.html)

---

## English

VzAiStudio is an independently developed Windows industrial vision workstation for defect inspection, labeling, training, and inference on parts such as screws. The stack is C# WPF (`net10.0-windows`), a native C/C++ DLL, and LibTorch C++.

This program is an independent product and does not include a license lock. Model and project files use VzAiStudio’s own formats, which other software cannot load.

### License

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

This project is released under the **GNU Affero General Public License v3.0 (AGPL-3.0)**. The full license text is in [`LICENSE`](LICENSE), and the copyright notice is in [`NOTICE`](NOTICE).

You may copy, modify, and distribute this program under AGPL-3.0. If you modify the program and let users interact with it over a network, AGPL section 13 requires you to offer those users the corresponding source.

Additional permission to link, combine, and convey VzAiStudio with NVIDIA CUDA Toolkit redistributable runtime components, cuDNN, TensorRT (if used), and LibTorch / PyTorch C++ binaries (including CUDA builds) is described in [`AGPL-LINKING-EXCEPTION.md`](AGPL-LINKING-EXCEPTION.md). That exception applies only to code whose copyright is held by 仁杰 盧.

Third-party components and their licenses are listed in [`THIRD_PARTY_NOTICES`](THIRD_PARTY_NOTICES). Runtime dependencies such as LibTorch are not stored in this repository; install them yourself when building.

On a Windows cloud or GPU-less machine, use [`scripts/setup-windows.ps1`](scripts/setup-windows.ps1) to install the .NET 10 SDK, Visual Studio 2022 Build Tools (MSVC / Windows SDK), and CPU LibTorch 2.9.1, then run [`scripts/build-windows.ps1`](scripts/build-windows.ps1) to build the native DLL and the solution. The target framework remains `net10.0-windows`.

Do not commit production part images, datasets, model weights, or `.env` secrets. Matching extensions and directories are listed in [`.gitignore`](.gitignore).

### Documentation

- Project format: [`docs/project-format.md`](docs/project-format.md)
- CPU-only / no-GPU execution: [`docs/CPU_ONLY_GUIDE.md`](docs/CPU_ONLY_GUIDE.md)
- C# secondary development: [`docs/SECONDARY_DEVELOPMENT.md`](docs/SECONDARY_DEVELOPMENT.md)
- Multi-model CPU threads: [`docs/CPU_ONLY_GUIDE.md`](docs/CPU_ONLY_GUIDE.md) and `samples/VzAiStudio.FlowCli`
- SAM smart labeling: [`docs/SAM_ANNOTATION.md`](docs/SAM_ANNOTATION.md)
- External labeling tools (X-AnyLabeling / ISAT): [`docs/EXTERNAL_LABELING.md`](docs/EXTERNAL_LABELING.md)
- PatchCore: [`docs/PATCHCORE.md`](docs/PATCHCORE.md)
- EfficientAD: [`docs/EFFICIENTAD.md`](docs/EFFICIENTAD.md)
- RT-DETR / D-FINE detection: [`docs/DETR_DETECTION.md`](docs/DETR_DETECTION.md)
- Native DLL: [`src/VzAiStudio.Native/README.md`](src/VzAiStudio.Native/README.md)
- YOLO11 detection and instance segmentation: [`docs/YOLO11.md`](docs/YOLO11.md)
- Restricted-resource removal guide: [`docs/授權受限資源移除指南.md`](docs/授權受限資源移除指南.md)
- Local help page: [`docs/help/index.html`](docs/help/index.html)
