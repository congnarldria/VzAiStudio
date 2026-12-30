# Stage 5 夜間整合測試（2026-12-29 至 2026-12-30）

**繁體中文** · [English](2026-12-29-stage5-nightly-tests.en.md) · [日本語](2026-12-29-stage5-nightly-tests.ja.md)

[返回測試報告索引](README.md)

來源：[docs/NIGHTLY_進度.md](../NIGHTLY_進度.md)。環境為無 GPU、沒有 `nvcuda.dll` 的雲端 Windows。當時記錄指出 CUDA 修正仍須在 RTX 2080 Ti 複驗。各子集與完整套件可能重疊，因此不將數字相加。原始筆記標示部分日期為 2026-12-29；下表的日期採記錄提交換成 UTC+8 後的時間。未記錄確切測試版本時，列出的是**記錄該結果的提交**。

## 主要測試套件

| 輪次 | 記錄提交與時間（UTC+8） | `VzAiStudio.Tests` |
| --- | --- | --- |
| `stage5-nightly3` | `3dfaf74` — 2026-12-30 11:24 | 通過 972；未列出失敗數 |
| `stage5-nightly2` | `ef6de34` — 2026-12-30 09:49 | 932 通過、1 失敗、合計 933，耗時 54 分 12 秒 |
| `stage5-cudafix2` | `9846967` — 2026-12-30 08:29 | 第一次：921 通過、1 失敗、合計 922 |
| `stage5-nightly`：cudafix 與 testfix 合併後 | `427adc6` — 2026-12-30 06:46 | Release：921 通過、0 失敗、0 略過，耗時 42 分 6 秒 |
| `stage5-nightly`：compare-fix 與 latency 合併後 | `fdcd157` — 2026-12-30 02:25 | Release：916 通過、0 失敗、0 略過，耗時 59 分 56 秒；Debug：916 通過、0 失敗、0 略過，耗時 58 分 25 秒 |
| `stage5-nightly`：YOLO 內嵌提示修正後 | `b05a7bf` — 2026-12-29 17:26 | Release：880 通過、0 失敗、0 略過，耗時 55 分 42 秒；另單獨重跑新增提示測試與 ImageLoader 相關測試，2 項通過、0 失敗 |
| `stage5-nightly`：sdkfix 合併後、YOLO 提示修正前 | `b05a7bf` — 2026-12-29 17:26 | Release：875 通過、0 失敗、0 略過，耗時約 1 小時 2 分；SdkFix、CPU 執行緒、DETR 文件、SAM 子集 26 項通過、0 失敗 |

## 失敗與重跑

| 輪次 | 內容 |
| --- | --- |
| `stage5-nightly2` | 既有測試 `RustLabChroma_Performance_Release_Cpu_Under5Ms` 失敗：782×582 中位數 5.37 ms，上限 5 ms。同一項重跑三次都通過。 |
| `stage5-cudafix2` | 既有測試 `RepVgg_CpuInferenceSpeed_BeforeAndAfterReparam_AndVsStandardUNet` 失敗，原始紀錄歸因於雲端排程抖動影響 256×256 速度對照。同一項重跑兩次都通過。 |
| 較早的 `stage5-nightly` | 第一次原生建置失敗，原因是 `far` 變數與 Windows 巨集衝突，已改名為 `farDist`。先前失敗的 `VzNativeBridge_SetAndGetCpuThreads_Works` 已在 `c9cc978` 修正，後續完整測試未再失敗。 |

## 其他測試套件

| 輪次 | `ClassWeight` | `YoloTests` | `HeadlessTests` | `CoreHostTests` | `CpuShare.Tests` | 其他通過項目 |
| --- | --- | --- | --- | --- | --- | --- |
| `nightly3` | 8 | 4 | 21；略過 1（CUDA） | 7 | 8 | 隔離測試 5；SAM／worker 26；流程模板 14 |
| `nightly2` | 8 | 4 | 20；略過 1（CUDA） | 7 | 8 | 隔離測試 5；SAM／worker 26 |
| `cudafix2` | 8 | 4 | 20 | 7 | 8 | — |
| `nightly`: cudafix + testfix | 8 | 4 | 20 | 7 | 8 | 隔離測試 5 |
| `nightly`: compare-fix + latency（Debug 與 Release 各一輪） | 8 | 4 | 20 | 7 | 8 | — |
| `nightly`: sdkfix | 8 | 4 | 9 | 7 | 8 | — |

