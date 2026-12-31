# 同行程多模型 CPU 推論超過 1 秒：根因與修正

日期：2026-12-30 壓測證據，2026-12-31 修正。

## 現象

在 i7-9700（8 核）／Win10 上跑 `main` `9f00d13` 的 CPU 壓力測試，六種設定裡只有 **auto-inproc** 失敗：

- 17:37:05.173 牙傷 `ThreadDamage_2Stage` 總耗時 1526.95 ms，其中 segment-2 infer 1391.98 ms
- 90 ms 後 17:37:05.263 紅鏽 `RedRust_2Stage` 總耗時 1433.94 ms，segment-2 infer 1355.94 ms

其他設定最大值都在 260–512 ms。沒有崩潰，一致性 0 筆不符。

## 根因（依證據，不是猜測）

這是**行程層級的停止全世界停頓**，發生在兩個模型都進入第二段推論的時候。證據如下。

1. **兩個模型幾乎同時結束。**  
   牙傷開始於 `2026-12-30T09:37:05.1736549Z`，耗時 1526.954 ms，結束於 09:37:06.700。  
   紅鏽開始於 `09:37:05.2637931Z`，耗時 1433.939 ms，結束於 09:37:06.697。  
   結束時間只差 **2.86 ms**。若是單一模型重編或單張裁切尺寸異常，不會兩個模型對齊到同一個毫秒。

2. **停頓當下 CPU 崩潰、私有記憶體下降。**  
   `resource.csv` 在 concurrent 經過 203.281 秒時，CPU 從約 81% 掉到 **14.179%**，私有記憶體從 2842.5 MB 降到 **2815.5 MB**。工作集被作業系統修剪不會讓私有位元組下降；這比較像 GC 回收後把記憶體還給堆積。

3. **同一行程、同樣 intra=4 的後續設定沒有這次停頓。**  
   cpushare-inproc 同樣是兩個模型、每個 4 條執行緒，CPU 最低仍有 62%，最大 353 ms。因此不是「兩個模型各開 4 執行緒」本身必然超過 1 秒。

4. **可以排除的項目。**  
   - 兩段式分割是 eager UNet，不走 TorchScript。`vz_torch_runtime.cpp` 預設關閉 JIT profiling。裁切尺寸在視窗內本來就會變，其他張沒有秒級尖峰。  
   - `vz_jit_device.cpp` 的 `setGraphExecutorOptimize(false)` 只在 DETR 載入路徑呼叫。這次壓測沒有載入 DETR。  
   - 分割模型快取鎖在取得 eval 模型後立刻釋放，兩個不同模型可以並發前向。  
   - 尖峰圖的尺寸（牙傷 112×552、紅鏽 658×492）在該視窗其他樣本也出現，那些樣本仍是一百多毫秒。

原始壓測沒有記錄 GC 次數與暫停時間，所以無法從舊 CSV 直接讀出 gen2 計數。但「兩模型同一毫秒結束 + CPU 掉到 14% + 私有記憶體下降」與 blocking GC 停頓一致。修正後的 `FlowCli stress` 會把這些量測寫進每一筆，超過 1 秒再寫 `spike-*.log`。若下次仍超過 1 秒，可直接看 `gc2_delta` 與 `gc_pause_delta_ms` 判斷是不是 GC。

推論熱路徑每次都會配置機率圖、裁切圖、色彩前處理暫存，這些陣列多半進入大型物件堆積。配置速率高時，即使 FlowCli 已開伺服器 GC 與並行 GC，仍可能出現一次超過 1 秒的完整停頓。兩個模型的 `InferMs` 把這段停頓算進去，所以看起來像 segment-2 突然變成 1.3 秒。

本機 Windows VM（4 邏輯處理器、CPU-only LibTorch）合成雙模型 auto-inproc 短壓測 60 秒：灰階 3431 筆、平均 16.74 ms、最大 38.33 ms；彩色 2698 筆、平均 21.49 ms、最大 46.45 ms；超過 1000 ms 為 0。期間 `gc2_delta>0` 出現 269 次，但單次 GC 暫停最大只有 1.52 ms。

## 修正

- 推論執行緒重用位元組／float 緩衝，減少 LOH 配置。
- 色彩前處理暫存改走陣列池。
- 開啟 `.vzmodel` 工作階段期間使用 `GCLatencyMode.SustainedLowLatency`，避免推論期間做 blocking 完整回收；最後一個工作階段釋放後恢復。
- `FlowCli stress` 每筆記錄 GC 次數、暫停毫秒、執行緒數；超過 1000 ms 寫詳細 log。
- 壓測腳本只匯出一次模型，結束碼只寫整數。

沒有把門檻調高，也沒有改 DETR／RF-DETR 檔案。

## 2080 Ti 電腦複驗（只跑 auto-inproc，約 30 分鐘）

在已建置的 `stage5-spikefix` 工作樹執行：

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
```

通過條件：兩個模型的最大 ms 都低於 1000，結束碼為 0。若仍有超過 1000 ms，打開該段的 `spike-*.log` 與 `stress.csv` 的 `gc2_delta`、`gc_pause_delta_ms`。
