# 產線尾部耗時、預熱與新尺寸

產線硬性要求：預熱之後，任何一張圖的單次推論都不得超過 1 秒。RTX 2080 Ti 上兩個兩段式 `.vzmodel` 同時跑時，平均大約 43 ms，但單次最大曾到 1.15–1.27 秒。每個測試行程都是新行程，因此要分開看 CUDA 延遲初始化、cuDNN 演算法搜尋、TorchScript 依形狀特化，以及第二段裁切尺寸幾乎每張都不同這件事。

牙傷與銹水兩個專案，第一段每次抓到的 ROI 大小都會變，第二段輸入尺寸幾乎每張都不同。預熱無法窮舉所有裁切尺寸。

## 目前設定

| 項目 | 預設 | 如何恢復舊行為 |
| --- | --- | --- |
| cuDNN benchmark | 關閉。第一次遇到新的 `(N,C,H,W)` 時不再窮舉演算法。 | `VZ_CUDNN_BENCHMARK=1` |
| TorchScript profiling／executor | 關閉 profiling，改走 SIMPLE executor，避免依第一次看到的形狀特化後在新尺寸 bailout 再編譯。兩段式分割本身是 eager UNet，不走 TorchScript；YOLO／RT-DETR 才走 JIT。 | `VZ_JIT_PROFILING=1` |
| Conv+BN 融合 | 開啟。載入權重時做一次，不依輸入尺寸重做。 | `VZ_DISABLE_CONV_BN_FUSION=1` |
| RepVGG 重參數融合 | 開啟。同樣是載入時折疊，不依尺寸重編。 | `VZ_DISABLE_REPARAM_FUSION=1` |
| 開啟模型預熱 | `VzModelSession.Open` 與工作站載入工程預設開啟。 | `runtime_config.json` 的 `EnableWarmup=false`，或 `VzModelOpenOptions.EnableWarmup=false`。關閉後仍可明確呼叫 `Warmup(n)` |
| 分桶補邊 | `CropPadMultiple=0`（不補） | 設成 32 等倍數才會補邊 |

預熱不依賴真實圖片。第一段用模型訓練輸入尺寸的黑圖；第二段跳過上游，直接用代表尺寸與批次的黑圖，跑到連續兩次耗時相對差小於設定比例，或達到次數上限。黑圖在第一段找不到工件，若整條流程只跑黑圖，第二段不會執行。預熱會記錄總耗時、次數、最後一次耗時，並由 `VzModelSession.LastWarmup` 回傳。CPU 模式同樣預熱。

原生分割推論會先把裁切圖以最近鄰縮放到訓練的 `inputWidth`／`inputHeight`，UNet 看到的卷積尺寸其實固定；變動的是縮放來源、把機率圖插值回裁切尺寸，以及配置大小。LibTorch 不像 TensorRT，不需要把裁切長寬固定成單一值。

## 分桶補邊為什麼不當預設

做法是把裁切後的長寬補到固定倍數，推論後再把機率圖裁回原尺寸，而且只在右、下補 0，不先縮放。前提是結果要和不補邊一致，或差異可接受。

這條路徑裡，補邊發生在原生縮放到訓練尺寸之前。補上的 0 會一起被縮放，原圖內容佔訓練張量的比例改變，等於改了縮放。因此預設維持不補邊。

## 本機 CPU 量測

環境：Windows，CPU-only LibTorch，無 GPU。合成兩段流程，訓練輸入 96×96。8 張圖的寬高全部不同（123×90 到 183×125），預熱後對每張先跑一次（新尺寸第一次），再跑同一張第二次（穩態）。裁切組合不補邊時有 24 種，確認不是同一尺寸重複跑。

| 方案 | 新尺寸第一次平均 | 新尺寸第一次最大 | 同尺寸第二次平均 | 同尺寸第二次最大 | 第一次減第二次 |
| --- | --- | --- | --- | --- | --- |
| (a) 不補邊，cudnn benchmark 關、JIT profiling 關、融合維持載入時開啟 | 34.63 ms | 46.39 ms | 32.79 ms | 45.67 ms | 1.84 ms |
| (b) 長寬補到 32 的倍數再裁回 | 28.21 ms | 32.13 ms | 27.53 ms | 31.90 ms | 0.68 ms |

同一張 123×90 灰階圖，補到 128×96 再裁回，與不補邊的機率平均絕對差 **0.1144**，最大絕對差 **0.9874**。差異不可接受。

