# 同行程多模型 CPU 推論超過 1 秒：證據、修正與複驗

日期：2026-12-30 與 2026-12-31 壓測證據。2026-12-31 依今晚逐筆資料重寫結論。

## 現象

在 i7-9700（8 核）／Win10 上跑 CPU 壓力測試，硬性規定是任何一次超過 1000 ms 都不接受。

### 2026-12-30，`main` `9f00d13`，auto-inproc，35 分鐘

- 17:37:05.173 牙傷總耗時 1526.95 ms，segment-2 infer 1391.98 ms
- 約 90 ms 後紅鏽總耗時 1433.94 ms，segment-2 infer 1355.94 ms
- 兩個模型結束時間只差 2.86 ms
- 當時沒有逐筆 GC 欄位。其他設定最大值在 260–512 ms

### 2026-12-31，`abcbc45`（`stage5-spikefix` 合併 `main` `a52c00d`），auto-inproc，30 分鐘

- 牙傷 9181 筆，平均 183.20、P99 266.86、最大 780.40 ms
- 紅鏽 13278 筆，平均 121.12、P99 210.53、最大 1055.56 ms
- 18:08:42.937（UTC 10:08:42.937）紅鏽 1055.556 ms：segment-1 infer 697.524 ms、segment-2 infer 353.969 ms
- 該筆 GC0／1／2 的 delta 都是 0，`gc_pause_delta_ms=0`
- 預熱後兩個模型各 intra=4。`OMP_WAIT_POLICY` 與 `KMP_BLOCKTIME` 皆未設定
- 報告結束碼欄已是整數 4，但腳本行程本身仍可能回傳 0

昨晚 auto-inproc 平均為牙傷 177.49、紅鏽 112.66。今晚平均與 P99 都比較高，而且第 10–22 分鐘兩個模型吞吐量一起下降。

## 已證實

1. **今晚這次超過 1 秒的尖峰不是 .NET GC。**  
   1055.556 ms 那一筆發生時，GC 次數與暫停增量都是 0。整個 30 分鐘裡，`gc_pause_delta_ms` 最大只有 4.368 ms，沒有任何一筆超過 10 ms。38 筆超過 400 ms 的樣本中，只有 4 筆期間出現過 GC，而且那些 GC 暫停都不到 1 ms。有 GC 的樣本平均 153.98 ms，沒有 GC 的樣本最大反而到 1055.56 ms。

2. **大型延遲落在原生 infer，而且兩個模型常常一起變慢。**  
   超過 400 ms 的 38 筆，時間幾乎都在 `segment-1` 或 `segment-2` 的 infer，前處理與後處理仍是數毫秒。多起事件裡，牙傷與紅鏽在數十毫秒內一起結束，例如：
   - elapsed 996.161／996.169：675.72 ms 與 681.01 ms，結束差 8 ms，當時 CPU 掉到 24.8%
   - elapsed 1321.054／1321.053：530.62 ms 與 889.52 ms，結束差 1 ms，當時 CPU 掉到 21.3%
   - elapsed 1430.593／1430.589：481.12 ms 與 463.97 ms，結束差 4 ms
   - 1055.56 ms 那一筆結束時，牙傷也剛以 780.40 ms 結束，兩者差 55 ms

3. **尖峰當下行程 CPU 下降，私有記憶體沒有像 12/30 那樣一起掉下去。**  
   1055 ms 前後數秒，CPU 從約 46% 降到 21–23%。私有記憶體仍在 2729–2795 MB 之間起伏。12/30 那次則是 CPU 掉到 14.179%，私有記憶體從 2842.5 MB 降到 2815.5 MB。兩晚都出現「雙模型對齊結束 + CPU 下降」，但今晚已能排除 .NET GC。

