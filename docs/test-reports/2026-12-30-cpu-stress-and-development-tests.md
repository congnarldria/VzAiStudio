# 2026-12-23 至 2026-12-30 開發過程與 CPU 壓力測試

**繁體中文** · [English](2026-12-30-cpu-stress-and-development-tests.en.md) · [日本語](2026-12-30-cpu-stress-and-development-tests.ja.md)

[返回測試報告索引](README.md)

本報告整理 Git 提交訊息與早期交接紀錄中的測試結果，依時間由新到舊排列。日期為提交時間（UTC+8），原始資料未記載確切測試時間時不另行推測。若原始紀錄未說明環境，則標示為「未記錄」。

## CPU 多模型同時推論壓力測試

來源提交 `4480e71`（2026-12-30 10:55，UTC+8），分支 `stage5-cpustress`，經 `bd3e1ad` 併入 `main`。`FlowCli stress` 支援同行程或獨立行程的多模型 CPU 推論，記錄延遲、記憶體與 CPU 使用率，並比對同時執行與單獨執行的結果。

| 項目 | 結果 |
| --- | --- |
| 建置 | Release 建置 0 錯誤。 |
| 測試專案 | 所有測試專案皆已執行；提交訊息未列出各項數字。 |
| 雲端壓力測試 | 使用合成小模型，三種設定各跑 3 分鐘；超過 1000 ms 的次數為 0。 |

這是簡短的雲端合成測試，不代表本機 RTX 2080 Ti 電腦的長時間 CPU 壓力測試結果。

## 2026-12-30 分支測試

| 提交時間（UTC+8） | 提交 | 環境 | 範圍與結果 |
| --- | --- | --- | --- |
| 2026-12-30 12:28 | `484274c` | Linux | 從記憶體快取讀取訓練影像。Release 建置 0 錯誤、0 警告；CoreHostTests 23/23 通過（新增 16 項）。其餘可在 Linux 執行的測試仍有失敗，失敗項與修改前基準相同，原因為缺少 Windows 原生 DLL 及 CPU 執行緒分配；WPF 測試無法在 Linux 執行。 |
| 2026-12-30 12:17 | `a1f8573` | 雲端，無 GPU；2080 Ti 實機 | 修正前，2080 Ti 上 DETR 微調因裝置不一致而以 `0xC0000409` 結束。修正後，雲端 Release 建置 0 錯誤，`VzAiStudio.Tests` 934 項通過，其餘套件通過，無 `nvcuda.dll` 時未崩潰；當時 CUDA 微調仍待 2080 Ti 複驗。此修正所在的合併後來由 `1700ecb` 還原。 |
| 2026-12-30 11:37 | `09c1a0c` | 未記錄 | 狀態列硬體使用狀態與長作業進度面板並存。建置成功；`VzAiStudio.Tests` 937 項通過。 |
| 2026-12-30 10:36 | `2c6b72e` | 未記錄 | 流程節點進度。Debug 建置通過；`VzAiStudio.Tests` 939 項通過；ClassWeight 8、Yolo 4、Headless 20（CUDA 略過 1）、CoreHost 7、CpuShare 8 通過。 |
| 2026-12-30 09:50 | `dcccebf` | 未記錄 | 流程列分割節點新增訓練與推論圖示。Debug 建置通過，634 項測試全部通過。 |
| 2026-12-30 08:41 | `eda228b` | 雲端，無 GPU | SAM worker：單元測試只驗證通訊協定、CPU 路徑與 worker 失敗時的回退；未驗證 GPU。 |

## RTX 2080 Ti 複驗發現的問題