表中數字除特別標示外皆為通過數。略過 CUDA 比對的原因是使用 CPU 版 LibTorch。

## 建置、CPU 回退與其他驗證

| 輪次 | 結果 |
| --- | --- |
| `nightly3` | 原生 CPU Release 重編成功，原生 DLL 版本 `0.1.0.0`；C# 方案與 ClassWeight.Tests Release 0 錯誤。無 `nvcuda.dll` 時 FlowCli `--help` 正常結束，SamWorker 無參數時顯示用法且未崩潰。nightly3 與 nightly2 複驗腳本加上 `-SkipBuild -SkipFullTests`：cuda 與 tests 通過，samworker 因無 nvcuda 略過，結束碼 0。 |
| `nightly2` | 原生 CPU Release 重編成功，DLL 1,790,464 bytes；C# 方案與 ClassWeight.Tests Release 0 錯誤、0 警告。`cudaAvailable=false`。複驗腳本（`-SkipBuild -SkipFullTests`）：cuda 與 tests 通過，samworker 略過，結束碼 0。 |
| `cudafix2` | 原生 CPU Release 建置成功；C# Release 0 錯誤、0 警告。無 `nvcuda.dll` 時裝置探測結束碼 0，行程未崩潰。測試前後真實使用者資料目錄都不存在，models 未被建立或刪除。 |
| `nightly`: cudafix + testfix | 原生 CPU Release DLL 1,773,056 bytes；C# 與額外測試專案 Release 0 錯誤、0 警告。`SdkFixVerify` net472：結束碼 0，CPU 訓練 6 epoch，`lastLoss=0.820939`。 |
| `nightly`: compare-fix + latency | 原生與 C# 的 Debug、Release 皆 0 錯誤。`IncrementalReplay_StratifiedDeterministic_AndPreventsForgettingOnCpu` 連續 3 次通過。`SdkFixVerify` net472 結束碼 0，CPU 訓練 6 epoch，`lastLoss=0.799115`。 |
| `nightly`: sdkfix | `SdkFixVerify` net472 結束碼 0，CPU 訓練 6 epoch，`lastLoss=0.886868`。 |

## DETR 原生 CPU 自我測試

在 Windows 上使用 CPU 與合成資料執行，結束碼 0。訓練為 20 epoch、batch 4；四組皆通過梯度檢查，loss 下降、bestIoU ≥ 0.3、logitDiff < 1e-3，且 `running_mean` 不變。

| 架構 | 通道 | firstLoss | lastLoss | bestIoU | logitDiff |
| --- | --- | --- | --- | --- | --- |
| RtDetrR18 | 彩色 | 1207.3 | 379.986 | 0.855222 | 2.38419e-07 |
| RtDetrR18 | 灰階 | 1187.54 | 589.509 | 0.774674 | 4.76837e-06 |
| DFineN | 彩色 | 1767.66 | 1242.01 | 0.92408 | 0.000124931 |
| DFineN | 灰階 | 2138.1 | 1218.28 | 0.932645 | 8.84533e-05 |

## CPU 分割訓練與 WPF 檢查

使用合成示範專案，流程為視圖轉換 → 分割 → 綜合判定，在 CPU 上訓練 SmallDefect 4 epoch。程式偵測不到 CUDA 後自動改用 CPU；loss 由 1.0503 降至 0.9282。`FlowCli export-flow` 與 `FlowCli compare --device cpu` 結束碼皆為 0；比對 2 張影像，不一致 0 張，個體與缺陷矩形最大差皆為 0 px，最小遮罩 IoU 為 1。

同一時期以 UI Automation 操作 WPF 並截取主畫面、圖庫、即時記錄、訓練設定及缺權重提示。檢查時發現內嵌分割訓練缺少 YOLO 缺權重提示，已在 `ceb371e` 補上；背景載入 BMP 後綜合判定曾因執行緒擁有權失敗，已在 `166f201` 修正。
