# 第三方授權聲明（THIRD_PARTY_NOTICES）

本檔記錄 VzAiStudio 參考或使用的第三方演算法、程式庫與預訓練權重。預訓練權重不放在儲存庫內，來源與 SHA256 見各功能文件。

## Anomalib

- 來源：https://github.com/open-edge-platform/anomalib
- 著作權：Copyright (C) 2022-2026 Intel Corporation
- 授權：Apache License 2.0，全文見 https://www.apache.org/licenses/LICENSE-2.0
- 使用方式：`src/VzAiStudio.Native/src/vz_patchcore_torch.cpp` 參考其 PatchCore 流程（layer2／layer3 特徵、3×3 平均池化、串接、greedy k-center coreset、最近鄰距離、熱圖平滑），以 C++ 自行撰寫，沒有複製原始碼。降維、留一校準與分數映射為本專案自行設計。
- 原始論文：Roth et al., "Towards Total Recall in Industrial Anomaly Detection", CVPR 2022。

## torchvision

- 來源：https://github.com/pytorch/vision
- 授權：BSD 3-Clause
- 使用方式：C++ 骨幹網路的層結構對應 torchvision ResNet18 與 WideResNet50_2。預訓練權重 `resnet18-f37072fd.pth`、`wide_resnet50_2-95faca4d.pth` 經轉檔（去除 layer4 與 fc、折疊 BatchNorm）後使用，並會內嵌在訓練完成的模型與 .vzmodel 中。
- 注意：torchvision README 說明預訓練模型可能帶有源自訓練資料集的授權或條款，需由使用者自行判斷。這兩個權重以 ImageNet-1K 訓練，出貨前建議由負責授權的人員確認。

```
BSD 3-Clause License

Copyright (c) Soumith Chintala 2016, 
All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

* Redistributions of source code must retain the above copyright notice, this
  list of conditions and the following disclaimer.

* Redistributions in binary form must reproduce the above copyright notice,
  this list of conditions and the following disclaimer in the documentation
  and/or other materials provided with the distribution.

* Neither the name of the copyright holder nor the names of its
  contributors may be used to endorse or promote products derived from
  this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```