| 提交時間（UTC+8） | 提交 | 環境 | 範圍與結果 |
| --- | --- | --- | --- |
| 2026-12-30 03:49 | `73ec06b` | RTX 2080 Ti | FlowCli bench 未指定執行緒時原為單執行緒；CPU 實測牙傷約 248 ms、鏽水約 176 ms，未達 150 ms 目標。改為與 SDK 相同的 auto。此提交記錄的是修正前的量測。 |
| 2026-12-30 03:49 | `6da345e` | RTX 2080 Ti | 500 張灰階 BMP：第一次載入 2097 ms，第二次 4128 ms，但第二次磁碟命中已是 500/500；當時機器負載高。測試改為驗證解碼次數與快取命中率。 |
| 2026-12-30 03:49 | `dd09508` | RTX 2080 Ti 電腦 | 類別權重短訓練在複驗時，加權與未加權的 IoU、Recall 都是 0。重跑三次及 ClassWeight.Tests 全套皆通過：未加權 IoU 0.183、Recall 0.183；加權 IoU 0.674、Recall 1。 |
| 2026-12-29 23:46 | `d2dca8e` | RTX 2080 Ti | 類別權重短訓練是 2080 Ti 上 880 項測試中唯一失敗的項目。修正後，`VzAiStudio.Tests` 與 `VzAiStudio.ClassWeight.Tests` 的 Release 子集各 8 項通過、0 失敗。 |
| 2026-12-29 23:45 | `682a1b1` | CPU | RT-DETR 裝置修正。原生 Release 建置 0 錯誤；CPU 上 DETR 自我測試結束碼 0，RT-DETR／D-FINE 彩色與灰階四組皆通過；`DetrDetectionTests` 8 項通過、0 失敗。當時 CUDA 仍待複驗。 |
| 2026-12-29 23:41 | `39f04ae` | 未記錄 | YOLO11 BatchNorm 檢查修正。原生 Release 建置 0 錯誤；Yolo11DetectionTests Release 4 項通過、0 失敗；當時 CUDA 門檻仍待 2080 Ti 複驗。 |
| 2026-12-29 23:40 | `2e10638` | 未記錄 | LibTorch 與 SAM 共用 cuDNN 9。原生 Release 建置 0 錯誤；`SamProviderSelectorTests` Release 29 項通過、0 失敗。 |
| 2026-12-29 23:40 | `c9ac281` | 未記錄 | SAM CUDA 版本探測修正。`TryParseVersion` 相關 Release 測試 14 項通過、0 失敗。 |

## 2026-12-29 功能與回歸測試

| 提交時間（UTC+8） | 提交 | 環境 | 範圍與結果 |
| --- | --- | --- | --- |
| 2026-12-29 21:55 | `5c7f0bc` | 未記錄 | 修正工作站與 SDK 比對不一致。`VzAiStudio.Tests` 相關子集 78 項、HeadlessTests 16 項全部通過；Release 建置 0 警告、0 錯誤。 |
| 2026-12-29 16:03 | `10b4a23` | Windows（MSVC） | 修正五項 SDK 問題。原生 DLL 與 C# 方案的 Debug／Release 皆 0 錯誤；Debug 與 Release 測試皆 824 項通過；另以 net472 x64 驗證合成資料訓練與推論。 |
| 2026-12-29 14:02 | `17a99e9` | Linux | 修正 RT-DETR／D-FINE 訓練後 BatchNorm 狀態。Debug／Release 原生與 C# 建置 0 錯誤；原生自我測試四組皆通過：RT-DETR 彩色 IoU 0.849、灰階 0.840；D-FINE 彩色 0.917、灰階 0.886。 |
| 2026-12-29 13:48 | `ef78742` | i7-9700 | 原有多模型 CPU 推論：兩條兩段式流程同時執行時，牙傷由 178 ms 增至 254 ms，紅鏽由 64 ms 增至 136 ms。這是引入自動核心分配前的量測。 |
| 2026-12-29 12:49 | `3978910` | 未記錄 | 減少 CPU 推論配置與灰階重複計算。HeadlessTests 的灰階快取、灰階裁切與單通道擷取對照皆通過；IncrementalReplay 結果與改前相同（Dice 98.04%、機率 0.7983）。 |
| 2026-12-29 12:49 | `3ef0ec7` | Linux | 新增 FlowCli。Debug／Release 建置 0 錯誤；HeadlessTests 9 項通過；`--help` 可執行，缺少工程資料夾時結束碼 1。 |
| 2026-12-29 12:49 | `81988cb` | 未記錄 | 修正幾何匹配後備路徑。修正前失敗案例的中心誤差為 10.126 px；修正後原生路徑最大中心誤差 1.129 px、最小 IoU 0.9188，C# 後備路徑最大中心誤差 0.898 px、最小 IoU 0.9534。 |
| 2026-12-29 12:42 | `606ea62` | Linux | 新增 RT-DETR-R18 與 D-FINE-N。Debug／Release 建置 0 錯誤；CPU 煙霧推論與 1 epoch 偵測頭微調通過；CenterNet 自我測試通過；WPF 測試未在此環境執行。 |
| 2026-12-29 12:40 | `7252e1b` | net10.0 宿主 | EfficientAD 與 PatchCore 煙霧測試 11 項全部通過。 |
| 2026-12-29 12:38 | `1bb0879` | Linux，無 GPU | SAM 的 ONNX Runtime CUDA 支援。Debug／Release 建置 0 錯誤；執行 26 項 SAM 單元測試（含模擬探測）。缺少 CUDA 元件時，CPU 選項仍可建立。 |
| 2026-12-29 12:35 | `62f17d9` | Linux | X-AnyLabeling／ISAT 檔案交換。Debug／Release 建置 0 錯誤；net10.0 宿主執行 7 項來回測試。 |
| 2026-12-29 11:57 | `9c74e34` | Linux / Wine | SAM 智能標註：SAM 15 項全過。其他測試仍有失敗，原因為原生程式只有未連結 LibTorch 的 stub，以及 Wine 量測 WPF 時字型導致 FailFast；當時仍需在 Windows 跑完整套件。 |
| 2026-12-29 09:03 | `98347e1` | Linux | 內嵌調色盤、預設綠色缺陷與清空標註。Debug／Release 建置 0 警告、0 錯誤；相關 179 項測試通過。 |
| 2026-12-29 08:59 | `e9fd891` | Linux | 筆刷預設 5／25／50／100 px。Debug／Release 建置 0 警告、0 錯誤；相關 38 項測試通過。 |
| 2026-12-29 08:27 | `ad85ae9` | RTX 2080 Ti；Linux | 長時間作業背景執行與進度顯示。搬離 Windows 前，該批測試在 2080 Ti 上 633/633 通過；之後又修正評估詳細指標在 UI 執行緒計算的問題，該部分當時尚未重跑。Linux Debug／Release 建置 0 警告、0 錯誤。 |
| 2026-12-29 06:19 | `2e4ece9` | RTX 2080 Ti | 常駐上方流程列與內嵌工作區。在本機以 Windows UI Automation 做全流程點測，`studio.log` 為 0 錯誤、0 個 `BINDING_ERROR`。 |
| 2026-12-29 05:49 | `a0471b8` | 未記錄 | 加強 `studio.log` 與右鍵選單。Debug 與 Release 建置皆 0 警告、0 錯誤；Release 測試 626/626 通過。 |
| 2026-12-29 05:21 | `ca2f2d9` | 未記錄 | 修正切換工程污染流程等階段 1 問題。`dotnet test VzAiStudio.sln -c Release`：623/623 通過。 |

