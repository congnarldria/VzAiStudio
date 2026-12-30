# VzAiStudio C# 二次開發入門（第 15 階段） / C# secondary-development guide (Phase 15)

[繁體中文](#繁體中文) | [English](#english)

---

## 繁體中文

本文件說明如何在外部 C# 程式呼叫 `VzAiStudio.Sdk`，完成「探測硬體 → 載入專案或模型封裝 → Infer → 讀取結果」。

**誠實聲明：本 SDK 僅支援 VzAiStudio 自有格式。** 這是 VzAiStudio 專用介面，不能載入其他商用軟體的模型封裝或推理執行庫，也不能被其他軟體當成相容套件使用。

CPU 是一等公民：沒有 NVIDIA 顯卡、也沒有 `nvcuda.dll` 的電腦，仍必須能初始化、載入 GPU 訓練出的模型，並以 CPU（FP32）完成推理與綜合判定。

本階段不提供 LabVIEW 介面。

### 0. 整條流程一次呼叫（VzAiStudio.Runtime，.NET Framework 4.7.2／.NET 10）

在 VzAiStudio 按「模型匯出 → 匯出整條流程 .vzmodel」，所有 AI 模組的權重、視圖轉換設定與綜合判定規則會打包成一個檔案。產線端引用 `VzAiStudio.Runtime.dll` 與 `Newtonsoft.Json.dll`，並把 `VzAiStudio.Native.dll` 和 LibTorch 相依檔放在 exe 旁。

### 呼叫方式

```csharp
using VzAiStudio.Runtime;

// VzInspectionResult Run(VzCameraImage image, VzRunOptions? options = null)
using (var session = VzModelSession.Open(@"D:\models\screw.vzmodel")) // Auto：沒有 GPU 或 nvcuda.dll 時自動改用 CPU FP32
{
    // Open 預設已逐段預熱；必要時可再呼叫 Warmup()，或讀 session.LastWarmup。
    var image = new VzCameraImage(width, height, channels, pixels, stride); // 1ch 灰階或 3ch RGB；stride 含 BMP 補位
    VzInspectionResult r = session.Run(image);

    Console.WriteLine($"{r.Decision} {r.DecisionMessage} {r.TotalElapsedMs:F1} ms");
    foreach (VzInstanceResult part in r.Instances)
        Console.WriteLine($"個體 {part.Index} {part.DecisionClass}: ({part.Rect.X},{part.Rect.Y},{part.Rect.Width},{part.Rect.Height}) 面積 {part.Area} 分數 {part.Score:F2}");
    foreach (VzDefectRegion d in r.Defects)
        Console.WriteLine($"個體 {d.InstanceIndex} 的缺陷 {d.ClassName}: {d.Rect} 面積 {d.Area} 分數 {d.Score:F2}");
    foreach (VzStageTiming t in r.StageTimings)
        Console.WriteLine($"{t.StageName}: {t.ElapsedMs:F1} ms");

    // 需要遮罩或可取消時：
    // session.Run(image, new VzRunOptions { ReturnMasks = true, CancellationToken = cts.Token });
}
```

- 所有矩形都是**原圖座標**的軸對齊矩形 `(X, Y, Width, Height)`，X、Y 是左上角。
- `Instances`：被下游動態裁切的上游結果（以及定位、OCR、裝配檢查的結果）。`Rect` 不含餘量，`CropRect` 是實際裁切範圍。
- `Defects`：其餘分割、檢測結果。`InstanceIndex` 指向所屬個體，沒有時為 -1。分類結果在 `Classifications`。
- 有綜合判定規則時照規則判定；`DecisionClass` 是規則輸出的類別名，名稱以 OK 開頭或為「良品」「合格」時 `IsOk = true`。沒有規則時，有任何缺陷即 NG；動態裁切找不到個體也是 NG（可設 `NgWhenNoInstance = false` 關閉）。
- **`VzDefectRegion.Score`（分割）＝該區域前景像素的平均機率**，與 `MeanProbability` 相同。`MaxProbability` 是區域內最高像素機率。版本 1 與版本 2 都依此填寫。
- **`RawNativeJson`**：版本 1 是該次原生推論原文。版本 2 是依階段名稱區分的物件，例如 `{"分割":["{...}"],"分割 2":["{...}","{...}"]}`。預設保留；可在 `runtime_config.json` 設 `"keepRawNativeJson": false`，或 `Run` 時設 `KeepRawNativeJson = false` 以省記憶體。

### 指定原生 DLL 目錄

舊的 `Open(path)` 仍從 exe 旁、`VZ_LIBTORCH_DIR` 搜尋。產線若把 DLL 放在其他目錄，請在第一次載入原生引擎之前使用：

```csharp
using (var session = VzModelSession.Open(@"D:\models\screw.vzmodel", new VzModelOpenOptions
{
    DeviceMode = VzDeviceMode.Cpu,
    CpuIntraThreads = 1,
    NativeDllDirectory = @"D:\vzai\native",          // 內含 VzAiStudio.Native.dll
    LibTorchDirectory = @"C:\third_party\libtorch-cpu" // 可給根目錄或 lib 目錄
}))
{
    var r = session.Run(image, new VzRunOptions { KeepRawNativeJson = true });
    Console.WriteLine(r.RawNativeJson);
}
```

載入前會呼叫 `SetDllDirectory` 與 `AddDllDirectory`。原生 DLL 一旦載入，之後再改目錄不會換成另一份已載入的模組。

### 分割判定方式（argmax／類別機率門檻）

| 方式 | 像素如何算前景 | 預設 |
| --- | --- | --- |
| `ArgMax` | 先取含背景在內機率最高的類別；最高者是背景，或最高值未達像素門檻，則為背景 | 工作站、格式版本 2 |
| `ClassProbabilityThreshold` | 前景類別只要自身機率 ≥ 門檻就算該類，不必贏過背景 | 格式版本 1 |

小模型若某像素前景最高 0.41、背景 0.63：argmax 判成背景，找不到個體；類別機率門檻在門檻 ≤ 0.41 時仍會出框。兩種方式的區域分數都是入選像素的平均機率。

工作站可在分割節點右鍵「分割判定方式」，或在推理參數選擇。匯出後寫入 `runtime_config.json`：

```csharp
session.UpdateRuntimeConfig(cfg =>
{
    // 版本 2
    cfg.GetStageConfig("分割").LabelDecisionMode = VzLabelDecisionMode.ClassProbabilityThreshold;
    cfg.GetStageConfig("分割").PixelThreshold = 0.40;
    // 版本 1
    cfg.LabelDecisionMode = VzLabelDecisionMode.ArgMax;
    cfg.ScoreThreshold = 0.40;
    cfg.KeepRawNativeJson = true;
});
```

### 修改參數

```csharp
session.UpdateRuntimeConfig(cfg =>
{
    cfg.GetStageConfig("分割 2").MinArea = 30;          // 用階段名稱或 Id
    cfg.GetStageConfig("視圖轉換 2").CropPadding = 16;
    cfg.GetStageConfig("視圖轉換 2").EnableRotationDeskew = true;
});
session.SaveRuntimeConfig();
```

可調欄位在 `runtime_config.json` 的 `stageConfigs`：`inputWidth/inputHeight`、`batchSize`、`pixelThreshold`、`regionThreshold`、`minArea`、`labelDecisionMode`（`ArgMax` 或 `ClassProbabilityThreshold`）、`confidenceThreshold`、`advanced`（其餘後處理）、`cropPadding`、`enableRotationDeskew`、`minComponentArea`、`largestComponentOnly`、`maxComponents`、`fixedCropWidth/fixedCropHeight`、`judgmentRules`。全域有效欄位為 `deviceMode`、`enableFp16`、`roi`、`ngWhenNoInstance`、`keepRawNativeJson`、`cpuThreadMode`（`auto`／`fixed`，預設 `auto`）、`cpuThreads`（固定模式的 N）。舊的「多模型 CPU 時 intra=1」已改為自動分配（實體核心÷CPU 模型數）。版本 1 另可用全域 `scoreThreshold`、`minDefectArea`、`labelDecisionMode`。manifest 中的結構唯讀。

### 封裝格式（版本 2）

```
screw.vzmodel (zip)
├─ manifest.json          唯讀結構
├─ runtime_config.json    可調參數
└─ weights/stage1_model.vzseg.pt、stage2_model.vzseg.pt …
```

```json
{
  "format": "vzmodel-pack", "formatVersion": 2,
  "flow": { "projectName": "螺絲檢測", "endpoints": ["judge"], "decisionMode": "Judgment" },
  "stages": [
    { "id": "seg1", "kind": "Segmentation", "name": "分割", "weightsFile": "stage1_model.vzseg.pt",
      "classes": [{ "id": 1, "name": "螺絲" }],
      "flow": { "typeId": "segment", "inputStageId": "", "role": "Instance", "architecture": "SmallDefect", "classCount": 2 } },
    { "id": "vc2", "kind": "CropView", "name": "視圖轉換 2",
      "flow": { "typeId": "view-converter", "inputStageId": "seg1", "crop": { "mode": "Components", "classIds": [] } } },
    { "id": "seg2", "kind": "Segmentation", "name": "分割 2", "weightsFile": "stage2_model.vzseg.pt",
      "flow": { "typeId": "segment", "inputStageId": "vc2", "role": "Defect" } },
    { "id": "judge", "kind": "Judgment", "name": "綜合判定", "flow": { "typeId": "integration" } }
  ]
}
```
（節錄）`crop.mode` 為 `PassThrough`、`Fixed` 或 `Components`。舊的版本 1 封裝仍可用同一個 `Open` 載入，`Run` 會轉給原本的 `Inspect`。本章之後的 `VzAiStudio.Core.Deployment.VzModelRuntime` 只讀版本 1。

### 動態裁切與限制

在視圖轉換的「動態裁切」分頁設定上游類別、外擴量、是否旋轉（預設關）、最小面積、最多個數與固定尺寸。分割後面接另一個分割、沒有靜態視圖、且前後段沒有使用互不相交的影像時自動啟用；上游角色設為「定位目標」也會啟用。

- **節點角色**：流程節點右鍵「節點角色」。「定位目標」找到的區域算個體，不算缺陷，對應 manifest 的 `role: "Instance"`。
- **個體樣本**：下游分割用「原圖＋視圖 id」訓練、推理與評估。標注仍畫在原圖上，訓練／測試劃分以原圖為單位，同一張原圖的個體不會分到兩邊。不必把裁切圖另外匯入圖庫。
- **影像範圍**：流程節點右鍵「此節點使用的影像」，可依標籤、檔名開頭、選取或目前劃分限定，下游預設跟隨上游。支援分割、檢測、分類、定位、OCR、VLM 與視圖轉換。此設定只影響工作站。
- **個體合成判定**：`judgmentRules.aggregation` 可為 `Auto`、`WholeImage`、`AnyInstanceDefect`、`PerInstanceRules`。`Auto` 在沒有條件時採任一個體有缺陷即 NG，有條件時整張圖套用。`VzInstanceResult.IsOk` 與 `DecisionClass` 是各個體的判定。
- **舊式兩段工程**：前後段各用不同影像或保有靜態視圖的工程照舊運作。要轉換時，在中間的視圖轉換按右鍵「此節點使用的影像 → 把舊式兩段工程轉為動態裁切」。影像、標注與權重不刪，下游舊劃分會備份；舊裁切圖上的標注不會自動搬回原圖。

工作站與 SDK 共用 `VzCropPlanner` 與同一份後處理、判定原始碼，後處理都在各個體的裁切圖內計算。多層巢狀裁切的座標與結果兩邊仍可能不同。

不支援匯出：EL、VLM、幾何匹配、傳統視覺工具、定位對齊、C# 腳本判定。

完整範例：`samples/VzAiStudio.FlowSample`。量測速度：`VzAiStudio.FlowSample.exe model.vzmodel img.bmp cuda 100`，或 `VzAiStudio.RuntimeBench.exe --flow`。

### 1. 引用 SDK

建議直接參考獨立類別庫 `src/VzAiStudio.Sdk/VzAiStudio.Sdk.csproj`（`net10.0`，只依賴 `VzAiStudio.Core`，不依賴 WPF）。產線控制台、Windows 服務或測試專案都可以引用。

```xml
<ItemGroup>
  <ProjectReference Include="..\..\src\VzAiStudio.Sdk\VzAiStudio.Sdk.csproj" />
</ItemGroup>
```

若改為發布 DLL，請把下列檔案放到呼叫端 `exe` 同級目錄：

- `VzAiStudio.Sdk.dll`
- `VzAiStudio.Core.dll`
- `VzAiStudio.Native.dll`（唯一原生 DLL，不要再新增其他原生 DLL）
- 若要跑深度學習節點：CPU-only 或 CUDA 版 LibTorch 的執行期 DLL

傳統工具（斑點、測量、讀碼、標定、區域計算、前處理、幾何匹配）與 EL 工具不需要 LibTorch，也沒有顯卡也能跑。

### 2. 部署到 exe 同級目錄

1. 將 `VzAiStudio.Native.dll` 放到呼叫端執行檔目錄。
2. 無顯卡電腦請部署 **CPU-only LibTorch**。有 RTX 顯卡且要走 CUDA 時，才部署 CUDA 版 LibTorch。
3. 可用 `VzInferenceOptions.NativeDllDirectory` 指定原生 DLL 目錄；未指定時搜尋執行目錄。
4. 不要啟用 CUDA 語言、不要新增 `.cu`、不要再產出第二顆原生 DLL。
5. Windows 繁體中文路徑必須能正常讀寫專案、模型封裝與影像。

裝置規則：

| 設定 | 行為 |
| --- | --- |
| `DeviceMode = Auto` | 有可用 CUDA 就用 GPU；否則自動改用 CPU，並回傳「未偵測到可用 CUDA 顯卡，自動改用 CPU 執行」 |
| `DeviceMode = Cuda` | 沒有可用顯卡時誠實失敗，絕不假裝成功 |
| `DeviceMode = Cpu` | 強制 float32，`UsedFp16` 必為 `false` |
| `MaxGpuCount = 0` | 無論 Auto／CUDA／CPU，一律強制走 CPU |
| `CpuThreadMode = auto`（預設）且 `CpuThreads = 0` | 自動：`max(1, 實體核心 ÷ 目前開著的 CPU 模型數)`。GPU 模型不計入。這取代舊的「多模型 CPU 時 intra=1」。 |
| `CpuThreadMode = fixed` 且 `CpuThreads = N` | 每個 CPU 推論固定使用 N 條 intra-op 執行緒 |
| 機器已設 `OMP_NUM_THREADS`／`MKL_NUM_THREADS` | 依機器設定，不自動分配 |

### 3. 灰階 1 通道與彩色 3 通道

- 產線相機若輸出灰階，請用 `FromRawPixels(data, width, height, 1, stride)`。
- 彩色請用 3 通道。SDK 內部以 RGB 交錯排列；若相機 SDK 給的是 BGR，請先對調再傳入。
- `stride = 0` 表示緊密排列（`width × channels`）。若每列有對齊填充，請傳入真實 stride。
- 通道數、寬高、stride、緩衝區長度不符時，會丟出清楚的繁體中文錯誤，不會讓原生層當機。

### 4. 最小呼叫流程

```csharp
using VzAiStudio.Sdk;

var options = new VzInferenceOptions
{
    DeviceMode = VzDeviceMode.Auto,
    MaxGpuCount = 1,
    CpuThreadMode = "auto",
    CpuThreads = 0,
    StrictVerifyWeights = true
};

using var runner = new VzInferenceRunner(options);
var hardware = runner.ProbeHardware();
Console.WriteLine(hardware.Message);

runner.LoadProject(@"D:\產線專案\外觀檢查");
// 或：runner.LoadModelPackage(@"D:\模型封裝\分割模組");

var image = VzImageInput.FromFile(@"D:\產線影像\中文路徑\樣品.bmp");
var result = runner.Infer(image);
Console.WriteLine(result.Judgment.Verdict);
Console.WriteLine(result.ToJson(indented: true));
```

`LoadProject` 會讀取專案資料夾內的樹狀流程、各節點參數、模型權重與綜合判定規則。可再傳 `versionId` 載入指定版本快照。

`LoadModelPackage` 會讀取第 14 階段匯出的 `manifest.json`，驗證格式版本，並確認清單含有 VzAiStudio 專用格式的誠實標示。

### 5. FromFile、FromRawPixels、FromEncodedBytes

```csharp
// 檔案路徑，支援繁體中文
var fromFile = VzImageInput.FromFile(@"D:\影像\測試圖.bmp");

// 相機原始緩衝區：灰階
byte[] gray = camera.GetGrayBuffer();
var fromGray = VzImageInput.FromRawPixels(gray, width, height, channels: 1, stride: grayStride);

// 相機原始緩衝區：RGB
byte[] rgb = camera.GetRgbBuffer();
var fromRgb = VzImageInput.FromRawPixels(rgb, width, height, channels: 3, stride: rgbStride);

// 已編碼 BMP／PNG／JPEG 位元組
var fromBytes = VzImageInput.FromEncodedBytes(encoded, hintName: "camera.jpg");
```

目前檔案解碼支援 BMP（8／24／32 位元）、8 位元 PNG，以及 baseline JPEG。漸進式 JPEG 會誠實拒絕。

### 6. 非同步、批次與 JSON

```csharp
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
var one = await runner.InferAsync(fromFile, cts.Token);

var batch = runner.InferBatch(new[] { fromFile, fromRgb }, cts.Token);
foreach (var item in batch)
{
    File.AppendAllText("mes-log.jsonl", item.ToJson(indented: false) + Environment.NewLine);
}
```

`VzInferenceResult` 主要欄位：

- `Ok`、`ErrorMessage`
- `RequestedDevice`、`ResolvedDevice`、`DeviceMessage`、`UsedFp16`
- `TotalElapsedMs`、`ImageWidth`、`ImageHeight`、`Channels`
- `Nodes`：每個節點的 `Status`（`Completed`／`Skipped`／`Failed`）、區域、框、文字、分類與節點判定
- `Judgment`：最終 `Verdict`（`OK`／`NG`／`Unknown`）、`IsOk`、`Reason`、`RuleName`、`TriggeredNodeIds`

無權重、無 LibTorch、或 VLM 外部端點未設定時，該節點會標成 `Skipped` 並寫明原因，**不會偽造分數或假框**。

### 7. 無顯卡純 CPU 部署步驟

1. 在目標電腦安裝 .NET 10 Runtime。
2. 複製呼叫端 exe、`VzAiStudio.Sdk.dll`、`VzAiStudio.Core.dll`、`VzAiStudio.Native.dll`。
3. 若流程含深度學習節點，再複製 CPU-only LibTorch。
4. 建立 runner 時使用：

```csharp
var options = new VzInferenceOptions
{
    DeviceMode = VzDeviceMode.Cpu,
    MaxGpuCount = 0
};
```

5. 先跑範例確認：

```bash
dotnet run --project samples/VzAiStudio.SdkSample -- --probe
dotnet run --project samples/VzAiStudio.SdkSample -- --synthetic --device cpu --max-gpu 0 --json
```

6. 結果中 `ResolvedDevice` 應為 `CPU`，`UsedFp16` 應為 `false`。

### 8. 範例程式參數

`samples/VzAiStudio.SdkSample`：

- `--probe`：探測硬體與 CPU／CUDA 狀態
- `--project <資料夾>` 或 `--package <模型包資料夾>`
- `--image <圖檔路徑>` 或 `--synthetic`
- `--device auto|cuda|cpu`
- `--max-gpu 0|1`
- `--json`：輸出結構化 JSON。此時標準輸出（stdout）只會有一份合法 JSON，原本的中文狀態說明（例如「已建立合成示範專案」）會改寫到標準錯誤（stderr），方便其他程式直接解析；沒有 `--json` 時，人類可讀輸出仍維持在標準輸出。
- `--raw`：改走 `FromRawPixels`

範例會同時示範 `FromFile` 與 `FromRawPixels`，並在無顯卡時印出自動改用 CPU 的說明。

### 9. 主程式測試視窗

VzAiStudio 主程式「工具 → C# 二次開發推理介面」或「幫助 → C# 二次開發推理介面」可開啟測試視窗：選擇目前專案或模型封裝、測試影像、裝置與最大 GPU 數，執行後顯示 JSON、節點摘要、綜合判定、實際裝置與耗時，並可產生／複製 C# 呼叫範例碼。

### 10. 常見錯誤排除

| 現象 | 可能原因 | 處理 |
| --- | --- | --- |
| 「找不到專案資料夾」 | 路徑錯誤或中文路徑權限不足 | 確認資料夾存在，並含 `project.vzproj.json` |
| 「不是有效的 VzAiStudio 專案」 | 指到錯誤目錄 | 選專案根目錄，不要選 `models` 子資料夾 |
| 「偵測到外部模型封裝」／「不相容」 | 誤用其他商用軟體的模型 | 改用 VzAiStudio 專案或第 14 階段匯出封裝 |
| 「模型封裝缺少 manifest.json」 | 封裝不完整 | 重新用主程式「模型匯出」 |
| 「無法啟用 CUDA：未偵測到可用 CUDA 顯卡。」 | `DeviceMode = Cuda` 但無顯卡 | 改 `Auto` 或 `Cpu`，或把 `MaxGpuCount` 設 0 |
| 「未偵測到可用 CUDA 顯卡，自動改用 CPU 執行」 | Auto 且無 CUDA | 這是正常 fallback，不是錯誤 |
| 節點 `Skipped` 且寫「尚未訓練」 | 該模組沒有權重 | 先在主程式訓練，或接受該節點略過 |
| 節點 `Skipped` 且寫 LibTorch | 未部署 LibTorch | 傳統／EL 工具仍可跑；深度學習節點需 LibTorch |
| 「推理執行器已釋放」 | `Dispose` 後又呼叫 `Infer` | 重新建立 `VzInferenceRunner` |
| 「寬高必須大於 0」／「長度不足」／「stride」 | 相機緩衝區參數錯誤 | 核對寬、高、通道、stride |
| 「無法辨識影像格式」 | 不是 BMP／PNG／baseline JPEG | 先轉成支援格式，或改傳原始像素 |

### 11. 生命週期

`VzInferenceRunner` 實作 `IDisposable`。請用 `using`。`Dispose` 可重複呼叫。釋放後再 `Infer` 會得到 `Ok = false` 與「已釋放」說明。

### 12. 不相容範圍

- 不讀取、不寫入、不轉換其他商用軟體的模型封裝
- 不載入其他商用軟體的推理執行庫
- 不宣稱與其他商用 SDK 或外部視覺 API 相容
- 不提供 LabVIEW 介面

---

## English

This document explains how an external C# program calls `VzAiStudio.Sdk` to complete the flow “probe hardware → load a project or model package → Infer → read the result”.

**Honesty statement: this SDK supports only VzAiStudio’s own format.** It is a VzAiStudio-specific interface. It cannot load model packages or inference runtimes from other commercial software, and other software cannot treat it as a compatible package.

The CPU is a first-class device. A computer with no NVIDIA GPU and no `nvcuda.dll` must still be able to initialize, load a model trained on a GPU, and complete inference and integrated judgment on the CPU (FP32).

This phase does not provide a LabVIEW interface.

### 0. Call the whole flow at once (`VzAiStudio.Runtime`, .NET Framework 4.7.2 / .NET 10)

In VzAiStudio, choose **Model export → export the whole flow as `.vzmodel`**. Weights for every AI module, view-converter settings, and integrated-judgment rules are packed into one file. The production side references `VzAiStudio.Runtime.dll` and `Newtonsoft.Json.dll`, and places `VzAiStudio.Native.dll` plus LibTorch dependencies next to the exe.

```csharp
using VzAiStudio.Runtime;

using (var session = VzModelSession.Open(@"D:\models\screw.vzmodel")) // Auto: falls back to CPU FP32 when there is no GPU or nvcuda.dll
{
    var image = new VzCameraImage(width, height, channels, pixels, stride); // 1-channel gray or 3-channel RGB; stride includes BMP padding
    VzInspectionResult r = session.Run(image);
    Console.WriteLine($"{r.Decision} {r.DecisionMessage} {r.TotalElapsedMs:F1} ms");
}
```

- All rectangles are axis-aligned `(X, Y, Width, Height)` in **original-image coordinates**.
- `Instances` are upstream results consumed by downstream dynamic crop (plus location, OCR, and assembly results). `Defects` are the remaining segmentation and detection results.
- `VzDefectRegion.Score` for segmentation is the mean foreground probability of that region.
- After the native DLL is loaded, changing `NativeDllDirectory` does not swap in another already-loaded module.
- Export is not supported for EL, VLM, geometric matching, traditional vision tools, location alignment, or C# script judgment.

Full sample: `samples/VzAiStudio.FlowSample`. Timing: `VzAiStudio.FlowSample.exe model.vzmodel img.bmp cuda 100`, or `VzAiStudio.RuntimeBench.exe --flow`.

### 1. Reference the SDK

Prefer a direct reference to the standalone class library `src/VzAiStudio.Sdk/VzAiStudio.Sdk.csproj` (`net10.0`; it depends only on `VzAiStudio.Core`, not WPF). Production consoles, Windows services, and test projects can all reference it.

```xml
<ItemGroup>
  <ProjectReference Include="..\..\src\VzAiStudio.Sdk\VzAiStudio.Sdk.csproj" />
</ItemGroup>
```

If you publish DLLs instead, place the following files next to the caller’s `exe`:

- `VzAiStudio.Sdk.dll`
- `VzAiStudio.Core.dll`
- `VzAiStudio.Native.dll` (the only native DLL; do not add another native DLL)
- For deep-learning nodes: runtime DLLs from CPU-only or CUDA LibTorch

Traditional tools (blob analysis, measurement, code reading, calibration, region calculation, preprocessing, geometric matching) and EL tools do not need LibTorch and can run without a GPU.

### 2. Deploy next to the exe

1. Copy `VzAiStudio.Native.dll` into the caller’s executable directory.
2. On a machine without a GPU, deploy **CPU-only LibTorch**. Deploy CUDA LibTorch only when an RTX GPU is present and CUDA is required.
3. `VzInferenceOptions.NativeDllDirectory` can point to the native DLL directory. If it is unset, the process directory is searched.
4. Do not enable the CUDA language, add `.cu` files, or produce a second native DLL.
5. Windows Traditional Chinese paths must be able to read and write projects, model packages, and images.

Device rules:

| Setting | Behavior |
| --- | --- |
| `DeviceMode = Auto` | Use the GPU when CUDA is available; otherwise fall back to CPU and return “未偵測到可用 CUDA 顯卡，自動改用 CPU 執行” |
| `DeviceMode = Cuda` | Fail honestly when no usable GPU is present; never pretend to succeed |
| `DeviceMode = Cpu` | Force float32; `UsedFp16` must be `false` |
| `MaxGpuCount = 0` | Force CPU regardless of Auto / CUDA / CPU |
| `CpuThreads = 0` | Use the logical core count automatically |

### 3. Grayscale 1-channel and color 3-channel images

- If a production camera outputs grayscale, use `FromRawPixels(data, width, height, 1, stride)`.
- Use 3 channels for color. The SDK stores pixels as interleaved RGB. If the camera SDK provides BGR, swap the channels before passing the buffer.
- `stride = 0` means tightly packed rows (`width × channels`). If each row has alignment padding, pass the real stride.
- When channel count, width, height, stride, or buffer length do not match, the SDK throws a clear Traditional Chinese error and does not crash the native layer.

### 4. Minimal call flow

```csharp
using VzAiStudio.Sdk;

var options = new VzInferenceOptions
{
    DeviceMode = VzDeviceMode.Auto,
    MaxGpuCount = 1,
    CpuThreads = 0,
    StrictVerifyWeights = true
};

using var runner = new VzInferenceRunner(options);
var hardware = runner.ProbeHardware();
Console.WriteLine(hardware.Message);

runner.LoadProject(@"D:\產線專案\外觀檢查");
// or: runner.LoadModelPackage(@"D:\模型封裝\分割模組");

var image = VzImageInput.FromFile(@"D:\產線影像\中文路徑\樣品.bmp");
var result = runner.Infer(image);
Console.WriteLine(result.Judgment.Verdict);
Console.WriteLine(result.ToJson(indented: true));
```

`LoadProject` reads the tree flow, node parameters, model weights, and integrated-judgment rules in the project folder. You can also pass `versionId` to load a specific version snapshot.

`LoadModelPackage` reads the `manifest.json` exported in Phase 14, validates the format version, and confirms that the manifest contains the VzAiStudio-specific honesty statement.

### 5. FromFile, FromRawPixels, and FromEncodedBytes

```csharp
// File path, including Traditional Chinese
var fromFile = VzImageInput.FromFile(@"D:\影像\測試圖.bmp");

// Camera raw buffer: grayscale
byte[] gray = camera.GetGrayBuffer();
var fromGray = VzImageInput.FromRawPixels(gray, width, height, channels: 1, stride: grayStride);

// Camera raw buffer: RGB
byte[] rgb = camera.GetRgbBuffer();
var fromRgb = VzImageInput.FromRawPixels(rgb, width, height, channels: 3, stride: rgbStride);

// Encoded BMP / PNG / JPEG bytes
var fromBytes = VzImageInput.FromEncodedBytes(encoded, hintName: "camera.jpg");
```

File decoding currently supports BMP (8 / 24 / 32 bit), 8-bit PNG, and baseline JPEG. Progressive JPEG is rejected honestly.

### 6. Async, batch, and JSON

```csharp
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
var one = await runner.InferAsync(fromFile, cts.Token);

var batch = runner.InferBatch(new[] { fromFile, fromRgb }, cts.Token);
foreach (var item in batch)
{
    File.AppendAllText("mes-log.jsonl", item.ToJson(indented: false) + Environment.NewLine);
}
```

Main fields of `VzInferenceResult`:

- `Ok`, `ErrorMessage`
- `RequestedDevice`, `ResolvedDevice`, `DeviceMessage`, `UsedFp16`
- `TotalElapsedMs`, `ImageWidth`, `ImageHeight`, `Channels`
- `Nodes`: each node’s `Status` (`Completed` / `Skipped` / `Failed`), regions, boxes, text, classification, and node judgment
- `Judgment`: final `Verdict` (`OK` / `NG` / `Unknown`), `IsOk`, `Reason`, `RuleName`, `TriggeredNodeIds`

When weights are missing, LibTorch is missing, or a VLM endpoint is not configured, that node is marked `Skipped` with a reason. The SDK **does not invent scores or fake boxes**.

### 7. CPU-only deployment without a GPU

1. Install the .NET 10 Runtime on the target computer.
2. Copy the caller exe, `VzAiStudio.Sdk.dll`, `VzAiStudio.Core.dll`, and `VzAiStudio.Native.dll`.
3. If the flow contains deep-learning nodes, also copy CPU-only LibTorch.
4. Create the runner with:

```csharp
var options = new VzInferenceOptions
{
    DeviceMode = VzDeviceMode.Cpu,
    MaxGpuCount = 0
};
```

5. Confirm with the sample:

```bash
dotnet run --project samples/VzAiStudio.SdkSample -- --probe
dotnet run --project samples/VzAiStudio.SdkSample -- --synthetic --device cpu --max-gpu 0 --json
```

6. In the result, `ResolvedDevice` should be `CPU` and `UsedFp16` should be `false`.

### 8. Sample program arguments

`samples/VzAiStudio.SdkSample`:

- `--probe`: probe hardware and CPU / CUDA status
- `--project <folder>` or `--package <model-package folder>`
- `--image <image path>` or `--synthetic`
- `--device auto|cuda|cpu`
- `--max-gpu 0|1`
- `--json`: emit structured JSON. Standard output then contains only one valid JSON document. The original Chinese status text (for example “已建立合成示範專案”) is written to standard error so other programs can parse stdout directly. Without `--json`, human-readable output stays on standard output.
- `--raw`: use `FromRawPixels`

The sample demonstrates both `FromFile` and `FromRawPixels`, and prints the automatic CPU fallback when no GPU is present.

### 9. Main-application test window

In the VzAiStudio main program, **Tools → C# secondary-development inference API** or **Help → C# secondary-development inference API** opens a test window. Choose the current project or a model package, a test image, the device, and the maximum GPU count. After a run, the window shows JSON, a node summary, integrated judgment, the actual device, and elapsed time, and it can generate or copy sample C# call code.

### 10. Common errors

| Symptom | Likely cause | What to do |
| --- | --- | --- |
| 「找不到專案資料夾」 | Wrong path, or insufficient permission on a Chinese path | Confirm the folder exists and contains `project.vzproj.json` |
| 「不是有效的 VzAiStudio 專案」 | The selected directory is wrong | Select the project root, not the `models` subfolder |
| External model package detected / incompatible | A model from other commercial software was used | Use a VzAiStudio project or a Phase 14 export package |
| 「模型封裝缺少 manifest.json」 | The package is incomplete | Export the model again from the main program |
| 「無法啟用 CUDA：未偵測到可用 CUDA 顯卡。」 | `DeviceMode = Cuda` but no GPU is available | Switch to `Auto` or `Cpu`, or set `MaxGpuCount` to 0 |
| 「未偵測到可用 CUDA 顯卡，自動改用 CPU 執行」 | Auto with no CUDA | This is the normal fallback, not an error |
| Node `Skipped` with 「尚未訓練」 | That module has no weights | Train it in the main program, or accept that the node is skipped |
| Node `Skipped` mentioning LibTorch | LibTorch is not deployed | Traditional / EL tools can still run; deep-learning nodes need LibTorch |
| 「推理執行器已釋放」 | `Infer` was called after `Dispose` | Create a new `VzInferenceRunner` |
| 「寬高必須大於 0」 / 「長度不足」 / 「stride」 | Camera buffer parameters are wrong | Check width, height, channels, and stride |
| 「無法辨識影像格式」 | The file is not BMP / PNG / baseline JPEG | Convert to a supported format, or pass raw pixels |

### 11. Lifetime

`VzInferenceRunner` implements `IDisposable`. Use `using`. `Dispose` can be called more than once. Calling `Infer` after release returns `Ok = false` and a “已釋放” message.

### 12. Out of scope

- Does not read, write, or convert model packages from other commercial software
- Does not load inference runtimes from other commercial software
- Does not claim compatibility with other commercial SDKs or external vision APIs
- Does not provide a LabVIEW interface
