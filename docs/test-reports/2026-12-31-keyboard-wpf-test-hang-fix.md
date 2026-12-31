# 2026-12-31 螢幕鍵盤 WPF 測試卡住修正

[繁體中文](2026-12-31-keyboard-wpf-test-hang-fix.md) · [English](2026-12-31-keyboard-wpf-test-hang-fix.en.md) · [日本語](2026-12-31-keyboard-wpf-test-hang-fix.ja.md)

[返回測試報告總索引](README.md)

- 時間：2026-12-31 10:48–10:53（台北時間 UTC+8）
- 基底：`origin/main` `677e0c2`
- 工作分支：`test/fix-keyboard-wpf-hang`
- 受測修正提交：`5df13e0`
- Windows 驗證：**待驗證**

## 問題現象

在 Windows 10 電腦 `DESKTOP-VBD690S` 執行 `tests/VzAiStudio.Tests` 時，前 21 項測試通過，最後通過的是 `VzAiStudio.Tests.OnScreenKeyboardModeWpfTests.DraggingAndRefocusingSameInput_PreservesModeAndShift(mode: ChineseZhuyin, detached: True)`（826 ms）。同一理論測試的第二個案例沒有完成，閒置 3 分鐘後由 blame-hang 收集傾印檔。傾印檔在本次分析時已不存在，以下原因是依測試與產品程式碼，以及 WPF `.NET 10` 原始碼判定。

## 根本原因

1. 鍵盤模式測試的第一個案例在新的 STA 執行緒建立 `Application`，結束時關閉自己的視窗與目錄，但沒有關閉 `Application` 或 `Dispatcher`，接著執行緒就結束了。
2. `Application.Current` 仍然指向這個應用程式。後續案例只檢查 `HasShutdownStarted`／`HasShutdownFinished`，沒有檢查執行緒是否還活著，並呼叫沒有逾時限制的 `existing.Invoke(Execute)`，因此無限等待一個不會再處理訊息的 Dispatcher。原本 60 秒的逾時只保護第一個建立執行緒的案例。
3. 同專案其他 WPF 測試（包含 `FlowCardInteractionWpfTests`）各自建立 STA 執行緒，多數在結束時關閉 Dispatcher，但留下同一個 `Application`，不同測試類別依執行順序互相影響；這些測試大多使用沒有時間限制的 `Join()`。
4. 產品程式的 `OnScreenKeyboardService` 在 App 啟動時於主要 UI 執行緒啟動；測試中的鍵盤服務是每個案例各自建立的。未發現產品程式造成此次卡住的問題，因此產品程式與原生 C++ 均未修改。

## 修正內容

- 新增 `tests/VzAiStudio.Tests/TestSupport/WpfTestHost.cs`。WPF 每個 AppDomain 只能建立一次 `Application`，關閉後也不能再次建立，所以沒有讓每個案例各建一條 STA 執行緒，而是由一條持續執行 `Dispatcher.Run()` 的背景 STA 執行緒依序執行所有 WPF 測試。這也與實際程式的單一 UI 執行緒一致。
- 每個案例（成功或失敗）結束後釋放滑鼠、清除焦點、關閉殘留視窗、處理延後訊息，並重設應用程式資源與屬性。測試行程結束時關閉 Application 與 Dispatcher。
- 每個案例從等待、執行到清理合計上限 60 秒；逾時會拋出 `TimeoutException`，訊息包含測試名稱與停留階段。逾時後該共用執行環境停用，後續 WPF 測試立即失敗並附上原因，避免繼續等待或互相干擾。訊息泵送本身另有 15 秒上限。
- 同專案其他 WPF 測試全部改用此架構，保留原本的測試內容與斷言。`ImageLoaderCrossThreadTests` 需要兩條不同執行緒，因此保留獨立 STA 執行緒，改為背景執行緒並加上 60 秒逾時。
- 新增 `WpfTestHostTests.ConsecutiveCases_CleanUpWindowsAndResources_EvenAfterFailure`，檢查成功與失敗案例後的清理。

## Linux 建置與測試

環境：Linux，.NET SDK 10.0.405。`EnableWindowsTargeting=true` 只在命令列指定，未改動目標框架。Linux 建置時以暫存的 `powershell` 替代指令略過複製 Windows 原生 DLL 的建置後步驟，未修改建置檔。

```bash
dotnet build tests/VzAiStudio.Tests/VzAiStudio.Tests.csproj -c Debug -p:EnableWindowsTargeting=true
dotnet test tests/VzAiStudio.CoreHostTests/VzAiStudio.CoreHostTests.csproj -c Debug -p:EnableWindowsTargeting=true --no-build
dotnet test tests/VzAiStudio.HeadlessTests/VzAiStudio.HeadlessTests.csproj -c Debug -p:EnableWindowsTargeting=true --no-build
```

| 專案建置 | 錯誤 | 警告 |
| --- | --- | --- |
| `VzAiStudio.Tests` | 0 | 0（增量建置；初次建置記錄到既有專案的 17 個平台警告） |
| `VzAiStudio.CoreHostTests` | 0 | 0 |
| `VzAiStudio.HeadlessTests` | 0 | 0 |

| 測試 | 結果 |
| --- | --- |
| `VzAiStudio.CoreHostTests` | 39 通過、0 失敗、0 略過 |
| `VzAiStudio.HeadlessTests` | 79 通過、11 失敗、1 略過（共 91） |

與基準一致。11 項失敗都是 Linux 缺少含 LibTorch 的 `VzAiStudio.Native`：`WorkstationSdkParityTests` 6 項、`LatencySizeAndCompareTests` 4 項、`MultiModelStressTests` 1 項。略過的 1 項是 CUDA 測試。

## Windows 待驗證

Linux 無法執行 WPF，修正後的 WPF 測試尚未在 Windows 上執行。請在不使用畫面的時段或雲端 Windows 環境執行：

```powershell
dotnet test tests\VzAiStudio.Tests\VzAiStudio.Tests.csproj -c Debug --filter "FullyQualifiedName~OnScreenKeyboardModeWpfTests|FullyQualifiedName~OnScreenKeyboardEditingWpfTests|FullyQualifiedName~FlowCardInteractionWpfTests|FullyQualifiedName~ImageSourceMemoryTrainTests.GrayColorGuard_DefaultCancel_AndConfirmDialog|FullyQualifiedName~SegmentationToolbarSplitterTests|FullyQualifiedName~UiVendorStringScanTests|FullyQualifiedName~SegmentationGalleryReloadTests|FullyQualifiedName~FlowTemplateUiTests|FullyQualifiedName~P0ProjectSwitchAndWindowRegressionTests|FullyQualifiedName~ProductVersionTests.AboutDialog_ShowsAssemblyVersion|FullyQualifiedName~PersistentFlowEmbeddedWorkspaceTests|FullyQualifiedName~ImageLoaderCrossThreadTests|FullyQualifiedName~WpfTestHostTests" --logger "console;verbosity=normal" --blame-hang --blame-hang-timeout 3m
```