## 2026-12-23 至 2026-12-28 早期測試

| 提交時間（UTC+8） | 提交 | 環境 | 範圍與結果 |
| --- | --- | --- | --- |
| 2026-12-28 20:37 | `8a902a1` | RTX 2080 Ti | 最佳化分割後處理記憶體池並修正測試硬體設定污染。全套 620/620 通過；後處理 782×582 為 3.96 ms／張，640×480 為 2.53 ms／張。 |
| 2026-12-28 16:25 | `7c1f16b` | 未記錄 | `.vzmodel` 產線 SDK、多模型 CPU 排程與畫布升級。`dotnet test`：603/603 通過。 |
| 2026-12-28 07:31 | `83b1d71` | CPU 與 RTX 2080 Ti | Debug／Release 建置 0 警告、0 錯誤；Debug 完整回歸連續兩輪 553/553 通過。詳見真實螺絲端對端對照報告。 |
| 2026-12-27 17:06 | `3b9d257` | CUDA / CPU | 修正智慧標註、五模組標註儲存與模型匯出。292/292 通過；CUDA 與純 CPU 的真實螺絲分割端對端驗證通過。 |

2026-12-23：[BOT交接計劃.md](../../BOT交接計劃.md) 記錄第 2 至 13 階段的 `VzAiStudio.Core` 與單元測試已在雲端 Linux 編譯並通過測試；當時 WPF 主畫面仍待在 `DESKTOP-VBD690S` 手動驗收，雲端沒有實際開啟桌面視窗。原始紀錄未提供這些早期階段的測試數量。

## 尚未併入 main 的 DETR 分支

以整理本報告時的 `main`（`ba01ed9`）為準，`merge/detr-models-into-main`（`7975561`，2026-12-30 16:47，UTC+8）尚未併入。該分支包含 `9853d97`：關閉 GraphExecutor 最佳化後，RT-DETR 與 D-FINE 的四個檔案在 CPU 與 CUDA 的 `forward()` 都能通過；先前關閉最佳化之前出現 `invalid vector subscript`。提交訊息沒有其他測試總數。

[真實螺絲端對端對照測試](2026-12-28-real-screw-end-to-end-benchmark.md)
