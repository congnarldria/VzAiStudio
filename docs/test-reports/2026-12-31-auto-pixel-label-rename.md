# 2026-12-31 自動像素標記改名與自動標註文件更新

[繁體中文](2026-12-31-auto-pixel-label-rename.md) · [English](2026-12-31-auto-pixel-label-rename.en.md) · [日本語](2026-12-31-auto-pixel-label-rename.ja.md)

- 時間：2026-12-31 10:36–10:38（台北時間 UTC+8）
- 基底：`origin/main` `d6cd112`
- 工作分支：`ui/rename-anomaly-prelabel`
- 受測提交：`6f884c9`
- 環境：Linux，.NET SDK 10.0.405；建置參數 `-p:EnableWindowsTargeting=true`

## 變更內容

- 將「本機特徵貼邊預標（免訓練草稿）」改為「自動像素標記（免訓練，CPU）」，同步更新狀態訊息、工具提示、說明頁、三語 README 與其他說明文件。
- 下拉顯示由 `[本地可用] 本機特徵貼邊預標（免訓練草稿）（不規則遮罩）` 改為 `[本地可用] 自動像素標記（免訓練，CPU）（不規則遮罩）`。
- 內部供應者識別碼 `local-edge-feature-mask`、類別與設定鍵維持不變。
- 依目前程式更新 `docs/AUTO_LABELING.md`、英文版與日文版：SAM 2.1／HQ-SAM 2 與局部裁切、本機 Ollama 分割預標、雲端建議清單均已接入；MM-Grounding-DINO 與 YOLOE-26 只有目錄與介面，App 無法執行。三語文件新增模型程式、權重及雲端服務的授權表與官方來源，無法確認者標為未確認。README、OVERVIEW 與內建說明中相同的過時敘述也已修正。

## 建置

| 專案 | 錯誤 | 警告 |
| --- | --- | --- |
| `VzAiStudio.App` | 0 | 17 |
| `VzAiStudio.Tests` | 0 | 0 |
| `VzAiStudio.HeadlessTests` | 0 | 0 |
| `VzAiStudio.CoreHostTests` | 0 | 0 |

建置警告與修改前相同；`VzAiStudio.App` 的 17 個警告為既有警告。

## 測試

| 測試 | 修改後 | 修改前（`d6cd112`） |
| --- | --- | --- |
| `VzAiStudio.CoreHostTests` | 39 通過、0 失敗、0 略過 | 38 通過、0 失敗、0 略過 |
| `VzAiStudio.HeadlessTests` | 79 通過、11 失敗、1 略過（共 91） | 79 通過、11 失敗、1 略過（共 91） |

新增的 `AutoPixelLabelDisplayNameTests.LocalEdgeFeatureMask_ShowsNewDisplayName_AndKeepsProviderId` 通過，確認新顯示名稱、下拉文字與原有供應者識別碼。

無頭測試的 11 項失敗皆為缺少含 LibTorch 的 `VzAiStudio.Native`：`WorkstationSdkParityTests` 6 項、`LatencySizeAndCompareTests` 4 項、`MultiModelStressTests` 1 項。略過的 1 項為 CUDA 測試。失敗與略過項目和修改前完全相同，沒有新增失敗。

文字搜尋：整個受版本控制的工作樹中，「特徵貼邊」「貼邊預標」「免訓練草稿」以及未採用的中間名稱均為 0 筆（新增本報告前檢查；本報告為說明改名而引用舊名稱）。獨立的「貼邊框選」「貼邊點選」工具名稱未變更。

## 授權紀錄

`THIRD_PARTY_NOTICES` 已記錄 SAM／MobileSAM／EfficientSAM，但尚未列入 SAM 2.1、HQ-SAM 2、Ollama 與 Qwen、MM-Grounding-DINO、YOLOE-26 及雲端服務。這些模型未隨此變更加入，應用程式也不會自動下載；本檔未修改 `THIRD_PARTY_NOTICES`，未加入任何權重。

## 限制

- 未在 Windows 執行 `VzAiStudio.Tests` 或實際操作 WPF 介面。
- 授權以官方公開資料核對；LocateAnything-3B 等無法確認的項目已在文件中標示未確認。
- 未實際執行 Ollama、雲端或 SAM 模型推論。