4. **第 10–22 分鐘是整段變慢，不是單張圖尺寸異常。**  
   0–10 分鐘：牙傷平均 171.57 ms、紅鏽 110.07 ms，CPU 平均 90.5%。  
   10–22 分鐘：牙傷平均 197.69 ms、紅鏽 136.31 ms，CPU 平均 78.0%。  
   22–30 分鐘：牙傷平均 178.64 ms、紅鏽 116.05 ms，CPU 平均 86.5%。  
   牙傷只有 112×552 與 782×582，紅鏽只有 112×112 與 658×492。同一尺寸在尖峰以外仍是一百多毫秒。

5. **12/30 把尖峰寫成 .NET GC，是推測，不是已證實結論。**  
   當時沒有逐筆 GC 計數。今晚補上量測後，同樣型態的超過 1 秒事件可以在 GC 完全沒跑的情況下出現。

6. **壓測腳本結束碼沒有交回呼叫端。**  
   `exitcode.txt` 已寫 4，但腳本在寫完 `REPORT.md` 後沒有 `exit`，所以呼叫端看到的 `LASTEXITCODE` 可以是 0。

## 雲端對照：OpenMP 等待策略

在這台 4 邏輯處理器、沒有 `nvcuda.dll` 的 Windows VM 上，用合成雙模型 auto-inproc 各跑 60 秒：

| 條件 | 灰階樣本 | 灰階平均／最大 ms | 彩色樣本 | 彩色平均／最大 ms |
| --- | --- | --- | --- | --- |
| 修正前 `55e82a6`，等待策略未設定 | 2173 | 26.80／203.77 | 1671 | 35.09／231.33 |
| 修正後、程式預設 PASSIVE／KMP_BLOCKTIME=0 | 2832 | 20.40／89.96 | 2220 | 26.23／53.47 |

修正前最大的幾筆是兩個模型在同一毫秒一起結束，GC delta=0。同一套診斷在修正過程的對照跑裡顯示：快取鎖等待約 0.002 ms，檔案戳記約 0.4 ms，原生牆鐘約 180–224 ms，執行緒 CPU 時間卻只有約 0–16 ms。改成被動等待後，吞吐量上升，最大值明顯下降。這證明雲端這組尾部延遲來自 OpenMP 主動自旋互相搶核，不是 .NET GC，也不是快取鎖或權重檔戳記。

仁杰電腦是 8 核，今晚 1055 ms 尖峰是否同一機制，仍要用同一套診斷欄在該機複驗。機制相容：當時 `OMP_WAIT_POLICY` 與 `KMP_BLOCKTIME` 都未設定，兩個模型一起變慢，CPU 下降。

## 尚未在 8 核機器上證實的項目

1. **仁杰電腦上的 1055 ms 是否就是 OpenMP 自旋。**  
   雲端已證實自旋會造成雙模型同時變慢。8 核實機仍要看修正後的 30 分鐘 auto-inproc，以及 `nativeWallMs`、`threadCpuMs`、`cacheLockWaitMs`、`stampMs`。

2. **OpenMP／ATen 執行緒數不一致。**  
   推論時只在目前執行緒呼叫 `omp_set_num_threads`，沒有改行程共用的 `at::set_num_threads`。預熱回報 intra=4，但今晚沒有逐筆記錄 `at::get_num_threads()`。若 ATen 實際仍用另一個數字，兩個模型同時 forward 時可能過度訂閱或互相卡住。

3. **前一版 GC 延遲模式與今晚變慢的關係。**  
   `SustainedLowLatency` 沒有阻止 gen2（今晚仍有 185 次 `gc2_delta>0`），也沒有消除尖峰。它沒有造成超過 10 ms 的 GC 暫停。今晚整體變慢，也可能來自合併後的 `main`、機器當下負載，或上述原生等待。雲端無法把這些因素拆開。因此撤掉這個沒有效果的 GC 延遲模式，避免之後再把它當成修正。

4. **12/30 兩個模型在 2.86 ms 內一起結束。**  
   這仍比較像行程級或機器級停頓，而不是單張裁切尺寸。在沒有 GC 欄位與原生診斷的情況下，不能再把它寫成 blocking GC。

可以排除或降低嫌疑的項目：

