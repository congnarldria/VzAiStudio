# VzAiStudio 測試報告

**繁體中文** · [English](README.en.md) · [日本語](README.ja.md)

所有測試完成後，都應在此目錄提交繁體中文（`.md`）、英文（`.en.md`）與日文（`.ja.md`）報告。檔名使用 `YYYY-MM-DD-簡短主題`，並同步更新三份索引。報告只記錄可核實的結果；略過、待執行與環境限制須明確標示。

以下依時間由新到舊排列。所有日期與時間皆為台北時間（UTC+8）。

| 日期（UTC+8） | 報告 | 提交 | 範圍 | 環境 | 結果摘要 |
| --- | --- | --- | --- | --- | --- |
| 2026-12-31 09:54–10:05 | [2026-12-31 舊分支整併與第三方商用軟體名稱清除](2026-12-31-old-branches-merge-and-name-cleanup.md) · [EN](2026-12-31-old-branches-merge-and-name-cleanup.en.md) · [日本語](2026-12-31-old-branches-merge-and-name-cleanup.ja.md) | `6331949`, `c34f3a7`, `9091b3d`, `384b957`, `30a2859`, `a7e8b4d`, `dd11b8b` | 5 條舊分支整併、衝突處理、清除第三方商用軟體名稱 | Linux，.NET SDK | 4 個專案建置 0 錯誤；CoreHostTests 38/38 通過；完整無頭測試 79 通過、11 項因缺少 LibTorch 原生庫失敗、1 略過；名稱搜尋 0 筆 |
| 2026-12-31 08:20–08:23 | [2026-12-31 DETR 模型分支整合建置與測試](2026-12-31-detr-models-merge-test.md) · [EN](2026-12-31-detr-models-merge-test.en.md) · [日本語](2026-12-31-detr-models-merge-test.ja.md) | `dfe5864`, `2036f98` | DETR 模型與裝置修正整合、螢幕鍵盤、流程卡、2026 自動標註 | Linux，.NET SDK 10.0.405 | 3 個專案建置 0 錯誤；指定篩選 63/63、CoreHostTests 獨立專案 38/38 通過；完整無頭測試 79 通過、11 項因缺少 LibTorch 原生庫失敗、1 略過 |
| 2026-12-31 07:58 | [2026-12-31 Windows 本機 WPF 流程卡、螢幕鍵盤與 2026 自動標註測試](2026-12-31-windows-wpf-flowcard-keyboard-autolabel-tests.md) · [EN](2026-12-31-windows-wpf-flowcard-keyboard-autolabel-tests.en.md) · [日本語](2026-12-31-windows-wpf-flowcard-keyboard-autolabel-tests.ja.md) | `7b496f4` | 流程卡互動、鍵盤拖曳保留模式、2026 自動標註 | Windows 10 `DESKTOP-VBD690S`（RTX 2080 Ti） | 83/83 通過（0 失敗、0 略過，3 秒） |
| 2026-12-30 20:30–20:52 | [2026-12-30 雲端 Windows UI 測試](2026-12-30-cloud-windows-ui-test.md) · [EN](2026-12-30-cloud-windows-ui-test.en.md) · [日本語](2026-12-30-cloud-windows-ui-test.ja.md) | `ba01ed9` | 專案、流程、手動標註、狀態列、螢幕鍵盤 | 雲端 Windows，僅 CPU；1920×1080、1600×900 | 主要流程通過；發現英文鍵盤拖曳後跳回注音（重現 2 次）；未測注音實際打字 |
| 2026-12-30 | [2026-12-30 螢幕鍵盤、深色折疊區與流程卡互動測試](2026-12-30-keyboard-expander-flowcard-tests.md) · [EN](2026-12-30-keyboard-expander-flowcard-tests.en.md) · [日本語](2026-12-30-keyboard-expander-flowcard-tests.ja.md) | `e831036`, `9f00d13`, `42ef52f` | 螢幕鍵盤、深色折疊區、流程卡互動 | Windows 10 `DESKTOP-VBD690S`；離線測試 | Windows 28/28 通過；流程卡離線 18/18、合計 51/51 通過；9 項流程卡 WPF 測試待執行 |
| 2026-12-30 | [2026-12-30 完整 UI 與 Stage 5 整合測試](2026-12-30-ui-stage5-integration-test.md) · [EN](2026-12-30-ui-stage5-integration-test.en.md) · [日本語](2026-12-30-ui-stage5-integration-test.ja.md) | `18f80a5`; `a7a0b69`, `f9d2a59`, `665f623`, `f1616cf`, `04f53bf`, `ce40e2a` | 8 個 UI 分支與 Stage 5 整合，及整合後修正 | 雲端 Windows（僅 CPU）；`DESKTOP-VBD690S`（RTX 2080 Ti） | 1,128 通過、0 失敗、1 略過；本機 CUDA 建置完成 |
| 2026-12-23 – 2026-12-30 | [2026-12-23 至 2026-12-30 開發過程與 CPU 壓力測試](2026-12-30-cpu-stress-and-development-tests.md) · [EN](2026-12-30-cpu-stress-and-development-tests.en.md) · [日本語](2026-12-30-cpu-stress-and-development-tests.ja.md) | `3b9d257` … `484274c` | CPU 壓力測試、DETR、各開發階段回歸；另列未合併的 DETR 分支 | Linux、雲端 Windows、RTX 2080 Ti 等 | CPU 合成壓力測試中超過 1000 ms 的次數為 0；其餘依提交列出，保留當時的失敗與限制 |
| 2026-12-29 – 2026-12-30 | [Stage 5 夜間整合測試（2026-12-29 至 2026-12-30）](2026-12-29-stage5-nightly-tests.md) · [EN](2026-12-29-stage5-nightly-tests.en.md) · [日本語](2026-12-29-stage5-nightly-tests.ja.md) | `b05a7bf`, `fdcd157`, `427adc6`, `9846967`, `ef6de34`, `3dfaf74` | Stage 5 夜間整合、DETR 自我測試、CPU 訓練 | 雲端 Windows，無 GPU | `nightly3` 的 `VzAiStudio.Tests` 972 項通過；`cudafix2` 與 `nightly2` 各有 1 項效能測試首次失敗，重跑通過 |
| 2026-12-29 | [2026-12-29 Windows CPU GUI 實測](2026-12-29-windows-cpu-gui-test.md) · [EN](2026-12-29-windows-cpu-gui-test.en.md) · [日本語](2026-12-29-windows-cpu-gui-test.ja.md) | `0c675a4` / `fb12dc4` | 完整 GUI 流程與 CPU 訓練 | Windows Server 2022，僅 CPU，1024×768 | 建置與啟動成功；當時發現多項介面與評估問題 |
| 2026-12-28 | [2026-12-28 真實螺絲端對端對照測試](2026-12-28-real-screw-end-to-end-benchmark.md) · [EN](2026-12-28-real-screw-end-to-end-benchmark.en.md) · [日本語](2026-12-28-real-screw-end-to-end-benchmark.ja.md) | `3b9d257` + `83b1d71` | 真實生鏽與螺牙螺絲訓練、CPU／CUDA 推論對照 | 純 CPU 與 RTX 2080 Ti | 回歸測試連續兩輪 553/553 通過；CPU 與 CUDA 輸出一致；樣本少且螺牙標註有限制 |
