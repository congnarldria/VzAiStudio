# 2026-12-30 完整 UI 與 Stage 5 整合測試

**繁體中文** · [English](2026-12-30-ui-stage5-integration-test.en.md) · [日本語](2026-12-30-ui-stage5-integration-test.ja.md)

[返回測試報告索引](README.md)

**結論：** 雲端 Windows 的整合建置為 0 錯誤；自動化測試 1,128 項通過、0 項失敗、1 項略過。本機 GPU 電腦完成 CUDA 建置，並驗證了整合後的修正。

## 測試資訊與整合範圍

受測版本為 `18f80a5`，提交時間 2026-12-30 14:53（UTC+8）。整合內容包含 8 個 UI 功能分支、`stage5-nightly3`、`stage5-sdk-samples`、`stage5-cpustress`、`feature/detr-export` 及文件。原始紀錄未記載本次測試的確切開始與結束時間。

| 類別 | 分支 | 合併提交 |
| --- | --- | --- |
| UI | `ui/flow-node-train-infer` | `71747c2` |
| UI | `ui/onscreen-keyboard` | `8b72362` |
| UI | `ui/rules-compliance` | `b7283f2` |
| UI | `ui/train-curve-metrics` | `751de76` |
| UI | `ui/statusbar-memory` | `1073541` |
| UI | `ui/gallery-thumbs-fastswitch` | `46d5751` |
| UI | `ui/annot-toolbar-splitter` | `e28dea3` |
| UI | `ui/image-source-memory-train` | `2d87b15`、`d54aeca` |
| Stage 5 | `stage5-nightly3` | `9a60fc3` |
| Stage 5 | `stage5-sdk-samples` | `ef2588e` |
| Stage 5 | `stage5-cpustress` | `4b1ed66` |
| DETR | `feature/detr-export` | `95e33a1` |
| 文件 | `main` (`74eb713`, `64ab35b`) | `b3aa8a0`, `18f80a5` |

Git 紀錄另顯示：`stage5-detrfix` 曾在 `54dc79d` 併入，隨後由 `1700ecb` 還原該次合併。

## 建置與測試結果

| 環境 | 項目 | 結果 |
| --- | --- | --- |
| 雲端 Windows（僅 CPU） | Debug 建置 | 0 錯誤，目標框架 `net10.0-windows`。 |
| 雲端 Windows（僅 CPU） | 自動化測試套件 | **1,128 通過、0 失敗、1 略過**。略過的是僅適用 CUDA 的測試，因為虛擬機只有 CPU。 |
| `DESKTOP-VBD690S`（Windows 10, RTX 2080 Ti） | CUDA 原生 DLL | 使用 VS 18 Insiders CMake 與 LibTorch（`D:\third_party\libtorch`）完成 `VzAiStudio.Native.dll` 建置，大小 1,833,984 bytes。 |
| `DESKTOP-VBD690S`（Windows 10, RTX 2080 Ti） | `VzAiStudio.App.exe` | 建置 0 錯誤。 |

## 整合後修正

以下修正在整合版本之後提交，並已在 `DESKTOP-VBD690S` 驗證。這些結果不屬於 `18f80a5` 本身的測試。

| 提交 | 提交時間（UTC+8） | 修正內容 |
| --- | --- | --- |
| `a7a0b69` | 2026-12-30 16:23 | 修正啟動閃退：`ImageMemoryLoadPercent` 繫結補上 `Mode=OneWay`。 |
| `f9d2a59` | 2026-12-30 16:29 | 修正注音 `SendInput`：x64 `INPUT` 聯合結構補齊為 40 bytes。 |
| `665f623` | 2026-12-30 16:30 | 新增停用狀態的 Roboflow 佔位選項。 |
| `f1616cf` | 2026-12-30 16:32 | 螢幕鍵盤拖曳超過 120 DIP 後脫離吸附，並新增關閉按鈕。 |
| `04f53bf` | 2026-12-30 16:38 | 修正誤跳離開前儲存確認的問題。 |
| `ce40e2a` | 2026-12-30 16:46 | 新增流程區與工作區之間的分隔線，縮圖改為 56×56 緊湊樣式。 |
