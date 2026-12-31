# 2026-12-31 分割縮圖清單多選、AI 預標與清除選中圖片標註

[繁體中文](2026-12-31-thumbnail-multiselect-ai-prelabel.md) · [English](2026-12-31-thumbnail-multiselect-ai-prelabel.en.md) · [日本語](2026-12-31-thumbnail-multiselect-ai-prelabel.ja.md)

[返回測試報告總索引](README.md)

- 時間：2026-12-31 12:22–12:40（台北時間 UTC+8）
- 基底：`origin/main` `a8f23b0`
- 工作分支：`ui/thumbnail-multiselect-prelabel`（只推送此分支，未開 PR，未改 `main`）
- 受測提交：`ae5c04c`、`e8f0b6f`
- 環境：雲端 Windows Server，僅 CPU，螢幕 1024×768；.NET SDK 10.0.405；`net10.0-windows`；CPU LibTorch

## 變更範圍

- 分割工作區左側縮圖清單改為 `SelectionMode=Extended`：Ctrl 切換、Shift 連續範圍、單擊仍只選一張並在畫布顯示該圖。
- 清單右鍵選單新增「AI 預標」與「清除選中圖片的標註」。右鍵未選取項目時先只選該張。
- 「AI 像素級不規則預標（支援批量選圖）」新增「清單中已選的 N 張」。從右鍵開啟時預設此項；從工具列開啟時，只有已選超過 1 張才預設此項。
- 工具列「AI 預標」改為圖示加文字，命令與提示不變。
- 清除選中圖片標註：確認框寫明張數，預設按鈕為取消；先備份到工程內 `backup` 資料夾（與「清空此節點全部標注」相同位置），再只清除已選影像。工作區 Ctrl+Z 可從該次備份復原。
- 接受 AI 預標草稿後重新載入縮圖清單，徽章從「未標注」更新為「NG」。
- 原生 C++ 未修改。

