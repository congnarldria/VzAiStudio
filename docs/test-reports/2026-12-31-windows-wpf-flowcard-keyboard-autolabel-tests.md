# 2026-12-31 Windows 本機 WPF 流程卡、螢幕鍵盤與 2026 自動標註整合測試報告

- 語言：[繁體中文](2026-12-31-windows-wpf-flowcard-keyboard-autolabel-tests.md) | [English](2026-12-31-windows-wpf-flowcard-keyboard-autolabel-tests.en.md) | [日本語](2026-12-31-windows-wpf-flowcard-keyboard-autolabel-tests.ja.md)
- 返回索引：[測試報告總索引](README.md)

## 測試摘要

- **測試日期**：2026-12-31 07:58（UTC+8）
- **測試 Commit**：`7b496f4`（`origin/main`）
- **測試環境**：`DESKTOP-VBD690S`（Windows 10、RTX 2080 Ti、.NET 10 SDK、`net10.0-windows`）
- **建置結果**：`VzAiStudio.App.csproj` Debug 建置 **0 錯誤**（17 個既有平台警告，產出 `VzAiStudio.App.exe`）
- **測試結果**：**83 通過、0 失敗、0 略過**（耗時 3 秒）

## 執行指令

```powershell
dotnet build src\VzAiStudio.App\VzAiStudio.App.csproj -c Debug --no-restore
dotnet test tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj -c Debug --no-restore --filter "FlowCardInteraction|OnScreenKeyboardMode|OnScreenKeyboardEditing|AutoLabeling2026|Sam2BackendRouting"
```

## 驗證範圍

1. **流程卡互動（`FlowCardInteraction`／`FlowCardInteractionWpfTests`）**：單擊選取與拖曳（不切換下方工作區）、雙擊切換內嵌模組工作區、成對卡片左右個別開啟與整組拖曳復原、卡片右上角訓練／推論／停止動作圖示單擊直接執行。
2. **螢幕鍵盤模式保留與編輯（`OnScreenKeyboardMode`／`OnScreenKeyboardEditing`）**：英文／符號模式拖曳（120 px 內黏回與超過 120 px 脫離）及焦點回到同一欄位時保留目前輸入模式與 Shift 狀態、不誤跳回中文注音；第一排最右側退格圖示、注音選字列（`選字 ↓`、`1–9`、`◀／▶`）、筆刷與唯讀下拉選單不誤彈鍵盤、深色主題折疊區樣式。
3. **2026 自動標註整合（`AutoLabeling2026`／`Sam2BackendRouting`）**：SAM 2.1／HQ-SAM 2 三輸出 ONNX 路由、微小缺陷局部裁切放大、本機 Ollama Qwen3-VL 0–1000 座標轉換、2026 雲端建議清單與開放詞彙檢測橋接。

## 結論

所有 83 項 Windows WPF 與核心單元測試全部通過，無失敗與略過項目。
