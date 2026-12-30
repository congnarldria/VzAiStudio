# VzAiStudio Runtime SDK 工程筆記

本文件說明產線程式如何引用 `VzAiStudio.Runtime`，載入 `.vzmodel` 並完成推論。內容以現場部署與呼叫順序為主。

English notes follow the Chinese section. 日本語のメモは英語の後にあります。

---

## 繁體中文

### 1. 範圍

產線 SDK 是 `VzAiStudio.Runtime`，目標框架為 `net472` 與 `net10.0`。主控台範例 `samples/VzAiStudio.RuntimeConsole` 以 .NET Framework 4.7.2 x64 建置。檢視範例 `samples/VzAiStudio.RuntimeViewer` 以 `net10.0-windows` WinForms 開圖、推論，並以綠色框畫出個體與缺陷。

舊的 `VzAiStudio.Sdk`（僅 `net10.0`）不是本文件的對象。

### 2. 部署需要的檔案

把下列檔案放在產線 exe 旁，或在第一次探測／推論前呼叫 `VzNativeBridge.ConfigureDllDirectories`：

| 檔案 | 用途 |
| --- | --- |
| `VzAiStudio.Runtime.dll` | 受控 SDK |
| `Newtonsoft.Json.dll` | JSON |
| `VzAiStudio.Native.dll` | 原生引擎，只應有這一顆 |
| LibTorch 相依 DLL | 例如 `c10.dll`、`torch_cpu.dll`、`torch.dll`、`libiomp5md.dll` |
| `.vzmodel` | 整條流程封裝 |

可用環境變數 `VZ_LIBTORCH_DIR` 指向 LibTorch 根目錄或其 `lib` 目錄。權重與客戶影像不要放進原始碼倉庫。

### 3. CPU-only 部署

沒有 NVIDIA 顯卡、也沒有 `nvcuda.dll` 的電腦必須能完成推論。

- 使用 CPU 版 LibTorch。
- `DeviceMode.Auto`：偵測不到可用 CUDA 時改走 CPU FP32，並在 `DeviceStatusMessage` 寫明原因。
- `DeviceMode.Cpu`：強制 CPU FP32，並停用 FP16。
- `DeviceMode.Cuda`：沒有 GPU 或 `nvcuda.dll` 時擲出 `VzRuntimeException`，代碼 `CudaUnavailable`，行程不應崩潰。

探測：`VzNativeBridge.ProbeDevice()`、`VzNativeBridge.IsNvCudaPresent()`。

### 4. CUDA 部署

- 安裝對應的 NVIDIA 驅動，確認 `System32\nvcuda.dll` 存在。
- 使用與驅動相容的 CUDA 版 LibTorch。
- `Auto` 在 CUDA 可用時走 GPU；可在 `runtime_config.json` 設定 `enableFp16`。
- CPU 路徑一律 FP32。

CUDA 版 LibTorch 會延遲載入 `torch_cuda.dll`／`c10_cuda.dll`。程式先確認 `nvcuda.dll` 存在才載入這些檔案。無驅動電腦仍建議改用 CPU 版 LibTorch。

### 5. 建議呼叫順序

1. 視需要設定原生 DLL 與 LibTorch 目錄。
2. `VzModelSession.Open`。預設會預熱。若關閉開啟時的自動預熱，之後仍可明確呼叫 `Warmup(3)` 至 `Warmup(5)`。
3. 以 `UpdateRuntimeConfig` 或旁路 `runtime_config.json` 調整門檻。不要改 manifest 的骨幹、通道數與類別數。
4. 把相機緩衝包成 `VzCameraImage`。灰階 1 通道、彩色 3 通道 RGB。BMP 寬度不是 4 的倍數時，把含補位的 stride 傳進去。
5. `Run` 一次跑完整條流程。讀 `Decision`、`Instances`、`Defects`（分數與面積）、`StageTimings`。
6. 批次處理資料夾並寫 CSV。
7. `Dispose`。可重複呼叫。

同一個 `VzModelSession` 的 `Run`／`Warmup`／`UpdateRuntimeConfig`／`Dispose` 會序列化。多執行緒時仍建議一條推論執行緒對應一個實例；不同實例可以並行。

### 6. API 摘要

- `VzModelSession.Open(path)`／`Open(path, VzModelOpenOptions)`
- `Warmup`／`WarmupDetailed`／`LastWarmup`
- `Run(VzCameraImage, VzRunOptions)`
- `RuntimeConfig`、`UpdateRuntimeConfig`、`SaveRuntimeConfig`
- `ResolvedDevice`、`DeviceStatusMessage`、`CpuIntraThreads`、`IsDisposed`
- `VzCameraImage(width, height, channels, pixels, stride)`
- `VzInspectionResult.Decision`、`Instances`、`Defects`、`StageTimings`
- `VzNativeBridge.ProbeDevice`、`IsNvCudaPresent`

