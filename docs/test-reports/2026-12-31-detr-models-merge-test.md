# 2026-12-31 DETR 模型分支整合建置與測試報告

- 語言：[繁體中文](2026-12-31-detr-models-merge-test.md) | [English](2026-12-31-detr-models-merge-test.en.md) | [日本語](2026-12-31-detr-models-merge-test.ja.md)
- 返回索引：[測試報告總索引](README.md)

## 整合範圍

- **測試日期**：2026-12-31 08:20–08:23（UTC+8）
- **測試 Commit**：`2036f98`
- **測試環境**：Linux，.NET SDK 10.0.405，Debug；獨立 Git 工作目錄。未使用仁杰的 Windows 電腦。
- 以 `origin/main`（`a77d47b`）為基準，一般合併 `origin/merge/detr-models-into-main`（`7975561`），產生合併提交 `dfe5864`，無合併衝突，雙方檔案內容均保留。
- 已確認 `stage5-detrfix`（`9853d97`）、`feature/detr-models`（`88b076e`）與原 `main` 都是結果的祖先。直接合併 `feature/detr-models` 會在 2 個檔案發生衝突，因此選用已先整合過的合併分支。
- **補回先前還原的內容**：`stage5-detrfix` 曾由 `1700ecb` 還原，整合後首次建置 `VzAiStudio.Tests` 出現 3 個編譯錯誤（缺少 `RunJitDeviceGraphSelfTest`、`RunDetrSelfTest` 參數不符）。`2036f98` 補回其餘 16 個檔案中的裝置修正、C# 與原生橋接、逾時處理及腳本，並保留 `main` 的記憶體訓練與新版裝置改寫程式。

## 建置結果（修正後）

| 專案 | 警告 | 錯誤 |
| --- | --- | --- |
| `VzAiStudio.App` | 17（既有平台及相關分析警告） | 0 |
| `VzAiStudio.Tests` | 0 | 0 |
| `VzAiStudio.HeadlessTests` | 0 | 0 |

專案檔沒有變更；`EnableWindowsTargeting` 僅透過命令列傳入，未加入 net11。相對於原 `main` 的變更未發現禁用廠商名稱。

## 測試結果

| 測試 | 通過 | 失敗 | 略過 | 總計 |
| --- | --- | --- | --- | --- |
| `VzAiStudio.HeadlessTests`，篩選 `CoreHostTests` | 0 | 0 | 0 | 0（無符合的測試） |
| `VzAiStudio.HeadlessTests`，篩選 `Detr\|OnScreenKeyboard\|FlowCardInteraction\|AutoLabeling2026` | 63 | 0 | 0 | 63 |
| `VzAiStudio.CoreHostTests` 獨立專案，全部測試 | 38 | 0 | 0 | 38 |
| `VzAiStudio.HeadlessTests`，額外執行全部測試 | 79 | 11 | 1 | 91 |

- 指定篩選的 63 項包含螢幕鍵盤 45 項與流程卡 18 項；此無頭專案中沒有名稱符合 DETR 或 AutoLabeling2026 的測試。
- DETR 目錄、DETR 匯出與 2026 自動標註由獨立的 `VzAiStudio.CoreHostTests` 驗證：DETR 目錄 4 項、DETR 匯出 4 項、2026 自動標註 7 項、外部標註往返 7 項、訓練快取與混合格式 16 項，全部通過。
- 額外的完整無頭測試有 11 項失敗，原因皆為找不到含 LibTorch 的 `VzAiStudio.Native`；1 項 CUDA 測試因原生 DLL 未載入而略過。上述各組測試有重疊，不相加計算。

## 執行指令

```bash
export PATH="/workspace/tools-pwsh:$PATH"
dotnet build src/VzAiStudio.App/VzAiStudio.App.csproj -c Debug -p:EnableWindowsTargeting=true
dotnet build tests/VzAiStudio.Tests/VzAiStudio.Tests.csproj -c Debug -p:EnableWindowsTargeting=true
dotnet build tests/VzAiStudio.HeadlessTests/VzAiStudio.HeadlessTests.csproj -c Debug -p:EnableWindowsTargeting=true
dotnet test tests/VzAiStudio.HeadlessTests/VzAiStudio.HeadlessTests.csproj -c Debug -p:EnableWindowsTargeting=true --no-build --filter CoreHostTests
dotnet test tests/VzAiStudio.HeadlessTests/VzAiStudio.HeadlessTests.csproj -c Debug -p:EnableWindowsTargeting=true --no-build --filter "Detr|OnScreenKeyboard|FlowCardInteraction|AutoLabeling2026"
dotnet test tests/VzAiStudio.CoreHostTests/VzAiStudio.CoreHostTests.csproj -c Debug -p:EnableWindowsTargeting=true
dotnet test tests/VzAiStudio.HeadlessTests/VzAiStudio.HeadlessTests.csproj -c Debug -p:EnableWindowsTargeting=true --no-build
```

## 限制與後續確認

- 此 Linux 環境沒有 CMake 與 C++ 編譯器，本次未建置原生 C++ DLL，也未執行 Windows WPF 介面測試或 RTX 2080 Ti 實機測試。`VzAiStudio.Tests` 僅建置，未執行。
- 後續在 Windows 上需重新建置原生 DLL，再開啟檢測訓練畫面確認可選擇新增的 DETR 架構。
- 只能在 RTX 2080 Ti 確認：載入 RT-DETR／D-FINE 權重進行 CUDA 推論及少量影像微調，確認不再出現裝置不一致或 `invalid vector subscript`；並確認 CPU 模式仍可使用。