FlowCli `bench --device cpu` 以 3 張不同尺寸、每張 2 次：預熱 26 次、898.1 ms；整體最大 55.56 ms，超過 1000 ms 的次數 0。

CPU 耗時跟 intra-op 執行緒數有關。SDK `VzModelSession.Open` 與工作站預設都是 auto：`max(1, 實體核心 ÷ 目前開著的 CPU 模型數)`，不是 1。`FlowCli bench` 未指定 `--threads` 時也用 auto，並把實際執行緒數寫入 `bench.json` 的 `cpuIntraOp`。先前 bench 預設 intra_op=1，2080 Ti 上牙傷約 248 ms、鏽水約 176 ms，進不了 150 ms；改成 4 或 8 執行緒後分別約 122／71 ms 與 121／73 ms。要比 CPU 目標時，先看 `bench.json` 裡實際用了幾條執行緒。

**建議預設用 (a)。** CPU 上新尺寸第一次只比穩態多幾毫秒，遠低於 1 秒。(b) 沒有把尾部再壓低到值得改結果的程度，而且會改變縮放。`CropPadMultiple` 維持 0。GPU 上若仍看到新尺寸尖峰，先確認沒有設 `VZ_CUDNN_BENCHMARK=1`，再用下面的複驗指令量每張不同尺寸的最大值。

這台機器沒有 RTX 2080 Ti，上面的數字不能代替現場 GPU 複驗。

## 2080 Ti 複驗

影像資料夾裡每一張的寬或高都要不同，不要只用同一張圖重複跑。`--duration 1800` 是同一行程連跑 30 分鐘，期間輪流使用資料夾內的圖。通過條件：預熱後最大值遠低於 1 秒，超過 1000 ms 的次數為 0。

請先把兩個真實專案匯出成 `.vzmodel`，並準備「每張尺寸都不同」的影像資料夾。

```bat
set FLOWCLI=VzAiStudio.FlowCli.exe
set THREAD=D:\VzAiStudio\Projects\ThreadDamage_2Stage_20261229\流程.vzmodel
set RUST=D:\VzAiStudio\Projects\RedRust_2Stage_20261229\流程.vzmodel
set THREAD_IMG=D:\VzAiStudio\Projects\ThreadDamage_2Stage_20261229\複驗影像_尺寸各異
set RUST_IMG=D:\VzAiStudio\Projects\RedRust_2Stage_20261229\複驗影像_尺寸各異
set OUT=D:\VzAiStudio\latency-retest

rem 單模型、GPU、30 分鐘
%FLOWCLI% bench --model %THREAD% --images %THREAD_IMG% --out %OUT%\thread-gpu --device cuda --duration 1800 --threshold-ms 1000
%FLOWCLI% bench --model %RUST% --images %RUST_IMG% --out %OUT%\rust-gpu --device cuda --duration 1800 --threshold-ms 1000

rem 單模型、CPU、30 分鐘。未寫 --threads 時與 SDK 相同，使用 auto。
%FLOWCLI% bench --model %THREAD% --images %THREAD_IMG% --out %OUT%\thread-cpu --device cpu --duration 1800 --threshold-ms 1000
%FLOWCLI% bench --model %RUST% --images %RUST_IMG% --out %OUT%\rust-cpu --device cpu --duration 1800 --threshold-ms 1000

rem 兩模型同時、GPU、30 分鐘
%FLOWCLI% bench --concurrent %THREAD% %RUST% --images %THREAD_IMG% --out %OUT%\concurrent-gpu --device cuda --duration 1800 --threshold-ms 1000 --threads 1

rem 兩模型同時、CPU、30 分鐘
%FLOWCLI% bench --concurrent %THREAD% %RUST% --images %THREAD_IMG% --out %OUT%\concurrent-cpu --device cpu --duration 1800 --threshold-ms 1000 --threads auto
```

每次推論會寫入 `bench.csv` 或 `bench-concurrent.csv`，欄位包含序號、模型、裝置、各段耗時、總耗時、影像尺寸、裁切尺寸。摘要會列出 P50／P99／P99.9／最大值、超過門檻次數，以及第一次與之後分開的統計。請核對 CSV 裡的 `image_w`／`image_h` 與 `crop_sizes` 確實在變。

需要舊的 cuDNN 搜尋或 JIT profiling 時，才在行程環境加上對應變數；複驗預設不要加。