矩形是原圖座標，原點在左上。分割缺陷的 `Score` 是該區域前景像素的平均機率。`Area` 是原圖像素數。

### 7. 錯誤代碼

`VzRuntimeException.Code`：

| 代碼 | 意義 |
| --- | --- |
| `Unknown` | 未分類 |
| `ModelNotFound` | 找不到 `.vzmodel` |
| `InvalidPackage` | 封裝缺檔或格式不符 |
| `CudaUnavailable` | 強制 CUDA 但本機不可用 |
| `InvalidImage` | 尺寸、通道、stride 或緩衝長度無效 |
| `Disposed` | 工作階段已釋放（目前以 `ObjectDisposedException` 擲出，訊息說明需重新 `Open`） |
| `NativeFailure` | 原生引擎失敗 |
| `ReadOnlyManifest` | 嘗試修改唯讀結構 |
| `StageNotFound` | 找不到階段可調參數 |

舊呼叫端只讀 `Message` 仍可運作。

### 8. 常見問題

**找不到 nvcuda.dll**  
`IsNvCudaPresent()` 為 false。`Auto` 改用 CPU 並寫明原因。`Cuda` 擲出 `CudaUnavailable`。範例在沒有 `nvcuda.dll` 時應正常結束，不應在 DLL 初始化期崩潰。

**第一次推論慢**  
Open 預設預熱。若關閉預設預熱，請在收第一張現場圖之前呼叫 `Warmup(3)` 到 `Warmup(5)`。第一次載入原生 DLL 與權重也會比較久。

**記憶體**  
每個 `VzModelSession` 會把權重解到暫存目錄，原生引擎再依該路徑快取模型。`Dispose` 會釋放此實例對應的原生快取並刪除暫存目錄。產線應在換型或結束時釋放實例。`KeepRawNativeJson = false` 可少留原生 JSON。不要長期握著大量 `ReturnMasks` 結果。

### 9. 效能調校

- CPU 執行緒：`CpuIntraThreads = 0` 表示自動，約為實體核心數除以同時開啟的 CPU 模型數。大於 0 表示固定 N。也可在 `runtime_config.json` 設 `cpuThreadMode` 為 `auto` 或 `fixed`。
- 多模型共用 CPU：同一行程開多個 CPU 模型時，推論前會依目前 CPU 模型數重算執行緒。GPU 模型不計入。不要再手動把每個模型都設成佔滿全部核心。
- 一條執行緒一個 runner 最單純。若必須共用同一個 runner，直接呼叫即可，SDK 會序列化；吞吐量會低於多實例。

### 10. 範例

```text
dotnet build samples\VzAiStudio.RuntimeConsole\VzAiStudio.RuntimeConsole.csproj -c Release
samples\VzAiStudio.RuntimeConsole\bin\Release\net472\VzAiStudio.RuntimeConsole.exe --model flow.vzmodel --image a.bmp --device auto --warmup 4

dotnet build samples\VzAiStudio.RuntimeViewer\VzAiStudio.RuntimeViewer.csproj -c Release
samples\VzAiStudio.RuntimeViewer\bin\Release\net10.0-windows\VzAiStudio.RuntimeViewer.exe
```

無參數啟動檢視程式會開視窗。加上 `--self-test --model ... --folder ... --csv ...` 可在命令列跑完整流程。

---

## English

### 1. Scope

The production SDK is `VzAiStudio.Runtime` (`net472` and `net10.0`). `samples/VzAiStudio.RuntimeConsole` is a .NET Framework 4.7.2 x64 console. `samples/VzAiStudio.RuntimeViewer` is a `net10.0-windows` WinForms viewer that opens an image, runs inference, and draws instance and defect boxes in green.

### 2. Files to deploy

Place these next to the production executable, or call `VzNativeBridge.ConfigureDllDirectories` before the first probe or run:

- `VzAiStudio.Runtime.dll`, `Newtonsoft.Json.dll`
- `VzAiStudio.Native.dll` (the only native engine DLL)
- LibTorch runtime DLLs such as `c10.dll`, `torch_cpu.dll`, `torch.dll`, `libiomp5md.dll`
- the `.vzmodel` package

`VZ_LIBTORCH_DIR` may point at the LibTorch root or its `lib` folder. Do not put customer images or trained weights in source control.

### 3. CPU-only deployment

A machine with no NVIDIA GPU and no `nvcuda.dll` must still finish inference.

- Use CPU LibTorch.
- `Auto` falls back to CPU FP32 and records the reason in `DeviceStatusMessage`.
- `Cpu` forces CPU FP32 and disables FP16.
- `Cuda` throws `VzRuntimeException` with code `CudaUnavailable` when CUDA is not usable. The process should not crash.

### 4. CUDA deployment

Install a matching NVIDIA driver and confirm `nvcuda.dll` is present. Use a CUDA LibTorch build that matches the driver. `Auto` selects the GPU when CUDA is available. FP16 is optional and applies only on CUDA.