- 兩段式分割是 eager UNet，不走 TorchScript。裁切尺寸在視窗內本來就會變。
- 壓測影像在開始前已載入；`stress.csv` 在整段結束後才寫出。尖峰當下的 infer 時間不含事後寫 CSV。
- 分割模型快取鎖在取得 eval 模型後會釋放，forward 本身不持有這把鎖。問題若在鎖，比較可能是取模型前的等待，而不是 forward 期間握鎖。
- RF-DETR-Seg 不是這次牙傷／紅鏽兩段式專案的推論路徑。

## 這次程式修正

- 撤掉 `GCLatencyMode.SustainedLowLatency`。12/31 已證明尖峰可以在 GC delta=0 時發生。
- 保留推論緩衝池，但文件不再把它寫成尖峰修正。
- 權重路徑正規化與檔案戳記改到快取鎖外面做，縮短持鎖時間。
- 原生推論增加低開銷診斷：牆鐘、執行緒 CPU 時間、快取鎖等待、檔案戳記、forward 牆鐘、intra／ATen／OpenMP 執行緒數、同行程並發推論數。
- `FlowCli stress` 把上述欄位寫進 `stress.csv`；超過 1000 ms 的 `spike-*.log` 也寫入 `native_diag`。
- 壓測腳本在結束時把最差結束碼交回呼叫端。
- 若機器沒有設定，載入 LibTorch／OpenMP 前將 `OMP_WAIT_POLICY` 設為 `PASSIVE`、`KMP_BLOCKTIME` 設為 `0`。機器已指定時不覆寫。
- 保留只匯出一次模型、結束碼欄只寫整數、以及 GC 量測。

沒有把門檻調高。RF-DETR-Seg 路徑保留。

## 2080 Ti 電腦複驗（總時間控制在 60 分鐘內）

在已建置的 `stage5-spikefix` 工作樹執行：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\cpu_spike_diag_2080ti.ps1 `
  -OutputDir D:\VzAiStudio_runs\cpu_spike_diag_20261231 `
  -ThreadProject D:\VzAiStudio\Projects\ThreadDamage_2Stage_20261229 `
  -RustProject D:\VzAiStudio\Projects\RedRust_2Stage_20261229 `
  -LibTorchDir D:\third_party\libtorch `
  -Warmup 3
```

這支腳本會依序跑：

1. auto-inproc 12 分鐘
2. cpushare-inproc 12 分鐘
3. fixed4-inproc 12 分鐘
4. auto-inproc，並設定 `OMP_WAIT_POLICY=ACTIVE`、`KMP_BLOCKTIME=200`，再跑 12 分鐘

若只要重跑原本的 30 分鐘 auto-inproc：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\cpu_stress_2080ti.ps1 `
  -OutputDir D:\VzAiStudio_runs\cpu_stress_spikefix_auto_inproc `
  -DurationMinutes 30 `
  -Config Auto `
  -Isolation InProc `
  -Segment Auto `
  -ThreadProject D:\VzAiStudio\Projects\ThreadDamage_2Stage_20261229 `
  -RustProject D:\VzAiStudio\Projects\RedRust_2Stage_20261229 `
  -LibTorchDir D:\third_party\libtorch `
  -Warmup 3
echo LASTEXITCODE=$LASTEXITCODE
```

通過條件：兩個模型的最大 ms 都低於 1000，而且腳本行程結束碼為 0。若仍有超過 1000 ms，打開該段的 `spike-*.log`，對照：

- `gc2_delta`、`gc_pause_delta_ms`：排除或確認 .NET GC
- `native_diag` 的 `cacheLockWaitMs`、`stampMs`：看是不是卡在快取鎖或權重檔戳記
- `threadCpuMs` 與 `nativeWallMs`：牆鐘遠大於 CPU 時間代表在等
- `atenThreads`、`ompThreads`、`intraThreads`、`concurrentInfer`：看執行緒池是否不一致或重疊
- 同一秒附近另一個模型是否也變慢，以及 `resource.csv` 的 CPU 是否下降
