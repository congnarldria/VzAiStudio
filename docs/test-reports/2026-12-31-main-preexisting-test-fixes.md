# 2026-12-31 main 既有四項測試失敗修正

[繁體中文](2026-12-31-main-preexisting-test-fixes.md) · [English](2026-12-31-main-preexisting-test-fixes.en.md) · [日本語](2026-12-31-main-preexisting-test-fixes.ja.md)

[返回測試報告總索引](README.md)

- 時間：2026-12-31 15:10–17:20（台北時間 UTC+8）
- 基底：`origin/main` `d4ab2d8`
- 工作分支：`test/fix-main-preexisting-failures`
- 產品修正提交：`19880c3`
- 環境：雲端 Windows，僅 CPU，螢幕 1024×768（工作區 1024×728），.NET SDK 10.0.405，LibTorch CPU

## 範圍

修正 `main` 上可重現的四項既有失敗。未略過、未刪除測試，也未縮小廠商字樣掃描範圍。原生 C++ 未修改。

## 四項失敗的原因與修正

### 1. `UiVendorStringScanTests.UiAndUserFacingFiles_DoNotContainVendorMarks`

基準失敗只命中三份使用者可讀測試報告：

- `docs/test-reports/2026-12-31-old-branches-merge-and-name-cleanup.md`
- `docs/test-reports/2026-12-31-old-branches-merge-and-name-cleanup.en.md`
- `docs/test-reports/2026-12-31-old-branches-merge-and-name-cleanup.ja.md`

命中內容是報告裡寫出的內部檔名，其中含掃描清單上的舊版標註名稱。這三份報告屬於 `docs`，掃描會讀全文，因此失敗。UI 畫面字串、`README.md` 與產品原始碼字串常值沒有命中。

處理方式：把報告中的內部檔名改成「舊版標註匯入服務」「Labelme 與舊版標註匯入測試」這類中性描述。掃描測試的禁用清單與掃描範圍不變。另外把 `README.en.md`、`README.ja.md` 裡仍出現的舊模型副檔名字樣刪除，與 `README.md` 的寫法對齊。內部型別名稱與格式偵測仍保留，因為掃描對 `.cs` 只檢查字串常值。

### 2. `OnScreenKeyboardModeWpfTests.DraggingAndRefocusingSameInput_PreservesModeAndShift(ChineseZhuyin, detached: False)`

基準失敗訊息：`Expected: 24.11666666666656,87`，`Actual: 24,87`。注音全鍵盤幾乎佔滿此 VM 的 1024 寬工作區，自動定位的 Left 被夾成小數；WPF 會把 `Window.Left`／`Top` 對齊裝置像素。服務把未對齊的計算座標存成自動定位點，拖曳後黏回時測試讀到的是已對齊的實際視窗座標，兩者差不到 1 DIP。模式本身沒有在這個斷言點遺失。

處理方式：定位與拖曳結束後，改記錄視窗實際的 `Left`／`Top`。這是產品程式的座標記錄錯誤，不是測試環境誤判。

### 3. `OnScreenKeyboardTests.Keyboard_FitsAndDoesNotCoverField_OnTargetDisplays(1600, 900, 1.2)`

基準失敗訊息：`鍵盤覆蓋輸入欄：scale=1.2 field=(666.67,355) kb=(573.33,230,760,480)`。1600×900、120% 時工作區約 1333×710。全鍵盤估算寬 760、高 480，置中輸入欄左右都放不下這塊鍵盤；若仍用 480 高，鍵盤只能疊在欄位上。

處理方式：當置中欄位左右都放不下鍵盤時，把高度縮到欄位上方或下方可用的空間，寬度仍維持至少可放下大千第一列。實際鍵盤視窗依這個估算尺寸做 `ScaleTransform`。`PlaceNearField` 在靠近欄位的位置都放不下時，再試工作區角落與上下緣。這是產品擺放錯誤。

此 VM 只有 1024×768，無法把實體螢幕切到 1600×900。1600×900、120% 由上述單元測試驗證。實機畫面改在 1024×768 開啟新建專案：注音鍵盤完整出現在工作區內，尺寸 558×356，沒有蓋住專案名稱欄。

### 4. `PersistentFlowEmbeddedWorkspaceTests.EmbeddedWorkspaces_ConstructAndLayout_WithoutExceptionsOrBindingErrors`

基準失敗是三筆 `BindingExpression path error: 'IsChecked' property not found on 'object' ''Expander'`。深色折疊區標題樣板裡的箭頭條件寫成 `{Binding IsChecked, RelativeSource TemplatedParent}`。這個樣板的 TemplatedParent 是 `Expander`，不是內部的 `ToggleButton`，所以繫結失敗。受影響的是分割工作區訓練分頁的兩個折疊區，以及判定工作區的一個折疊區。

處理方式：箭頭條件改綁祖先 `Expander` 的 `IsExpanded`。這是產品繫結錯誤。實機開啟分割工作區訓練分頁後，折疊區可展開並顯示垂直翻轉、水平翻轉等真實選項。

## 建置與測試

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build-windows.ps1 -Configuration Debug
dotnet test tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj -c Debug --no-build
dotnet test tests\VzAiStudio.CoreHostTests\VzAiStudio.CoreHostTests.csproj -c Debug
```

| 項目 | 修正前（`d4ab2d8`） | 修正後（`19880c3`） |
| --- | --- | --- |
| `scripts/build-windows.ps1 -Configuration Debug` | 成功，0 錯誤 | 成功，0 錯誤 |
| `VzAiStudio.Tests` | 1160 通過、6 失敗、0 略過，共 1166，54 分 38 秒 | 1166 通過、0 失敗、0 略過，共 1166，56 分 52 秒 |
| `VzAiStudio.CoreHostTests` | 47 通過、0 失敗、0 略過 | 47 通過、0 失敗、0 略過 |

修正前 6 項失敗：

1. 上列四項既有失敗
2. `DefectSynthTests.PythonSmoke_MockTrainAndInfer_SmallImages`：當時環境沒有 Pillow，`ModuleNotFoundError: No module named 'PIL'`。基準跑完後才為目前使用者安裝 Pillow 13.0.0。修正後全套通過這項，是環境補齊，不是這次產品修正的結果。
3. `P0ProjectSwitchAndWindowRegressionTests.SwitchActiveProject_DoesNotOverwriteNewProjectFlowOrArchiveItsNodes`：全套執行時失敗，訊息為「工程 B 的判定檔被封存」。同一基準上單獨重跑通過。修正後全套通過。這項不在本次指定的四項內，也沒有改它的產品程式。

修正後針對四項相關測試先跑 17/17 通過，再跑上表全套。

報告檔寫入後再跑一次 `UiVendorStringScanTests.UiAndUserFacingFiles_DoNotContainVendorMarks`，1/1 通過。

## 實機畫面

- 流程列固定在上方，分割節點在內嵌工作區開啟，沒有「返回主流程」按鈕。
- 1024×768 下，新建專案的注音鍵盤完整顯示且未覆蓋名稱欄。
- 分割訓練分頁的「資料增強設定」可展開，看得到真實核取方塊。
- 此 VM 無法顯示 1600×900 或 120% 實體畫面；該尺寸由單元測試覆蓋。

## 未執行

- 實體 1600×900、1920×1080 與 120% 縮放的螢幕操作
- 原生 C++ 變更（本次沒有修改）