CUDA LibTorch delay-loads `torch_cuda.dll` and `c10_cuda.dll`. The runtime checks for `nvcuda.dll` before loading those files. CPU LibTorch is still the safer choice on machines without a driver.

### 5. Call order

Open the package, warm up three to five times, apply thresholds from `runtime_config.json`, wrap the camera buffer as `VzCameraImage` (1-channel gray or 3-channel RGB; pass BMP stride when width is not a multiple of 4), call `Run`, read OK/NG, instance boxes, defect boxes, scores, areas, and stage timings, write CSV for a folder, then `Dispose`.

One runner per inference thread is the simplest rule. The same session serializes `Run`, `Warmup`, `UpdateRuntimeConfig`, and `Dispose`. Different sessions may run in parallel.

### 6. API notes

Rectangles are in original-image coordinates. Defect `Score` is the mean foreground probability of the region. `Area` is the pixel count on the original image.

### 7. Error codes

`ModelNotFound`, `InvalidPackage`, `CudaUnavailable`, `InvalidImage`, `ReadOnlyManifest`, `StageNotFound`, `NativeFailure`, `Unknown`. A disposed session throws `ObjectDisposedException` with a message that asks the caller to `Open` again.

### 8. FAQ

Missing `nvcuda.dll`: `Auto` uses CPU; forced `Cuda` fails with `CudaUnavailable`; samples should exit normally.

Slow first inference: keep warmup enabled, or call `Warmup` before the first production image.

Memory: dispose sessions when the model is swapped or the process stops. `Dispose` releases the native cache for that session’s extracted weights.

### 9. Tuning

`CpuIntraThreads = 0` means automatic threads: physical cores divided by the number of CPU models in the process. A positive value fixes N. GPU models are not counted. Do not give every model all cores.

---

## 日本語

### 1. 範囲

生産ライン向け SDK は `VzAiStudio.Runtime`（`net472` と `net10.0`）です。`samples/VzAiStudio.RuntimeConsole` は .NET Framework 4.7.2 x64 のコンソールです。`samples/VzAiStudio.RuntimeViewer` は `net10.0-windows` の WinForms で、画像を開き、推論し、個体枠と欠陥枠を緑で描きます。

### 2. 配置するファイル

実行ファイルと同じ場所に `VzAiStudio.Runtime.dll`、`Newtonsoft.Json.dll`、`VzAiStudio.Native.dll`、LibTorch の DLL、`.vzmodel` を置きます。初回の探索や推論より前に `VzNativeBridge.ConfigureDllDirectories` を呼んでも構いません。`VZ_LIBTORCH_DIR` で LibTorch の場所を指定できます。顧客画像や学習済み重みはソース管理に入れないでください。

### 3. CPU のみの配置

NVIDIA GPU も `nvcuda.dll` もない機械でも推論を完了できる必要があります。CPU 版 LibTorch を使います。`Auto` は CUDA が使えないとき CPU FP32 に切り替え、理由を `DeviceStatusMessage` に残します。`Cuda` を強制して使えない場合は `CudaUnavailable` を返し、プロセスは落ちないようにします。

### 4. CUDA の配置

対応する NVIDIA ドライバを入れ、`nvcuda.dll` があることを確認します。ドライバに合う CUDA 版 LibTorch を使います。FP16 は CUDA のときだけ有効です。ドライバのない機械では CPU 版 LibTorch の方が安全です。

### 5. 呼び出し順

モデルを開き、3〜5 回ウォームアップし、`runtime_config.json` でしきい値を調整し、`VzCameraImage`（1 チャネル灰階または 3 チャネル RGB。幅が 4 の倍数でない BMP は stride を渡す）で `Run` します。全体の OK/NG、個体枠、欠陥枠、スコア、面積、段階ごとの時間を読み、フォルダを CSV に出し、最後に `Dispose` します。

推論スレッドごとに runner を一つ持つのが簡単です。同じセッションの `Run` などは直列化されます。別セッションは並行できます。

### 6. エラーコード

`ModelNotFound`、`InvalidPackage`、`CudaUnavailable`、`InvalidImage`、`ReadOnlyManifest`、`StageNotFound`、`NativeFailure`、`Unknown`。解放済みセッションは `ObjectDisposedException` を投げ、再度 `Open` するよう伝えます。

### 7. よくある質問

`nvcuda.dll` がない場合、`Auto` は CPU を使います。強制 `Cuda` は `CudaUnavailable` になります。サンプルは異常終了しない想定です。

初回推論が遅い場合は、ウォームアップを有効にするか、最初の現場画像の前に `Warmup` を呼びます。

メモリは、型替えや終了時にセッションを解放してください。`Dispose` はそのセッションが展開した重みのネイティブキャッシュを外します。

### 8. 性能

`CpuIntraThreads = 0` は自動で、物理コア数を同時に開いている CPU モデル数で割った値です。正の値は N に固定します。GPU モデルは数えません。すべてのモデルに全コアを割り当てないでください。
