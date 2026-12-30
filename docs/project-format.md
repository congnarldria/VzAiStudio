# VzAiStudio 工作區與專案資料夾格式 / Workspace and project folder format

[繁體中文](#繁體中文) | [English](#english)

---

## 繁體中文

本格式為 VzAiStudio 自有、人類可讀的資料夾結構。這是 VzAiStudio 專用格式，不能被其他軟體載入。

所有 JSON 以 UTF-8（無 BOM）儲存，寫入時先寫同目錄暫存檔再覆蓋替換。

## 工作區

```
MyWorkspace/
  workspace.vzws.json          工作區描述檔
  workspace-settings.json      已開啟專案與目前作用中專案
  ProjectA/                    專案資料夾（名稱通常等於專案顯示名稱）
  ProjectB/
```

### `workspace.vzws.json`

| 欄位 | 說明 |
|---|---|
| `format` | 固定 `vzws` |
| `formatVersion` | 目前為 `1` |
| `id` | 工作區識別碼 |
| `name` | 顯示名稱 |
| `createdUtc` / `modifiedUtc` | UTC 時間 |
| `projects[]` | 專案參照：`id`、`relativePath`、`displayName` |

`relativePath` 必須是工作區根目錄內的相對路徑，不可含 `..`。

### `workspace-settings.json`

| 欄位 | 說明 |
|---|---|
| `lastActiveProjectId` | 上次作用中專案 |
| `openedProjectIds` | 目前工作階段已開啟的專案識別碼 |

最近開啟清單不放在工作區內，而放在使用者設定目錄：

- Windows：`%LOCALAPPDATA%\VzAiStudio\recent-projects.json`
- 其他系統：對應的 LocalApplicationData

上限 12 筆。資料夾已不存在的項目會自動移除。

## 專案

```
ProjectA/
  project.vzproj.json
  thumbnail.png
  pending-rollback.json        僅在已要求回退、尚未重開時存在
  tags.json                    Tag 定義（圖像 Tag／視圖 Tag）
  flow.vzflow.json             流程圖（第 4 階段）
  images/
    catalog.json               影像清單（只存位址：本機／UNC／https／掛載磁碟；不複製正本）
    （舊專案仍可能留有影像複本，開啟時可繼續讀取）
  labels/
    {nodeId}/                  分割標注（第 6 階段）
      palette.vzseg.json       標籤調色盤、繪製顏色、各圖狀態
      masks/{imageId}/{viewId}.defect.vzrle
      masks/{imageId}/{viewId}.focus.vzrle
      masks/{imageId}/{viewId}.ignore.vzrle
    {nodeId}/                  檢測標注（第 8 階段）
      palette.vzdet.json       標籤調色盤、繪製顏色、標準框尺寸、各圖狀態
      boxes/{imageId}/{viewId}.vzbox.json
      masks/{imageId}/{viewId}.ignore.vzrle
    {nodeId}/                  分類標注（第 8 階段）
      palette.vzcls.json       類別調色盤與各圖類別
      masks/{imageId}/{viewId}.ignore.vzrle
    {nodeId}/                  定位標注（第 9 階段）
      palette.vzloc.json       關鍵點調色盤、節點模板、各圖狀態
      points/{imageId}/{viewId}.vzpts.json
      masks/{imageId}/{viewId}.ignore.vzrle
    {nodeId}/                  幾何匹配（第 9 階段）
      geom.vzgeo.json          每類一張模板、角度／縮放搜尋、分數與 NMS
    {nodeId}/                  裝配檢查（第 9 階段）
      palette.vzasm.json       關鍵點與布局模板
    {nodeId}/                  EL 裝配檢查（第 9 階段）
      elasm.vzelasm.json       少樣本框、視圖數量規則、閾值 0=自動推薦
    {nodeId}/                  字元識別（第 9 階段）
      palette.vzocr.json       字元類別啟用、極性、字串／節點模板
      chars/{imageId}/{viewId}.vzocr.json
    {nodeId}/                  EL 字元識別（第 9 階段）
      elocr.vzelocr.json       少樣本字元框、極性、閾值 0=自動推薦
    {nodeId}/                  非監督分割（第 10 階段）
      palette.vzuseg.json      各圖 OK／NG 狀態；測試集可另存缺陷遮罩
      masks/{imageId}/{viewId}.defect.vzrle
    {nodeId}/                  非監督分類（第 10 階段）
      palette.vzucls.json      各圖 OK／NG 狀態
    {nodeId}/                  EL 非監督分割（第 10 階段）
      eluseg.vzeluseg.json     代表樣本數量、精細度、配準誤差、像素／區域閾值
    {nodeId}/                  EL 分類（第 10 階段）
      elcls.vzelcls.json       少樣本類別、旋轉增廣、閾值 0=自動推薦
    {nodeId}/                  EL 非監督分類（第 10 階段）
      elucls.vzelucls.json     少量 OK 圖與 NG 閾值
    {nodeId}/                  EL 異常分類（第 10 階段）
      elanom.vzelanom.json     分塊空間網格、閾值與正常得分
    {nodeId}/                  視覺語言模型候選框（第 13 階段）
      palette.vzvlm.json       類別調色盤、文字提示詞、各圖狀態
      boxes/{imageId}/{viewId}.vzvlmbox.json
      masks/{imageId}/{viewId}.ignore.vzrle
  views/
    {nodeId}.vzview.json       視圖轉換器設定（第 5 階段）
  judgments/
    {nodeId}.vzjudge.json      綜合判定條件、模式與 C# 腳本（第 11 階段）
    function-library.vzjfn.json 判定標準函數庫專案快照
  tools/
    {nodeId}.vztool.json       傳統視覺工具設定（第 12 階段）
    {nodeId}/results/{imageId}.vzres.json  單張影像執行結果
  models/
    {nodeId}/                  分割模型（第 7 階段）
      model.pt                 LibTorch 權重（本程式自有格式）
      model-meta.json          架構、通道、輸入尺寸、版本與指紋
      split.json               訓練／測試劃分與推薦集
      thresholds.json          像素／區域／特徵閾值與推理參數
      curves.json              每輪 Loss／像素召回／像素精確率
      eval-report.json         綜合指標、類別概覽、耗時、「更多」表
      predictions/
        {imageId}.vzprd        機率圖緊湊快取，改閾值可重算不必重跑 GPU
    {nodeId}/                  檢測模型（第 8 階段）
      model.vzdet.pt           CPU 張量權重
      optim.vzdet.pt           優化器狀態，供中斷續訓
      resume-meta.json         已完成 epoch、目標輪次、曲線、種子、裝置
      split.json / thresholds.json / curves.json / model-meta.json
      predictions/{imageId}.vzdetprd.json   低分候選框快取，改閾值可重算
    {nodeId}/                  分類模型（第 8 階段）
      model.vzcls.pt
      optim.vzcls.pt
      resume-meta.json
      predictions/{imageId}.vzclsprd.json   類別分數與 CAM 熱力圖
    {nodeId}/                  定位／裝配檢查模型（第 9 階段）
      model.vzloc.pt
      optim.vzloc.pt
      resume-meta.json
    {nodeId}/                  OCR 模型（第 9 階段）
      model.vzocr.pt
      optim.vzocr.pt
      resume-meta.json
    {nodeId}/                  EL 裝配／EL OCR 輕量模型（第 9 階段）
      el-assembly-model.json 或 el-ocr-model.json
    {nodeId}/                  非監督分割模型（第 10 階段）
      model.vzuseg.pt          CPU 張量權重
      optim.vzuseg.pt          優化器狀態，供中斷續訓
      resume-meta.json
      thresholds.json          像素／區域／特徵閾值；改閾值只重算不重跑 GPU
      curves.json              重建誤差曲線
      predictions/{imageId}.vzusegprd.json   異常得分圖快取
    {nodeId}/                  非監督分類模型（第 10 階段）
      model.vzucls.pt
      optim.vzucls.pt
      resume-meta.json
      latent-center.json       潛在特徵中心
      predictions/{imageId}.vzuclsprd.json
    {nodeId}/                  EL 非監督分割／EL 分類／EL 非監督分類／EL 異常分類（第 10 階段）
      el-unsuper-seg-model.json 或 el-classify-model.json 或 el-unsuper-cls-model.json 或 el-anomaly-cls-model.json
  versions/
    blobs/{hash前2碼}/{sha256} 內容定址的影像快照，避免重複佔空間
    {versionId}/
      version.vzver.json
      tags.json                該版本的 Tag 定義快照
      flow.vzflow.json         該版本的流程圖快照
      views/                   該版本的視圖轉換器快照
      labels/                  該版本的標注快照
      judgments/               該版本的綜合判定與函數庫快照
  cache/                       可重建快取
  temp/                        可重建暫存
```

### `project.vzproj.json`

| 欄位 | 說明 |
|---|---|
| `format` | 固定 `vzproj` |
| `id` / `name` / `folderName` | 識別碼、顯示名稱、資料夾名稱 |
| `notes` | 備註 |
| `createdUtc` / `modifiedUtc` | UTC 時間 |
| `thumbnailRelativePath` | 通常為 `thumbnail.png` |
| `thumbnailSourceImageId` | 產生縮圖所用的影像識別碼 |
| `currentVersionId` | 最近儲存或已套用的版本 |

### `tags.json`

| 欄位 | 說明 |
|---|---|
| `format` | 固定 `vztag` |
| `formatVersion` | 目前為 `1` |
| `tags[]` | Tag 定義：`id`、`kind`（`Image` 或 `View`）、`name`、`color`（`#RRGGBB`）、`hotkeySlot`（僅圖像 Tag，1～9 對應 Ctrl+1～Ctrl+9） |

名稱會去除前後空白，同類型內不區分大小寫且不可重複。顏色在同類型內不可重複。刪除 Tag 時會同步移除所有影像上的該 TagId 引用。

第 2 階段專案若沒有 `tags.json`，開啟時會建立空定義檔，不影響既有影像。

視圖 Tag 定義保存在 `tags.json`。個別視圖的 TagId 清單寫在對應的 `views/{nodeId}.vzview.json`。刪除視圖 Tag 定義時，會同步清除所有視圖上的該 TagId 引用。

### `flow.vzflow.json`

第 4 階段新增。格式識別 `vzflow`，`formatVersion` 目前為 `1`。寫入同樣走原子替換。

| 欄位 | 說明 |
|---|---|
| `format` | 固定 `vzflow` |
| `formatVersion` | 目前為 `1` |
| `nodes[]` | `id`、`typeId`、`displayName`、`notes`、`enabled`、`x`、`y` |
| `edges[]` | `id`、`fromNodeId`、`toNodeId` |

規則摘要：

- 每個流程固定有且只有一個 `input` 節點，不可刪除、不可停用、不可有入邊。
- 全部 23 個演算法與工具節點都強制前置 `view-converter`，不能跳過。影像預處理、區域計算也屬於此類。
- `integration`（綜合判定）不強制前置視圖轉換器，但輸入節點固定連入且不可取消。
- 區域計算可在已有前置視圖轉換器後匯總其他上游分支。
- 第 2、3 階段舊專案若沒有 `flow.vzflow.json`，開啟時自動建立只含單一輸入節點的預設空流程，不報錯、不遺失既有影像與 Tag。

`typeId` 必須來自統一註冊表。筆劃預覽標註、綜合判定規則草稿只登記為附屬能力，不會寫成流程節點。

### `views/{nodeId}.vzview.json`

第 5 階段新增。每個 `view-converter` 節點對應一份檔案。`nodeId` 必須是安全檔名片段，不可含路徑穿越。寫入走原子替換。格式識別 `vzview`，`formatVersion` 目前為 `1`。

| 欄位 | 說明 |
|---|---|
| `format` | 固定 `vzview` |
| `formatVersion` | 目前為 `1` |
| `nodeId` | 對應流程節點識別碼 |
| `transformGroups` | `TransformGroupId ->` 寬、高、橫向偏移、縱向偏移、角度、腐蝕膨脹、單位 |
| `images` | 各影像的視圖清單、手動／自動遮罩、反選旗標 |
| `filter` | 是否保留 OK、是否保留全部 NG、指定 NG 類別清單 |
| `autoSplit` | 分割自動切分預設組態：啟用、切塊寬高、重疊、邊界模式、略過全遮罩 |
| `lastApplied` | 上次套用時的視圖快照，供分類／非監督分類大幅改動偵測 |
| `applied` | 是否已套用過 |

各視圖欄位：`viewId`、`transformGroupId`、中心 `cx`／`cy`、`width`、`height`、`angleDeg`、`erodeDilate`、來源 `Default / Manual / Split / AutoTile / Merged`、`viewTagIds`。

- `dynamicCrop`：依上游結果動態裁切。欄位 `enabled`（省略＝自動）、`padding`、`enableRotation`、`minComponentArea`、`maxComponents`、`fixedWidth`、`fixedHeight`、`classId`。產生的視圖來源為 `DynamicCrop`。

舊專案若沒有 `views/` 目錄，開啟時不報錯；第一次載入該視圖轉換器時，會為每張影像自動產生覆蓋整張圖的預設視圖。

刪除流程中的視圖轉換器節點時，對應檔會移到 `temp/deleted-views/`。若復原刪除，檔案會還原。

### `labels/{nodeId}/`

第 6 階段新增。每個分割節點對應一個子目錄。`nodeId`、`imageId`、`viewId` 都必須是安全檔名片段，不可含路徑穿越。寫入走原子替換。

`palette.vzseg.json` 格式識別 `vzseg`，`formatVersion` 目前為 `1`。

| 欄位 | 說明 |
|---|---|
| `format` | 固定 `vzseg` |
| `formatVersion` | 目前為 `1` |
| `nodeId` | 對應流程節點識別碼 |
| `palette` | 類別清單（`id` 1～254、`name`、唯一 `color`、`visible`）、`drawingColor`、`useDefaultLabel`、`defaultLabelId`、`selectedLabelId` |
| `images` | 各影像狀態：`status`（`Unlabeled`／`Ok`／`Ng`）、是否有重點學習／不學習，以及各視圖遮罩尺寸 |

像素遮罩不寫進 JSON。缺陷遮罩以 `ushort` 類別 ID 保存（`0`＝背景），重點學習與不學習為獨立二值遮罩。檔案使用 `VZMSK` 魔術數字的 RLE／Deflate 二進位，避免 4K 遮罩變成龐大整數陣列。`viewId` 為 `full` 表示整張圖；其餘對應前置視圖轉換器的視圖識別碼。

舊專案若沒有 `labels/` 目錄或沒有該節點子目錄，開啟時不報錯；第一次開啟分割標注工作區時會建立預設調色盤。

刪除流程中的分割節點時，對應目錄會移到 `temp/deleted-labels/`。若復原刪除，目錄會還原。

第 8 階段起，檢測節點使用 `palette.vzdet.json` 與 `boxes/{imageId}/{viewId}.vzbox.json`；分類節點使用 `palette.vzcls.json`。兩者都可保存不學習遮罩。舊專案沒有這些檔時，開啟不報錯；第一次開啟對應工作區才建立預設調色盤。刪除檢測或分類節點時，標注目錄同樣移到 `temp/deleted-labels/`。

### `models/{nodeId}/`

第 7 階段新增。每個分割節點對應一個子目錄。`nodeId` 與 `imageId` 必須是安全檔名片段，不可含路徑穿越。寫入走原子替換。

舊專案若沒有 `models/` 目錄，開啟時不報錯。第一次訓練或保存劃分時才建立。

刪除流程中的分割節點時，對應目錄會移到 `temp/deleted-models/`。若復原刪除，目錄會還原。

原生引擎只有一個 DLL：`VzAiStudio.Native.dll`。LibTorch 放在專案外，例如 `D:\third_party\libtorch`，以環境變數 `VZ_LIBTORCH_DIR` 指向該目錄。有 NVIDIA 顯卡時，執行環境需能找到 `VZ_LIBTORCH_DIR\lib` 內的 `torch_cuda.dll` 等相依檔。無顯卡電腦可部署 CPU-only LibTorch，訓練與推理仍須能跑。找不到 DLL 或未連結 LibTorch 時，程式會誠實報錯，不會產生假訓練曲線。

權重檔為 `model.vzseg.pt`，內容是 CPU 張量。載入時一律 map 到目標裝置，因此 GPU 訓練後可在純 CPU 機器推理。舊檔 `model.pt` 若存在仍可讀取。

第 8 階段檢測權重為 `model.vzdet.pt`，分類權重為 `model.vzcls.pt`，同樣以 CPU 張量保存。中斷續訓另存 `optim.vzdet.pt`／`optim.vzcls.pt` 與 `resume-meta.json`。刪除節點時模型目錄移到 `temp/deleted-models/`。

第 9 階段起，定位節點使用 `palette.vzloc.json` 與 `points/{imageId}/{viewId}.vzpts.json`；裝配檢查使用 `palette.vzasm.json`；幾何匹配使用 `geom.vzgeo.json`；OCR 使用 `palette.vzocr.json` 與 `chars/{imageId}/{viewId}.vzocr.json`。定位／裝配檢查權重為 `model.vzloc.pt`，OCR 權重為 `model.vzocr.pt`，續訓另存對應 optimizer 與 `resume-meta.json`。EL 裝配與 EL OCR 的輕量模型以 JSON 保存，無 LibTorch 也可訓練與推理。舊專案沒有這些檔時，開啟不報錯。

第 10 階段起，非監督分割使用 `palette.vzuseg.json`，權重 `model.vzuseg.pt`，續訓另存 `optim.vzuseg.pt` 與 `resume-meta.json`。非監督分類使用 `palette.vzucls.json`，權重 `model.vzucls.pt`，續訓另存 `optim.vzucls.pt`。推理得分圖快取後，變更像素／區域／NG 閾值只重算統計，不重跑 GPU。EL 非監督分割、EL 分類、EL 非監督分類、EL 異常分類的輕量模型以 JSON 保存，無顯卡、無 LibTorch 也可建模與推理。舊專案沒有這些檔時，開啟不報錯。

第 13 階段起，視覺語言模型候選框節點使用 `palette.vzvlm.json`（格式識別 `vzvlm`）與 `boxes/{imageId}/{viewId}.vzvlmbox.json`，並可保存不學習遮罩。每個類別含文字提示詞。本機輕量視覺提示微調權重為 `model.vzvlm.pt`，續訓另存 `optim.vzvlm.pt` 與 `resume-meta.json`；繼承上次模型時另寫 `inherit-meta.json` 記錄 `inheritWeightsPath`。推理候選框快取為 `predictions/{imageId}.vzvlmprd.json`，變更分數／NMS／面積／長寬比／Top-N 只重算，不重跑 GPU 或 VLM API。OpenAI-compatible 端點的 Base URL、模型名稱、逾時與 API Key 環境變數名稱存在使用者設定目錄 `vlm-endpoint-settings.json`，金鑰本身不進專案、不進版控。舊專案沒有這些檔時，開啟不報錯。

### `judgments/`

第 11 階段新增。每個綜合判定節點對應 `judgments/{nodeId}.vzjudge.json`（格式識別 `vzjudge`）。檔內保存最終類別、條件規則、參與模組（輸入節點固定參與）、執行模式（條件 UI 或 C# 腳本，二者互斥）與腳本原文。判定標準函數庫的共用檔放在使用者設定目錄 `judgment-functions.vzjfn.json`；專案內另存 `judgments/function-library.vzjfn.json` 快照，供版本回退與重現。舊專案沒有 `judgments/` 時，開啟不報錯；第一次開啟綜合判定工作區才建立預設 NG／OK。刪除綜合判定節點時，對應檔移到 `temp/deleted-judgments/`；復原刪除時還原。版本快照會一併保存 `judgments/`。

### `tools/`

第 12 階段新增。每個區域計算、影像預處理、斑點分析、測量、讀碼、相機標定、自訂區域節點對應 `tools/{nodeId}.vztool.json`（格式識別 `vztool`）。單張結果寫入 `tools/{nodeId}/results/{imageId}.vzres.json`。預處理與標定的輸出影像以 24-bit BMP 寫入 `cache/tools/{nodeId}/{imageId}.bmp`，可供前後對比；清理暫存時可刪除快取，設定與結果仍保留。舊專案沒有 `tools/` 時，開啟不報錯。刪除節點時，設定與結果移到 `temp/deleted-tools/`；復原刪除時還原。版本快照會一併保存 `tools/`。綜合判定會讀取區域計算、斑點、測量、讀碼與自訂區域的結果。

裝置模式：`Auto`（有 CUDA 用 GPU，否則自動改用 CPU）、`CUDA`（無顯卡時誠實失敗）、`CPU`（強制 float32）。後續階段沿用同一規則。

### `images/catalog.json`

每筆影像保留第 2 階段欄位：`id`、`fileName`、`relativePath`、`contentHash`（SHA-256）、`originalSourcePath`、`fileSizeBytes`、`importedUtc`、`isMissing`。新匯入另寫 `sourceAddress` 與 `sourceKind`（LocalPath／Unc／Https／MountedDrive），專案只保存位址、不複製正本。公開資料轉灰階或改檔名時，衍生檔放在 `derived/images/`，原始資料集不被改寫。zip 資料包解開後放在 `imported-packages/`，避免系統暫存被清掉後缺檔。

第 3 階段新增可選欄位（讀取舊清單時給安全預設值，不得遺失既有資料）：

| 欄位 | 預設 | 說明 |
|---|---|---|
| `displayIndex` | 依清單順序補號 | 穩定顯示序號 |
| `width` / `height` | `0` | 像素寬高；無法讀檔頭時維持 0 |
| `tagIds` | `[]` | 圖像 TagId 清單，以穩定 Id 關聯 |
| `judgmentStatus` | `Unknown` | 目前誠實維持未判定，不假造 OK／NG |
| `notes` | `""` | 選填備註 |

匯入規則：

- 相同來源路徑或相同內容雜湊：略過
- 同名但內容不同：預設改名為 `name_2.ext`；也可選擇略過、覆蓋或直接失敗
- 檔案不存在：清單標為缺檔，不自動刪除紀錄

## 版本與回退

儲存版本時，會把目前影像內容寫入 `versions/blobs`（相同雜湊只存一份），並寫入該版本的影像、標注（含 `labels/{nodeId}/`）、模型（含 `models/{nodeId}/`）、Tag、流程圖、`views/`、`judgments/` 與 `tools/` 快照。

版本目錄內會保存：

- `version.vzver.json`：影像清單快照（含 `tagIds`、解析度、判定、備註、顯示序號）與 Tag 定義
- `tags.json`：該版本的 Tag 定義複本
- `flow.vzflow.json`：該版本的流程圖快照
- `views/`：該版本的視圖轉換器快照
- `labels/`：標注快照
- `models/`：分割、檢測、分類、定位、OCR 與 EL 輕量模型快照（含續訓檢查點）
- `judgments/`：綜合判定快照
- `tools/`：第 12 階段傳統視覺設定與結果快照

**回退不會立刻覆蓋目前工作內容。** 程式只寫入 `pending-rollback.json`。必須關閉並重新開啟專案後，才會把快照寫回 `images/`、`labels/`、`models/`、`tags.json`、`flow.vzflow.json`、`views/`、`judgments/` 與 `tools/`。介面會提示並提供「立即重開專案」。

第 2 階段舊版本若沒有 Tag 快照，重開回退後會還原成空的 Tag 定義，避免與當時工作狀態不一致。

第 2、3 階段舊版本若沒有流程圖快照，重開回退後會還原成只含輸入節點的預設流程，避免沿用回退前的節點。

第 2～4 階段舊版本若沒有 `views/` 快照，重開回退後會清空目前 `views/`，之後開啟視圖轉換器時再重建預設整張圖視圖。

第 2～5 階段舊版本若沒有分割標注快照，重開回退後 `labels/` 會依該版本內容還原；若當時沒有標注檔，工作複本會回到空的標注目錄，不報錯。

第 2～6 階段舊版本若沒有 `models/` 快照，重開回退後會清空目前 `models/`，不報錯。

## 體積清理

「專案體積最佳化」只刪除 `cache/` 與 `temp/` 內的檔案，回傳刪除檔數與釋放位元組數。不會刪除：

- `images/` 原始影像
- `labels/` 標注
- `models/` 分割模型與推理快取
- `judgments/` 綜合判定
- `tools/` 傳統視覺設定與結果
- `versions/` 版本快照與 blob
- `views/` 視圖轉換器設定
- `project.vzproj.json`、`tags.json`、`flow.vzflow.json`、`thumbnail.png`

## 兩段式流程新增欄位

以下欄位都可省略，舊工程不必轉換即可開啟。

- `flow.vzflow.json` 節點 `role`：`Defect` 或 `LocateTarget`，省略為自動。
- `flow.vzflow.json` 節點 `imageScope`：`tagId`、`fileNamePrefix`、`excludePrefix`、`imageIds`；省略為跟隨上游，空物件為整個圖庫。
- 視圖轉換文件 `dynamicCrop`：`enabled`、`classId`、`padding`、`enableRotation`、`minComponentArea`、`maxComponents`、`fixedWidth`、`fixedHeight`。
- 綜合判定文件 `aggregation`：`Auto`、`WholeImage`、`AnyInstanceDefect`、`PerInstanceRules`。
- 推理快取中的 `{影像id}.instances.json` 記錄該次推理使用的個體，各個體機率圖以 `{影像id}__dyn_{n}` 保存。
- 非監督訓練設定新增 PatchCore（`modelMode: PatchCore`、`patchCore`），模型檔格式見 `docs/PATCHCORE.md`。

---

## English

This format is VzAiStudio’s own human-readable folder structure. It is a VzAiStudio-specific format and cannot be loaded by other software.

All JSON is stored as UTF-8 without a BOM. Writes go to a temporary file in the same directory and then replace the target.

### Workspace

```
MyWorkspace/
  workspace.vzws.json          Workspace descriptor
  workspace-settings.json      Open projects and the currently active project
  ProjectA/                    Project folder (the name usually matches the project display name)
  ProjectB/
```

#### `workspace.vzws.json`

| Field | Meaning |
|---|---|
| `format` | Always `vzws` |
| `formatVersion` | Currently `1` |
| `id` | Workspace identifier |
| `name` | Display name |
| `createdUtc` / `modifiedUtc` | UTC timestamps |
| `projects[]` | Project references: `id`, `relativePath`, `displayName` |

`relativePath` must be a relative path inside the workspace root and must not contain `..`.

#### `workspace-settings.json`

| Field | Meaning |
|---|---|
| `lastActiveProjectId` | Last active project |
| `openedProjectIds` | Project identifiers opened in the current session |

The recent-project list is stored outside the workspace, in the user settings directory:

- Windows: `%LOCALAPPDATA%\VzAiStudio\recent-projects.json`
- Other systems: the corresponding LocalApplicationData location

The list is capped at 12 entries. Entries whose folders no longer exist are removed automatically.

### Project

```
ProjectA/
  project.vzproj.json
  thumbnail.png
  pending-rollback.json        Present only after a rollback is requested and before the project is reopened
  tags.json                    Tag definitions (image tags / view tags)
  flow.vzflow.json             Flow graph (Phase 4)
  images/
    catalog.json               Image catalog
    *.png / *.jpg / ...
  labels/
    {nodeId}/                  Segmentation labels (Phase 6)
      palette.vzseg.json       Label palette, drawing color, per-image status
      masks/{imageId}/{viewId}.defect.vzrle
      masks/{imageId}/{viewId}.focus.vzrle
      masks/{imageId}/{viewId}.ignore.vzrle
    {nodeId}/                  Detection labels (Phase 8)
      palette.vzdet.json       Label palette, drawing color, standard box size, per-image status
      boxes/{imageId}/{viewId}.vzbox.json
      masks/{imageId}/{viewId}.ignore.vzrle
    {nodeId}/                  Classification labels (Phase 8)
      palette.vzcls.json       Class palette and per-image class
      masks/{imageId}/{viewId}.ignore.vzrle
    {nodeId}/                  Location labels (Phase 9)
      palette.vzloc.json       Keypoint palette, node template, per-image status
      points/{imageId}/{viewId}.vzpts.json
      masks/{imageId}/{viewId}.ignore.vzrle
    {nodeId}/                  Geometric matching (Phase 9)
      geom.vzgeo.json          One template per class, angle/scale search, score, and NMS
    {nodeId}/                  Assembly check (Phase 9)
      palette.vzasm.json       Keypoints and layout template
    {nodeId}/                  EL assembly check (Phase 9)
      elasm.vzelasm.json       Few-shot boxes, per-view count rules, threshold 0 = automatic recommendation
    {nodeId}/                  Character recognition (Phase 9)
      palette.vzocr.json       Enabled character classes, polarity, string/node templates
      chars/{imageId}/{viewId}.vzocr.json
    {nodeId}/                  EL character recognition (Phase 9)
      elocr.vzelocr.json       Few-shot character boxes, polarity, threshold 0 = automatic recommendation
    {nodeId}/                  Unsupervised segmentation (Phase 10)
      palette.vzuseg.json      Per-image OK/NG status; the test set may also store defect masks
      masks/{imageId}/{viewId}.defect.vzrle
    {nodeId}/                  Unsupervised classification (Phase 10)
      palette.vzucls.json      Per-image OK/NG status
    {nodeId}/                  EL unsupervised segmentation (Phase 10)
      eluseg.vzeluseg.json     Representative sample count, fineness, registration error, pixel/region thresholds
    {nodeId}/                  EL classification (Phase 10)
      elcls.vzelcls.json       Few-shot classes, rotation augmentation, threshold 0 = automatic recommendation
    {nodeId}/                  EL unsupervised classification (Phase 10)
      elucls.vzelucls.json     A small set of OK images and the NG threshold
    {nodeId}/                  EL anomaly classification (Phase 10)
      elanom.vzelanom.json     Block spatial grid, threshold, and normal score
    {nodeId}/                  VLM detection (Phase 13)
      palette.vzvlm.json       Class palette, text prompts, per-image status
      boxes/{imageId}/{viewId}.vzvlmbox.json
      masks/{imageId}/{viewId}.ignore.vzrle
  views/
    {nodeId}.vzview.json       View-converter settings (Phase 5)
  judgments/
    {nodeId}.vzjudge.json      Integrated-judgment conditions, mode, and C# script (Phase 11)
    function-library.vzjfn.json Project snapshot of the judgment function library
  tools/
    {nodeId}.vztool.json       Traditional vision tool settings (Phase 12)
    {nodeId}/results/{imageId}.vzres.json  Per-image execution result
  models/
    {nodeId}/                  Segmentation model (Phase 7)
      model.pt                 LibTorch weights (this program’s own format)
      model-meta.json          Architecture, channels, input size, version, and fingerprint
      split.json               Train/test split and recommendation set
      thresholds.json          Pixel/region/feature thresholds and inference parameters
      curves.json              Per-epoch loss / pixel recall / pixel precision
      eval-report.json         Summary metrics, class overview, timing, and the “More” table
      predictions/
        {imageId}.vzprd        Compact probability-map cache; changing thresholds can recompute without rerunning the GPU
    {nodeId}/                  Detection model (Phase 8)
      model.vzdet.pt           CPU tensor weights
      optim.vzdet.pt           Optimizer state for interrupted-resume training
      resume-meta.json         Completed epochs, target epochs, curves, seed, device
      split.json / thresholds.json / curves.json / model-meta.json
      predictions/{imageId}.vzdetprd.json   Low-score candidate-box cache; changing thresholds can recompute
    {nodeId}/                  Classification model (Phase 8)
      model.vzcls.pt
      optim.vzcls.pt
      resume-meta.json
      predictions/{imageId}.vzclsprd.json   Class scores and CAM heatmaps
    {nodeId}/                  Location / assembly-check model (Phase 9)
      model.vzloc.pt
      optim.vzloc.pt
      resume-meta.json
    {nodeId}/                  OCR model (Phase 9)
      model.vzocr.pt
      optim.vzocr.pt
      resume-meta.json
    {nodeId}/                  EL assembly / EL OCR lightweight model (Phase 9)
      el-assembly-model.json or el-ocr-model.json
    {nodeId}/                  Unsupervised segmentation model (Phase 10)
      model.vzuseg.pt          CPU tensor weights
      optim.vzuseg.pt          Optimizer state for interrupted-resume training
      resume-meta.json
      thresholds.json          Pixel/region/feature thresholds; changing thresholds recomputes without rerunning the GPU
      curves.json              Reconstruction-error curves
      predictions/{imageId}.vzusegprd.json   Anomaly-score map cache
    {nodeId}/                  Unsupervised classification model (Phase 10)
      model.vzucls.pt
      optim.vzucls.pt
      resume-meta.json
      latent-center.json       Latent feature center
      predictions/{imageId}.vzuclsprd.json
    {nodeId}/                  EL unsupervised segmentation / EL classification / EL unsupervised classification / EL anomaly classification (Phase 10)
      el-unsuper-seg-model.json or el-classify-model.json or el-unsuper-cls-model.json or el-anomaly-cls-model.json
  versions/
    blobs/{first 2 hash chars}/{sha256} Content-addressed image snapshots that avoid duplicate storage
    {versionId}/
      version.vzver.json
      tags.json                Tag-definition snapshot for that version
      flow.vzflow.json         Flow-graph snapshot for that version
      views/                   View-converter snapshot for that version
      labels/                  Label snapshot for that version
      judgments/               Integrated-judgment and function-library snapshot for that version
  cache/                       Rebuildable cache
  temp/                        Rebuildable temporary files
```

#### `project.vzproj.json`

| Field | Meaning |
|---|---|
| `format` | Always `vzproj` |
| `id` / `name` / `folderName` | Identifier, display name, folder name |
| `notes` | Notes |
| `createdUtc` / `modifiedUtc` | UTC timestamps |
| `thumbnailRelativePath` | Usually `thumbnail.png` |
| `thumbnailSourceImageId` | Image identifier used to generate the thumbnail |
| `currentVersionId` | Most recently saved or applied version |

#### `tags.json`

| Field | Meaning |
|---|---|
| `format` | Always `vztag` |
| `formatVersion` | Currently `1` |
| `tags[]` | Tag definitions: `id`, `kind` (`Image` or `View`), `name`, `color` (`#RRGGBB`), `hotkeySlot` (image tags only, 1–9 maps to Ctrl+1–Ctrl+9) |

Names are trimmed. Within the same kind, names are case-insensitive and must be unique. Colors must be unique within the same kind. Deleting a tag also removes that TagId from every image.

If a Phase 2 project has no `tags.json`, opening it creates an empty definition file and leaves existing images unchanged.

View-tag definitions are stored in `tags.json`. Each view’s TagId list is stored in the corresponding `views/{nodeId}.vzview.json`. Deleting a view-tag definition also clears that TagId from every view.

#### `flow.vzflow.json`

Added in Phase 4. The format identifier is `vzflow`, and `formatVersion` is currently `1`. Writes also use atomic replacement.

| Field | Meaning |
|---|---|
| `format` | Always `vzflow` |
| `formatVersion` | Currently `1` |
| `nodes[]` | `id`, `typeId`, `displayName`, `notes`, `enabled`, `x`, `y` |
| `edges[]` | `id`, `fromNodeId`, `toNodeId` |

Rules in brief:

- Every flow has exactly one `input` node. It cannot be deleted, disabled, or given an incoming edge.
- All 23 algorithm and tool nodes require a preceding `view-converter` and cannot skip it. Image preprocessing and region calculation / region modeling belong to this group.
- `integration` (integrated judgment) does not require a preceding view converter, but the input node is always connected and cannot be disconnected.
- Region calculation can merge other upstream branches after it already has a preceding view converter.
- Older Phase 2 and Phase 3 projects without `flow.vzflow.json` open by creating a default empty flow that contains only the input node. Opening does not fail, and existing images and tags are preserved.

`typeId` must come from the unified registry. Smart labeling and AI Agent are registered only as auxiliary capabilities and are not written as flow nodes.

#### `views/{nodeId}.vzview.json`

Added in Phase 5. Each `view-converter` node has one file. `nodeId` must be a safe filename fragment and must not contain path traversal. Writes use atomic replacement. The format identifier is `vzview`, and `formatVersion` is currently `1`.

| Field | Meaning |
|---|---|
| `format` | Always `vzview` |
| `formatVersion` | Currently `1` |
| `nodeId` | Corresponding flow-node identifier |
| `transformGroups` | `TransformGroupId ->` width, height, horizontal offset, vertical offset, angle, erode/dilate, unit |
| `images` | Per-image view list, manual/automatic masks, invert flag |
| `filter` | Whether to keep OK, whether to keep all NG, and the selected NG class list |
| `autoSplit` | Default segmentation auto-split configuration: enabled, tile width/height, overlap, border mode, skip fully masked tiles |
| `lastApplied` | View snapshot from the last apply, used to detect large changes for classification / unsupervised classification |
| `applied` | Whether apply has already been run |

Each view stores `viewId`, `transformGroupId`, center `cx` / `cy`, `width`, `height`, `angleDeg`, `erodeDilate`, source `Default / Manual / Split / AutoTile / Merged`, and `viewTagIds`.

If an older project has no `views/` directory, opening it does not fail. The first time that view converter is loaded, a default full-image view is created for every image.

When a view-converter node is deleted from the flow, the corresponding file is moved to `temp/deleted-views/`. Undoing the deletion restores the file.

#### `labels/{nodeId}/`

Added in Phase 6. Each segmentation node has its own subdirectory. `nodeId`, `imageId`, and `viewId` must be safe filename fragments and must not contain path traversal. Writes use atomic replacement.

`palette.vzseg.json` uses the format identifier `vzseg`, and `formatVersion` is currently `1`.

| Field | Meaning |
|---|---|
| `format` | Always `vzseg` |
| `formatVersion` | Currently `1` |
| `nodeId` | Corresponding flow-node identifier |
| `palette` | Class list (`id` 1–254, `name`, unique `color`, `visible`), `drawingColor`, `useDefaultLabel`, `defaultLabelId`, `selectedLabelId` |
| `images` | Per-image status: `status` (`Unlabeled` / `Ok` / `Ng`), whether focus-learn / ignore regions exist, and mask sizes for each view |

Pixel masks are not stored in JSON. Defect masks store `ushort` class IDs (`0` = background). Focus-learn and ignore are independent binary masks. Files use RLE / Deflate binary with the `VZMSK` magic number so 4K masks do not become huge integer arrays. A `viewId` of `full` means the whole image; other values correspond to view identifiers from the preceding view converter.

If an older project has no `labels/` directory or no subdirectory for that node, opening it does not fail. The default palette is created the first time the segmentation labeling workspace is opened.

When a segmentation node is deleted from the flow, the corresponding directory is moved to `temp/deleted-labels/`. Undoing the deletion restores the directory.

From Phase 8 onward, detection nodes use `palette.vzdet.json` and `boxes/{imageId}/{viewId}.vzbox.json`; classification nodes use `palette.vzcls.json`. Both can store ignore masks. If an older project lacks these files, opening it does not fail; the default palette is created the first time the corresponding workspace is opened. Deleting a detection or classification node also moves the label directory to `temp/deleted-labels/`.

#### `models/{nodeId}/`

Added in Phase 7. Each segmentation node has its own subdirectory. `nodeId` and `imageId` must be safe filename fragments and must not contain path traversal. Writes use atomic replacement.

If an older project has no `models/` directory, opening it does not fail. The directory is created the first time training runs or a split is saved.

When a segmentation node is deleted from the flow, the corresponding directory is moved to `temp/deleted-models/`. Undoing the deletion restores the directory.

The native engine has a single DLL: `VzAiStudio.Native.dll`. LibTorch lives outside the project, for example `D:\third_party\libtorch`, and the environment variable `VZ_LIBTORCH_DIR` points to that directory. When an NVIDIA GPU is present, the runtime must be able to find `torch_cuda.dll` and related files in `VZ_LIBTORCH_DIR\lib`. A machine without a GPU can deploy CPU-only LibTorch, and training and inference must still run. If the DLL is missing or LibTorch is not linked, the program reports the error honestly and does not produce fake training curves.

The weight file is `model.vzseg.pt` and stores CPU tensors. Loading always maps to the target device, so a GPU-trained model can run inference on a CPU-only machine. An older `model.pt` file is still readable if it exists.

Phase 8 detection weights are `model.vzdet.pt` and classification weights are `model.vzcls.pt`, also stored as CPU tensors. Interrupted-resume training also stores `optim.vzdet.pt` / `optim.vzcls.pt` and `resume-meta.json`. Deleting a node moves the model directory to `temp/deleted-models/`.

From Phase 9 onward, location nodes use `palette.vzloc.json` and `points/{imageId}/{viewId}.vzpts.json`; assembly check uses `palette.vzasm.json`; geometric matching uses `geom.vzgeo.json`; OCR uses `palette.vzocr.json` and `chars/{imageId}/{viewId}.vzocr.json`. Location / assembly-check weights are `model.vzloc.pt`, OCR weights are `model.vzocr.pt`, and resume training stores the matching optimizer and `resume-meta.json`. EL assembly and EL OCR lightweight models are stored as JSON and can train and infer without LibTorch. If an older project lacks these files, opening it does not fail.

From Phase 10 onward, unsupervised segmentation uses `palette.vzuseg.json`, weights `model.vzuseg.pt`, and resume files `optim.vzuseg.pt` and `resume-meta.json`. Unsupervised classification uses `palette.vzucls.json`, weights `model.vzucls.pt`, and resume file `optim.vzucls.pt`. After inference score maps are cached, changing pixel / region / NG thresholds only recomputes statistics and does not rerun the GPU. Lightweight models for EL unsupervised segmentation, EL classification, EL unsupervised classification, and EL anomaly classification are stored as JSON and can be built and inferred without a GPU or LibTorch. If an older project lacks these files, opening it does not fail.

From Phase 13 onward, VLM detection nodes use `palette.vzvlm.json` (format identifier `vzvlm`) and `boxes/{imageId}/{viewId}.vzvlmbox.json`, and they can store ignore masks. Each class includes a text prompt. Local lightweight visual-prompt fine-tune weights are `model.vzvlm.pt`, with resume files `optim.vzvlm.pt` and `resume-meta.json`. Inheriting the previous model also writes `inherit-meta.json` to record `inheritWeightsPath`. Inference candidate-box cache is `predictions/{imageId}.vzvlmprd.json`. Changing score / NMS / area / aspect ratio / Top-N only recomputes and does not rerun the GPU or the VLM API. The OpenAI-compatible endpoint Base URL, model name, timeout, and API-key environment-variable name are stored in the user settings file `vlm-endpoint-settings.json`. The key itself is not stored in the project or in version control. If an older project lacks these files, opening it does not fail.

#### `judgments/`

Added in Phase 11. Each integrated-judgment node corresponds to `judgments/{nodeId}.vzjudge.json` (format identifier `vzjudge`). The file stores final classes, condition rules, participating modules (the input node always participates), execution mode (condition UI or C# script, mutually exclusive), and the script source. The shared judgment function library lives in the user settings file `judgment-functions.vzjfn.json`. The project also stores a `judgments/function-library.vzjfn.json` snapshot for version rollback and reproduction. If an older project has no `judgments/`, opening it does not fail; default NG / OK classes are created the first time the integrated-judgment workspace is opened. Deleting an integrated-judgment node moves the corresponding file to `temp/deleted-judgments/`; undoing the deletion restores it. Version snapshots also save `judgments/`.

#### `tools/`

Added in Phase 12. Each region-calculation, image-preprocessing, blob-analysis, measurement, code-reading, camera-calibration, and custom-region node corresponds to `tools/{nodeId}.vztool.json` (format identifier `vztool`). Per-image results are written to `tools/{nodeId}/results/{imageId}.vzres.json`. Preprocessing and calibration output images are written as 24-bit BMP to `cache/tools/{nodeId}/{imageId}.bmp` for before/after comparison. Cleaning temporary files may delete the cache; settings and results remain. If an older project has no `tools/`, opening it does not fail. Deleting a node moves settings and results to `temp/deleted-tools/`; undoing the deletion restores them. Version snapshots also save `tools/`. Integrated judgment reads results from region calculation, blob analysis, measurement, code reading, and custom region.

Device modes: `Auto` (use the GPU when CUDA is available, otherwise fall back to CPU), `CUDA` (fail honestly when no GPU is present), `CPU` (force float32). Later phases keep the same rule.

#### `images/catalog.json`

Each image keeps the Phase 2 fields: `id`, `fileName`, `relativePath`, `contentHash` (SHA-256), `originalSourcePath`, `fileSizeBytes`, `importedUtc`, `isMissing`. New imports also write `sourceAddress` and `sourceKind` (LocalPath / Unc / Https / MountedDrive). The project stores addresses only and does not copy originals. Grayscale conversion or renamed public-dataset files go to `derived/images/`; the original dataset is not rewritten. Zip packages are extracted into `imported-packages/` so image addresses stay valid after system temp cleanup.

Phase 3 added optional fields. When an older catalog is read, safe defaults are applied and existing data must not be lost:

| Field | Default | Meaning |
|---|---|---|
| `displayIndex` | Filled from catalog order | Stable display index |
| `width` / `height` | `0` | Pixel width and height; remains 0 if the file header cannot be read |
| `tagIds` | `[]` | Image TagId list, linked by stable Id |
| `judgmentStatus` | `Unknown` | Currently remains honestly unjudged; OK / NG is not invented |
| `notes` | `""` | Optional notes |

Import rules:

- Same source path or same content hash: skip
- Same name but different content: rename to `name_2.ext` by default; skip, overwrite, or fail can also be chosen
- File missing: the catalog marks the file as missing and does not delete the record automatically

### Versions and rollback

Saving a version writes the current image content into `versions/blobs` (identical hashes are stored once) and writes snapshots of images, labels (including `labels/{nodeId}/`), models (including `models/{nodeId}/`), tags, the flow graph, `views/`, `judgments/`, and `tools/` for that version.

A version directory stores:

- `version.vzver.json`: image-catalog snapshot (including `tagIds`, resolution, judgment, notes, display index) and tag definitions
- `tags.json`: a copy of that version’s tag definitions
- `flow.vzflow.json`: that version’s flow-graph snapshot
- `views/`: that version’s view-converter snapshot
- `labels/`: label snapshot
- `models/`: segmentation, detection, classification, location, OCR, and EL lightweight-model snapshots (including resume checkpoints)
- `judgments/`: integrated-judgment snapshot
- `tools/`: Phase 12 traditional-vision settings and result snapshots

**Rollback does not immediately overwrite the current working content.** The program only writes `pending-rollback.json`. The project must be closed and reopened before snapshots are written back to `images/`, `labels/`, `models/`, `tags.json`, `flow.vzflow.json`, `views/`, `judgments/`, and `tools/`. The UI prompts the user and offers “立即重開專案” (“Reopen project now”).

If an older Phase 2 version has no tag snapshot, reopening after rollback restores empty tag definitions so the state matches that version.

If an older Phase 2 or Phase 3 version has no flow-graph snapshot, reopening after rollback restores a default flow that contains only the input node, rather than keeping nodes from before the rollback.

If an older Phase 2–4 version has no `views/` snapshot, reopening after rollback clears the current `views/`. Default full-image views are rebuilt the next time the view converter is opened.

If an older Phase 2–5 version has no segmentation-label snapshot, reopening after rollback restores `labels/` from that version. If that version had no label files, the working copy returns to an empty label directory and does not fail.

If an older Phase 2–6 version has no `models/` snapshot, reopening after rollback clears the current `models/` and does not fail.

### Size cleanup

**Project size optimization** deletes only files inside `cache/` and `temp/`, and returns the number of deleted files and the bytes released. It does not delete:

- Original images in `images/`
- Labels in `labels/`
- Segmentation models and inference caches in `models/`
- Integrated judgment in `judgments/`
- Traditional vision settings and results in `tools/`
- Version snapshots and blobs in `versions/`
- View-converter settings in `views/`
- `project.vzproj.json`, `tags.json`, `flow.vzflow.json`, `thumbnail.png`

### Two-stage flow fields

These fields are optional. Older projects open without conversion.

- Node `role` in `flow.vzflow.json`: `Defect` or `LocateTarget`. Omitted means automatic.
- Node `imageScope` in `flow.vzflow.json`: `tagId`, `fileNamePrefix`, `excludePrefix`, `imageIds`. Omitted means follow upstream; an empty object means the whole gallery.
- View-converter document `dynamicCrop`: `enabled`, `classId`, `padding`, `enableRotation`, `minComponentArea`, `maxComponents`, `fixedWidth`, `fixedHeight`.
- Integrated-judgment document `aggregation`: `Auto`, `WholeImage`, `AnyInstanceDefect`, `PerInstanceRules`.
- Inference cache `{imageId}.instances.json` records the instances used for that inference. Per-instance probability maps are stored as `{imageId}__dyn_{n}`.
- Unsupervised training settings add PatchCore (`modelMode: PatchCore`, `patchCore`). See `docs/PATCHCORE.md` for the model-file format.