## 建置

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-windows.ps1 -Configuration Debug
```

| 結果 | 錯誤 | 警告 |
| --- | --- | --- |
| 原生 DLL 與 `VzAiStudio.sln` Debug | 0 | 1（既有 `NU1702`，`VzAiStudio.SdkSample.Tests` 專案參考） |

## 自動化測試

```powershell
dotnet test tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj -c Debug --no-build --filter "FullyQualifiedName~ThumbnailMultiSelectPreLabelWpfTests|FullyQualifiedName~ClearSelectedAnnotationsTests|FullyQualifiedName~ImageListSelectionLogicTests"
dotnet test tests\VzAiStudio.CoreHostTests\VzAiStudio.CoreHostTests.csproj -c Debug --no-build
dotnet test tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj -c Debug --no-build --filter "FullyQualifiedName~OnScreenKeyboard|FullyQualifiedName~FlowCardInteraction|FullyQualifiedName~Segmentation|FullyQualifiedName~ThumbnailMultiSelect|FullyQualifiedName~ClearSelected|FullyQualifiedName~ImageListSelection|FullyQualifiedName~AutoLabeling|FullyQualifiedName~PersistentFlowEmbeddedWorkspace|FullyQualifiedName~WpfTestHost"
```

| 測試 | 通過 | 失敗 | 略過 | 合計 |
| --- | --- | --- | --- | --- |
| 新增多選／清除／徽章測試 | 19 | 0 | 0 | 19 |
| `VzAiStudio.CoreHostTests` | 41 | 0 | 0 | 41 |
| 指定 WPF／分割／鍵盤／流程卡篩選 | 318 | 3 | 0 | 321 |

新增測試涵蓋：Ctrl／Shift／單擊選擇規則、對話框新模式帶入已選影像 ID、工具列入口、單擊行為不變、確認文字張數、只清除已選影像、寫入 backup、從備份還原、接受草稿後徽章從「未標注」變「NG」、工具列按鈕寬度大於純圖示，以及 1920×1080／1600×900 與 100%／120% 對應邏輯尺寸下「AI 預標」按鈕仍在可視範圍。

3 項失敗在此 VM 的 `main` 亦可重現，與本分支無關：

- `PersistentFlowEmbeddedWorkspaceTests.EmbeddedWorkspaces_ConstructAndLayout_WithoutExceptionsOrBindingErrors`：Expander `HeaderSite` 的 `IsChecked` 繫結錯誤。
- `OnScreenKeyboardTests.Keyboard_FitsAndDoesNotCoverField_OnTargetDisplays(1600, 900, 1.2)`：鍵盤覆蓋輸入欄。
- `OnScreenKeyboardModeWpfTests.DraggingAndRefocusingSameInput_PreservesModeAndShift(ChineseZhuyin, detached: False)`：24.116 對 24。

## GUI 實測

專案「縮圖多選實測」，分割節點匯入 3 張樣本圖。視窗最大化。

| 步驟 | 結果 |
| --- | --- |
| 工具列「AI 預標」 | 顯示圖示與文字「AI 預標」 |
| Ctrl 多選 001／002／003 | 三張同時選取 |
| 右鍵選單 | 含「AI 預標」與「清除選中圖片的標註」 |
| 從右鍵開啟對話框 | 預設「清單中已選的 3 張」 |
| 「自動像素標記（免訓練，CPU）」 | 3 張都產生草稿；畫布顯示綠色遮罩 |
| 接受草稿 | 磁碟狀態寫成 `Ng`，遮罩已保存。修正前左側徽章仍顯示「未標注」；原因是接受後未重新載入清單，不是寫入失敗 |
| 重新開啟專案（修正後） | 三張徽章顯示「NG」 |
| 清除 001 後再預標並接受（修正後） | 接受前 001 為「未標注」；接受後立刻變「NG」，002／003 維持「NG」 |
| 清除確認框 | 選取 2 張時文字為「將清除 2 張圖片的標註，清除前會先備份到工程內的 backup 資料夾。可用 Ctrl+Z 復原。確定要清除嗎？」；按 Enter 關閉且三張仍為 `Ng` |
| 確認清除 001／002 | 001／002 變「未標注」，003 維持「NG」；備份目錄 `backup\labels-877ba561ca9b4e0c9df37587eef308ed-20261230-202505` |
| Ctrl+Z | 狀態列「已復原 2 張圖片的標註。」；三張徽章回到「NG」，綠色遮罩恢復 |

復原層級：畫布筆劃仍走原本的單張復原堆疊；清除選中圖片後，工作區 Ctrl+Z 會從該次 backup 還原已選影像。backup 資料夾仍留在磁碟，也可手動取回。

## 截圖

- 多選清單：`/opt/cursor/artifacts/02-thumbnail-multiselect.png`
- 右鍵選單：`/opt/cursor/artifacts/03-context-menu-clear-and-prelabel.png`
- 對話框預設「清單中已選的 3 張」：`/opt/cursor/artifacts/04-dialog-list-selected-3.png`
- 預標草稿：`/opt/cursor/artifacts/05-prelabel-result.png`
- 修正前接受草稿後徽章仍為「未標注」：`/opt/cursor/artifacts/05b-after-accept-drafts.png`
- 清除確認框：`/opt/cursor/artifacts/06-clear-selected-confirm.png`
- 清除後：`/opt/cursor/artifacts/07-after-clear.png`
- Ctrl+Z 復原後：`/opt/cursor/artifacts/08-after-undo.png`
- 重新開啟後徽章為 NG，工具列可見「AI 預標」：`/opt/cursor/artifacts/11-badges-after-reload-ng.png`
- 接受草稿前 001 為「未標注」：`/opt/cursor/artifacts/13-draft-before-accept.png`
- 接受草稿後 001 立刻變「NG」：`/opt/cursor/artifacts/14-badge-ng-after-accept.png`
- 操作錄影：`/opt/cursor/artifacts/thumbnail-multiselect-clear-and-badge-refresh.mp4`

## 限制

- 此 VM 實體螢幕為 1024×768，GUI 實測以最大化視窗進行。1920×1080、1600×900 與 120% 縮放由 WPF 版面測試覆蓋，未在實體對應解析度上操作。
- 介面文字為繁體中文；專案沒有英文／日文 UI 資源，工具列維持「AI 預標」。
- 匯入時只成功匯入 3 張樣本圖，多選實測以這 3 張進行。
- 原生 C++ 未變更。
