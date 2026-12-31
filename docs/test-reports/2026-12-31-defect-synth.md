# 2026-12-31 缺陷圖生成工具建置與測試

## 範圍

新增「缺陷圖生成」工具：本機 Ollama 看圖、SD 1.5 inpainting／LoRA 腳本、挑圖視窗、合成圖匯入／匯出。未跑正式 LoRA 訓練與 2080 Ti 實機生成。

## 環境

- 雲端 Windows，僅 CPU，無 `nvidia-smi`
- .NET SDK 10.0.405
- Python 3.12.10
- 對照基準：`origin/main`（`f804cf4`）

## 結果

| 項目 | 結果 |
|---|---|
| `scripts/build-windows.ps1 -Configuration Release` | 成功，0 錯誤 |
| 新增 `DefectSynthTests` | 9/9 通過 |
| `python tools/defect_synth/smoke_test.py` | 通過（mock） |
| `VzAiStudio.CoreHostTests` | 47/47 通過 |
| `VzAiStudio.HeadlessTests` | 90 通過、1 略過（CUDA） |
| `VzAiStudio.YoloTests` | 4/4 通過 |
| `VzAiStudio.CpuShare.Tests` | 9/9 通過 |
| `VzAiStudio.SdkSample.Tests` | 6/6 通過 |
| `VzAiStudio.ClassWeight.Tests` | 8/8 通過 |
| `VzAiStudio.Tests` 全套 | 1159 通過、4 失敗 |

`VzAiStudio.Tests` 的 4 項失敗在同一台 VM 的 `origin/main` 也可重現，與本分支無關：

1. `OnScreenKeyboardModeWpfTests.DraggingAndRefocusingSameInput_PreservesModeAndShift(ChineseZhuyin, False)`
2. `OnScreenKeyboardTests.Keyboard_FitsAndDoesNotCoverField_OnTargetDisplays(1600, 900, 1.2)`
3. `PersistentFlowEmbeddedWorkspaceTests.EmbeddedWorkspaces_ConstructAndLayout_WithoutExceptionsOrBindingErrors`
4. `UiVendorStringScanTests.UiAndUserFacingFiles_DoNotContainVendorMarks`（既有測試報告含廠商字樣）

## 未執行

- 正式 LoRA 訓練
- 正式 SD 1.5 推論
- 使用者 RTX 2080 Ti 實機評估
