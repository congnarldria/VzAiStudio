# 自動標註

語言： [繁體中文](AUTO_LABELING.md) · [English](AUTO_LABELING.en.md) · [日本語](AUTO_LABELING.ja.md)

本文件說明 VzAiStudio 目前程式實際提供的自動／半自動標註能力。內容以 `stage5-latency` 上的程式為準：目錄裡看得到的供應者，若 UI 選得到但預標路徑沒接通，會寫成**尚未提供**。

自動標註產出的是**草稿**。分割預標不會直接覆寫正式標注；必須人工審閱後按「接受草稿」才寫入。未審閱的草稿不應當成訓練標注。

相關既有文件：

- SAM 互動標註：[`SAM_ANNOTATION.md`](SAM_ANNOTATION.md)
- 外部標註工具（X-AnyLabeling／ISAT）：[`EXTERNAL_LABELING.md`](EXTERNAL_LABELING.md)
- 無顯卡／CPU：[`CPU_ONLY_GUIDE.md`](CPU_ONLY_GUIDE.md)
- 新模型選型：[2026-12 自動標註模型選型與升級規劃](#2026-12-自動標註模型選型與升級規劃)（2026-12-30，尚未接入）

## 總覽

「自動標註」在本程式裡分成幾條獨立路徑，不要混為同一套供應者清單。

| 路徑 | 入口 | 產出 | 是否寫入正式標注 |
|---|---|---|---|
| 分割 AI 不規則預標 | 分割標注工作區頂部「AI 不規則預標」圖示 | 像素級遮罩草稿 | 按「接受草稿」後才寫入 |
| SAM 互動標註 | 分割標注左側 SAM 按鈕 | 依正點／負點／框的遮罩草稿 | 按「接受草稿」後才寫入 |
| 筆劃預覽標註／貼邊 | 分割標注左側對應工具 | 預覽遮罩 | 按套用預覽或 Enter 後才寫入 |
| 視覺語言模型候選框 | 該工作區「推理」 | 候選框，顯示在畫布與「推理與過濾」清單 | **不會**自動寫入標注框；需人工用「自由框」畫正式標注 |
| 外部標註來回 | 流程節點右鍵匯出／匯入 | 交換資料夾裡的 JSON | 匯入確認後才覆寫 |
| 綜合判定規則草稿 | 綜合判定工作區 | 判定規則草稿 | 與影像標註無關 |

### 分割預標供應者（`AutoLabelProviderCatalog`）

下拉選單文字格式為 `[分類] 顯示名稱（不規則遮罩）` 或 `[分類] 顯示名稱（輔助／分類）`。

| 供應者 | 本地或雲端 | 是否付費 | 適合任務 | 硬體需求 | 是否需網路 | 影像是否送出本機 | 預標是否已接通 |
|---|---|---|---|---|---|---|---|
| 本機分割模型預標（VzAiStudio） | 本地 | 否（用本專案已訓練權重） | 分割預標 | 與分割推論相同；無 CUDA 時走 CPU | 否 | 否 | 是。節點須已有訓練完成的分割模型 |
| 本機特徵貼邊預標（免訓練草稿） | 本地 | 否 | 分割預標（色差／灰階異常草稿） | 純 CPU | 否 | 否 | 是 |
| 本機 Ollama 視覺模型 | 本地（需本機另裝 Ollama） | 否（模型自備） | 目錄寫分類／OCR／初篩 | 目錄寫需 VRAM／RAM 達標 | 否（預設連本機 `127.0.0.1:11434`） | 目錄若接通會送到本機 Ollama | **尚未提供**。選此來源按「開始產生不規則草稿」會失敗，不會呼叫 Ollama |
| 遠端我的主機（內網 AI 標註閘道） | 內網遠端 | 否 | 分割預標（目前主機只跑特徵貼邊） | Client 本機幾乎不需 GPU；Server 預設不強制 GPU，可用 RAM 預設 ≥ 1536 MB | 需內網，不需外網 | 是，送到內網主機記憶體；主機不寫硬碟 | 是。主機實際只執行特徵貼邊，不跑分割模型、不代轉雲端 |
| OpenRouter（免費視覺／輔助模型） | 雲端 | 免費額度（仍需 API 金鑰） | 分割預標：模型回傳缺陷框，再轉成遮罩草稿 | 本機無特殊 GPU 要求 | 是 | 是，送到設定的 Base URL（預設 OpenRouter） | **已提供**。未填金鑰時介面顯示「尚未設定 API 金鑰」 |
| OpenRouter（付費進階模型） | 雲端 | 是 | 同上；呼叫可能產生費用 | 本機無特殊 GPU 要求 | 是 | 同上 | **已提供**。與免付費的差別只在建議模型清單，實際模型名稱由使用者填寫 |

SAM、VLM 端點、本機 VLM 微調模型不在上述目錄裡，見後文各節。

適合任務欄的「框／分類／OCR」：

- **分割預標**：本機分割模型、特徵貼邊、內網閘道，以及 OpenRouter 免付費／付費，都可產出遮罩草稿。雲端視覺模型本身只回傳框，遮罩來自 SAM 或框內特徵貼邊。
- **框**：視覺語言模型候選框可產出候選框，不會自動寫入標注框。雲端預標的框只作為遮罩草稿的中間結果。Ollama 分割預標仍尚未提供。
- **分類**：自動標註目錄沒有把分類結果寫回分類模組標注的流程。
- **OCR**：自動標註目錄沒有 OCR 預標。OCR 模組仍是人工標字元後訓練本機模型。Ollama 用途說明寫了 OCR，但該供應者尚未接通。

## 共同原則：預標必須人工審閱才能訓練

1. 產生草稿後，畫布只顯示預覽，正式缺陷圖層尚未改變。
2. 逐張檢查：漏標、溢標、把背景當缺陷、把缺陷當背景。
3. 按「接受草稿」才寫入目前類別；不滿意按「放棄草稿」。
4. 接受後仍應用筆刷／橡皮擦修正，再按「保存」。
5. 訓練只應使用已保存、已審閱的標注。不要把未接受的草稿、或未修正的粗糙草稿直接拿去訓練。

工廠模式禁止標注。請在常規模式操作。

---

## 本機分割模型預標（VzAiStudio）

**識別碼：** `local-segmentation-model`  
**下拉顯示：** `[本地可用] 本機分割模型預標（VzAiStudio）（不規則遮罩）`

### 用途

呼叫**目前分割節點已訓練完成**的專用分割模型，把推論遮罩轉成與影像同尺寸的二值草稿（非 0 即前景）。適合已有初代模型、要對後續批次做半自動預標的產線。

### 何時用／不該用

- 該用：節點目錄已有 `model` 權重與訓練中繼資料，且類別定義與目前標注一致。
- 不該用：尚未訓練。此時會提示改選「本機特徵貼邊預標（免訓練草稿）」。
- 不該用：要標的缺陷型態與訓練資料差很多。模型沒看過的缺陷不會因為「自動」就變正確。

### 設定

不需 API 金鑰、不需網路。使用專案內該節點的分割權重與門檻（`LoadThresholdsOrDefault`）。推論裝置跟隨「設定 → 硬體選擇」。

若該影像已有推論快取，會直接依目前門檻重算，不再重跑模型。

### UI 操作步驟

1. 開啟含分割節點的專案，在流程列選取分割節點，再用 **工具 → 開啟分割標注工作區**。
2. 確認該節點已訓練完成。
3. 按頂部「AI 不規則預標（支援批量選圖）」圖示。
4. 「一、選擇 AI 來源」選 `[本地可用] 本機分割模型預標（VzAiStudio）（不規則遮罩）`。
5. 「二、選擇要預標的影像」選範圍，按「開始產生不規則草稿」。
6. 畫布上方出現草稿摘要與「接受草稿」「放棄草稿」。

### 技術原理

1. 若無預測快取：讀權重，依模型通道模式送 RGB 或灰階，呼叫 `SegmentationTrainingService.InferImage`，並寫入機率快取。
2. `RecalcFromCache` 依目前門檻得到遮罩。
3. 遮罩尺寸必須等於目前影像寬×高，否則拒絕套用。
4. 大於 0 的像素轉成草稿值 1。信心分數取各區域最高分，並夾在 0～1。
5. 草稿以外部預覽遮罩顯示；「接受草稿」才用 `ApplyExternalPreviewMask` 寫入缺陷圖層目前類別，並存檔。可用 Ctrl+Z 復原。

### 常見問題

- **尚未訓練完成模型：** 先訓練，或改用特徵貼邊。
- **推論完成但 0 像素：** 目前門檻下沒有缺陷像素。檢查門檻、模型與影像，不要當成已標 OK。
- **遮罩尺寸不符：** 程式拒絕套用。確認目前視圖尺寸與推論時一致。

---

## 本機特徵貼邊預標（免訓練草稿）

**識別碼：** `local-edge-feature-mask`  
**下拉顯示：** `[本地可用] 本機特徵貼邊預標（免訓練草稿）（不規則遮罩）`

### 用途

不需模型、純 CPU，依灰階局部殘差與暖色（偏紅／橘）異常產生不規則遮罩草稿。可用在第一批資料還沒有模型、或需要先列出疑似缺陷的時候。結果仍須人工審閱。

### 何時用／不該用

- 該用：金屬表面鏽斑、明顯刮傷、與背景亮度差大的區域。
- 不該用：低對比缺陷、紋理複雜的良品表面、需要精確類別邊界的最終標注。此演算法不是訓練過的分割網路。
- 灰階圖沒有暖色特徵，只靠亮度殘差。

### 設定

無 endpoint、無金鑰。內網閘道 Server 的 `/api/prelabel` 也是跑同一套演算法。

### UI 操作步驟

與上一節相同，來源改選特徵貼邊。無模型時這是目前唯一能在本機穩定產出遮罩草稿的目錄項目。

### 技術原理

1. 每像素算亮度與暖色值。
2. 分數取「全域亮度偏離 + 局部殘差」與「暖色」的較大者。
3. 門檻為 `max(2.2, 平均分數 + 2.1 × 標準差)`。
4. 3×3 鄰域至少 2 個前景鄰居才保留，去掉孤立噪點。
5. 疑似度由最高分與門檻差距估算，不是神經網路機率。

隨機抽樣若勾選「優先挑疑似有缺陷的圖」，無模型快取時會用這套特徵分數排序。

### 常見問題

- **0 像素：** 畫面太平或異常不夠突出。改人工標，或先調影像對比後再預標。
- **滿畫面雜點：** 提高後續人工審閱；必要時放棄草稿重標。
- **把高光當缺陷：** 特徵法常見。接受前必須看圖。

---

## 本機 Ollama 視覺模型

**識別碼：** `local-ollama-vision`  
**下拉顯示：** `[本地可用] 本機 Ollama 視覺模型（輔助／分類）`  
**狀態：尚未提供**（目錄與設定欄位存在，分割預標未呼叫）

### 用途（目錄文字，非已接通能力）

目錄寫：適合圖檔分類、文字 OCR 與大範圍初篩，不適合精細像素級不規則分割；需主機 VRAM／RAM 達標才允許啟動。

### 實際行為

- 「AI 像素級不規則預標」對話框可以選到這一項。
- 確認後 `SegmentationPreLabelService` 回傳失敗，說明此來源尚未接到分割預標，並請改選本機分割模型、特徵貼邊、遠端我的主機，或已設定金鑰的雲端預標。
- **沒有**任何程式讀取設定裡的「本機 Ollama 端點」去送圖或取回分類／OCR。
- 硬體守衛有 `forLocalLlm` 參數，但啟動路徑從未以該旗標檢查本機大模型。

若要在本機用 Ollama 做**檢測框候選**，請走 **視覺語言模型候選框**工作區，自行把 Base URL 設成例如 `http://127.0.0.1:11434/v1`，模型名稱例如 `qwen2.5vl:7b`。那是另一條功能，不會出現在自動標註供應者下拉裡。

### 設定（僅儲存，預標未使用）

「AI 標註主機／連線」對話框有「本機 Ollama 端點：」，預設 `http://127.0.0.1:11434`。按「儲存並套用」寫入：

```
%LOCALAPPDATA%\VzAiStudio\ai-gateway-settings.json
```

此檔在使用者目錄，不在專案內，也不應提交 git。

### UI 操作步驟

目前沒有可用的 Ollama 自動標註步驟。選此來源只會得到失敗說明。

### 常見問題

- **選了卻失敗：** 這是目前程式的誠實失敗，不是 Ollama 沒裝好。
- **設定裡填了端點仍無效：** 預標流程不讀這個欄位。

---

## 遠端我的主機（內網 AI 標註閘道）

**識別碼：** `remote-lan-gateway`  
**下拉顯示：** `[遠端我的主機] 遠端我的主機（內網 AI 標註閘道）（不規則遮罩）`

### 用途

產線機把影像送到內網另一台已啟動 Server 的 VzAiStudio，取回遮罩草稿。適合產線機不想在本機跑預標、或本機算力不足時，借用內網主機。

### 何時用／不該用

- 該用：內網可連、主機已按「立即啟動 Server」、Client 已填主機位址。
- 不該用：把「借用主機算力」理解成主機會跑分割模型或代轉 OpenRouter。**目前主機 `/api/prelabel` 一律跑特徵貼邊**，請求裡的 `ProviderId` 不會改演算法。
- 不該用：主機與產線之間網路不可信。閘道是 HTTP，沒有帳密或權杖。

### 設定

點主視窗底部狀態列徽章（預設文字類似 `⚪ AI 標註：僅本機模式（未啟用 Server）`），開啟「AI 標註主機（Server）／連線（Client）與來源用途說明」。

**主機（Server）：**

1. 可勾「啟動 VzAiStudio 時自動開啟內網 AI Server」。
2. 「監聽埠號」預設 `5890`。
3. 可勾「強制要求可用 CUDA GPU 才啟動 Server」。預設不勾，純 CPU 在記憶體足夠時也可啟動。
4. 「最低系統可用 RAM (MB)」預設 1536；「最低 GPU 剩餘 VRAM (MB)」預設 2048（僅在要求 GPU 時檢查）。
5. 按「立即啟動 Server」或「停止 Server」。
6. 跨機監聽 `0.0.0.0` 時，程式會先試 `http://+:埠/`；若權限不足會退回只綁 `127.0.0.1`，狀態列會提示需以系統管理員註冊 HTTP URLACL。

**產線端（Client）：**

1. 勾「啟用產線 Client 模式」。
2. 「遠端主機位址」例如 `http://192.168.1.100:5890`。
3. 按「測試連線」，成功會顯示已連上的位址與機器名稱。
4. 按「儲存並套用」。

設定同樣寫入 `%LOCALAPPDATA%\VzAiStudio\ai-gateway-settings.json`。硬體檢查寫入 `%LOCALAPPDATA%\VzAiStudio\logs\ai-gateway-hardware.log`。

預標時 Client **固定**向主機送 `ProviderId = local-edge-feature-mask`，並把影像像素以 Base64 放進 JSON。逾時 15 秒。

### UI 操作步驟

1. 主機啟動 Server，確認徽章變成 `🟢 AI 標註主機（Server）：執行中（位址）`。
2. 產線端填遠端位址並測試連線。
3. 進入分割標注，開「AI 不規則預標」，來源選遠端我的主機。
4. 產生草稿後同樣要「接受草稿」或「放棄草稿」。

若未填遠端位址，會提示先在狀態列設定內網主機 IP。

### 技術原理

Server 提供：

- `GET /api/health`
- `GET /api/providers`（回傳目錄中除「遠端我的主機」以外的項目；**Client 預標 UI 不會用這份清單改下拉**）
- `POST /api/prelabel`

請求排隊，一次只算一張。影像只在記憶體解碼，算完釋放，不寫入主機硬碟。遮罩以 GZip + Base64 回傳。

Client 模式 UI 寫「由主機代轉雲端 API」，但 Server **沒有**轉呼叫 OpenRouter 或 Ollama 的程式。

### 常見問題

- **測試連線失敗：** 核對 IP、埠、防火牆、Server 是否在跑、是否只綁了本機回環。
- **硬體防呆略過啟動：** 徽章仍顯示僅本機模式；對話框「硬體防呆檢查紀錄」與 log 有繁中原因。主程式不會因此崩潰。
- **以為會用主機上的分割模型：** 不會。結果等同特徵貼邊。

---

## OpenRouter（免費視覺／輔助模型）

**識別碼：** `openrouter-free`  
**下拉顯示：** `[上網免付費] OpenRouter（免費視覺／輔助模型）（不規則遮罩）`  
**狀態：已提供**

### 用途

用 OpenAI 相容的 `chat/completions`（含影像）請視覺模型依分割類別名稱回傳缺陷框。預設端點是 OpenRouter `https://openrouter.ai/api/v1`，也可改成自訂 Base URL，例如 xAI、OpenAI 或自架服務。免付費與付費的差別只在建議模型清單；實際模型名稱由使用者在設定頁填寫。

模型只給框。有 SAM 權重時，用框提示產生遮罩；沒有 SAM 時，在框內跑既有特徵貼邊。結果一律是綠色草稿，必須按「接受草稿」才寫入標注。

### 設定

1. 點狀態列「AI 標註」，開啟設定。
2. 在「API 金鑰」填入金鑰。金鑰以 Windows DPAPI（目前使用者）加密，存在 `%LOCALAPPDATA%\VzAiStudio\cloud-vision-api-key.dpapi`。不會寫入工程檔、`ai-gateway-settings.json` 或 `studio.log`。
3. 確認 Base URL。預設 OpenRouter。
4. 填寫「免付費模型名稱」。建議清單只供參考。
5. 按「測試連線」。未填金鑰時，設定頁與預標對話框都會顯示「尚未設定 API 金鑰」，並可開啟設定頁。
6. 按「儲存並套用」。

### UI 步驟

1. 開啟分割標注工作區，按「AI 不規則預標」。
2. 選此來源。若尚未設定金鑰，畫面會顯示「尚未設定 API 金鑰」，並提供「開啟設定頁」。
3. 選目前這張、指定編號或隨機抽樣，按「開始產生不規則草稿」。
4. 這個工程第一次送圖前，會跳出同意對話框，寫明影像會送到哪個端點、可能受額度限制。同意後記錄在 `project.vzproj.json`。改了端點會再問一次。
5. 批次進行時可用停止，並顯示進度與預估剩餘時間。逾時會重試。HTTP 401、429 會顯示繁中錯誤。回應若有 token 用量，會寫在結果訊息裡。
6. 逐張「接受草稿」或「放棄草稿」。

### 限制

- 視覺模型不直接輸出像素遮罩。
- 解析失敗或超出原圖邊界的框會被忽略，並寫入日誌。
- 寬度不是 4 的倍數時，送出的 PNG 仍用實際寬度，不套 BMP stride。灰階圖以 1 通道 PNG 編碼。較大的圖會先縮圖，框座標再映射回原圖。
- 無網路或無金鑰時會提示，程式不應崩潰。
- 內網閘道不會代轉這條雲端請求。

---

## OpenRouter（付費進階模型）

**識別碼：** `openrouter-paid`  
**下拉顯示：** `[上網付費] OpenRouter（付費進階模型）（不規則遮罩）`  
**狀態：已提供**

流程與免付費相同。設定頁改填「付費模型名稱」。同意對話框會另外寫明呼叫可能產生費用，金額依供應商與所選模型計算。本程式沒有用量上限或預算開關。

---

## 批次自動標註流程

僅適用分割「AI 不規則預標」。

1. 開啟分割標注工作區。
2. 按頂部 AI 不規則預標圖示，開啟「AI 像素級不規則預標（支援批量選圖）」。
3. 選 AI 來源。對話框會顯示是否支援像素級不規則遮罩，以及該來源的用途說明。
4. 選影像範圍，三選一：
   - **1. 目前這張影像（單張即時產生不規則草稿）**
   - **2. 指定哪幾張（1-based 編號或範圍）**  
     格式例如 `1-10, 15, 22`。可用中文逗號、頓號、波浪號。編號從 1 起算，與圖庫清單順序一致。越界或格式錯誤會顯示紅字，不會開始。
   - **3. 隨機抽 N 張**  
     「抽取張數」須大於 0。預設勾選「只從『未標註』影像中抽取」與「優先挑疑似有缺陷的圖（避免把時間浪費在良品圖上）」。
5. 按「開始產生不規則草稿」。長時間作業列顯示「AI 自動標註」，可停止。已產生的草稿會保留。
6. 程式切到第一張成功的影像，畫布顯示預覽。
7. 用左側清單逐張審閱（有草稿的影像切過去會再顯示預覽）。
8. 每張分別「接受草稿」或「放棄草稿」。沒有「全部接受」。
9. 接受後用筆刷修正，按「保存」或「保存並下一張」。

「未標註」是依圖庫項目狀態文字是否含「未標」判斷。

同一時間只能有一件長時間作業。若已有作業在跑，會提示先等待或按「停止」。

對話框確認後，所選供應者會寫回 `ai-gateway-settings.json` 的 `SelectedProviderId`，下次開啟預設帶入。

---

## 審閱／接受／拒絕

草稿出現時，畫布上方藍框列顯示摘要，例如來源名稱、像素數、疑似度。

| 動作 | 按鈕 | 結果 |
|---|---|---|
| 接受 | 「接受草稿」 | 寫入缺陷圖層目前類別並存檔。之後可筆刷微調或 Ctrl+Z |
| 拒絕 | 「放棄草稿」 | 清掉預覽，狀態列顯示未更動原有標注 |
| 暫不決定 | 切到別張再切回 | 未接受且未放棄的草稿仍留在記憶體，直到接受、放棄或關閉工作區 |

畫布尚未載入、或處於保護舊遮罩的僅檢視狀態時，接受會提示未寫入標注。

SAM 的按鈕文字是「接受草稿」「捨棄草稿」（Esc），與 AI 預標的「放棄草稿」不同，不要按錯列。

---

## SAM 互動標註（相關，非自動標註目錄）

SAM 依使用者點的正點、負點或框產生遮罩草稿，不是對整庫自動跑模型。權重需自行放到 `%LOCALAPPDATA%\VzAiStudio\models\sam\`，不進 git。操作與裝置細節見 [`SAM_ANNOTATION.md`](SAM_ANNOTATION.md)。

要點：草稿須「接受草稿」才寫入；CPU 可跑；找不到權重時按鈕停用並顯示原因。

---

## 視覺語言模型候選框：本地端點、雲端相容端點、本機微調模型

這條路徑產出**檢測框**，不是分割遮罩，也不走 `AutoLabelProviderCatalog`。

### 用途

在視覺語言模型候選框節點，用類別提示詞請視覺語言模型或本機輕量模型提出候選框，供人工對照後再畫正式標注。

### 後端

在「推理與過濾」分頁，「後端」欄填：

- `OpenAiCompatible`：外部或本機 OpenAI-compatible 端點（Ollama／LM Studio／vLLM 等，或任何相容的雲端 URL）。
- `LocalLibTorchAdapter`：本機輕量視覺提示微調模型（LibTorch，**不是**大型 Qwen／VLM 權重）。可在有 GPU 或純 CPU 上訓練；CPU 強制 float32。

### 設定 OpenAI-compatible 端點

「VLM 端點」分頁：

1. Base URL，例如 `http://127.0.0.1:11434/v1`
2. 模型名稱，例如 `qwen2.5vl:7b`
3. 逾時秒數
4. API Key **環境變數名稱**，預設 `VZ_VLM_API_KEY`（填的是變數名，不是金鑰本身）
5. 按「保存端點設定」

設定存在 `%LOCALAPPDATA%\VzAiStudio\vlm-endpoint-settings.json`，只含 Base URL、模型名稱、逾時與環境變數名稱。金鑰從環境變數讀取，不寫入專案、不進版控。

若 Base URL 指向公網雲端，按「推理」會把目前影像以 PNG data URL 放進 chat completions 請求送出。

失敗時顯示錯誤，**不會產生假檢測框**。

### UI 操作步驟

1. 流程中加入並開啟視覺語言模型候選框節點。
2. 「類別提示詞」為各類別填提示詞，按「套用提示詞」。
3. 設好後端與端點。
4. 按「推理」。候選框出現在畫布，清單在「推理與過濾」。
5. 按「過濾重算」只重算分數／NMS／面積等，不重跑 API。
6. 用「自由框」把確認過的目標畫成正式標注，按「保存」。
7. 本機後端需先有標注，再於「本機微調」按「本機微調」或「中斷續訓」。

程式**沒有**「把候選框一鍵寫成標注」的按鈕。候選框不是訓練標注。

### 技術原理

`OpenAiCompatible` 時，`VlmOpenAiClient` 對 `{BaseUrl}/chat/completions`（若 URL 已含 `/v1` 則接 `/chat/completions`）POST 提示詞與影像。要求模型只回 JSON 陣列，欄位 `className, x, y, w, h, score, reason`。解析失敗即整次失敗。

---

## 綜合判定規則草稿（不是影像自動標註）

綜合判定可用離線中文規則產生器，或自訂 OpenAI-compatible 端點，依文字說明產生判定規則草稿。設定在使用者目錄 `judgment-llm-settings.json`，金鑰環境變數預設 `VZ_LLM_API_KEY`，只存變數名。這不會標註影像，也不在自動標註供應者清單內。

---

## 外部標註工具

X-AnyLabeling／ISAT 是資料夾來回，不是內建模型自動標註。見 [`EXTERNAL_LABELING.md`](EXTERNAL_LABELING.md)。

---

## 安全與隱私

- **本機分割模型、特徵貼邊、SAM：** 影像留在本機。
- **內網閘道：** 影像以 Base64 送到內網主機記憶體。主機不落碟，但區網若被監聽，HTTP 內容可被看到。閘道無驗證。只在信任的產線網段使用。
- **VLM `OpenAiCompatible`：** 若 URL 是雲端，客戶影像會離開本機。現場件、未公開缺陷、客戶名稱出現在圖面上時，預設不要用雲端。
- **OpenRouter 免付費／付費：** 同意後影像會送到設定的端點。金鑰以 DPAPI 加密，不進工程檔與 git。
- **建議：** 客戶影像優先用本機特徵貼邊、本機已訓練分割模型、SAM，或本機 VLM。雲端只在合約與資安允許時使用。
- 金鑰、現場影像、權重不要進 git。`.gitignore` 已排除常見影像副檔名與 `.env`。
- 說明書截圖只用合成圖，不含金鑰。

---

## CPU-only 行為

- 特徵貼邊與內網閘道預標：純 CPU，不需 `nvcuda.dll`。
- 內網 Server：預設不要求 GPU；可用 RAM 低於門檻則不啟動 Server，主程式繼續跑。
- 本機分割模型預標：跟隨硬體選擇。Auto 在無 CUDA 時改 CPU，見 [`CPU_ONLY_GUIDE.md`](CPU_ONLY_GUIDE.md)。
- SAM：無合格 CUDA 12.8／cuDNN 9 時 encoder 走 CPU。
- VLM 本機微調與推論：可 CPU，float32。
- 目錄中的 Ollama 供應者寫「需 VRAM／RAM 達標才允許啟動」，但該檢查未接到預標流程。

---

## 成本提醒

- 本機分割、特徵貼邊、SAM、內網特徵貼邊：無雲端 API 費用。電費與工時仍在。
- VLM 若指向付費雲端：每次「推理」都可能計費。本程式沒有預算上限。
- OpenRouter 付費預標：每次呼叫都可能計費。免付費項目仍受供應商額度規則限制。回應若提供 token 用量，結果訊息會列出。
- 批量預標很便宜不代表標注正確。人工審閱時間才是主要成本。

---

## 2026-12 自動標註模型選型與升級規劃

調查日期：**2026-12-30**。本節是規劃，前面各節記錄目前程式的實際行為。以下候選模型尚未接入 VzAiStudio；選型依據為公開資料，尚未在螺絲牙傷、紅鏽影像上實測。

### 現有實作（維持不變）

- **SAM：** 目前使用 MobileSAM、EfficientSAM（皆為 Apache-2.0），以 ONNX Runtime 執行分離的 encoder 與 decoder。預設由獨立的 `VzAiStudio.SamWorker`（CUDA 12.8）執行 encoder，失敗時退回行程內 CPU。詳見 [`SAM_ANNOTATION.md`](SAM_ANNOTATION.md)。
- **視覺語言模型：** 「視覺語言模型候選框」可透過 `VlmOpenAiClient` 連接本機 Ollama 的 `qwen2.5vl:7b`（Apache-2.0）。分割預標目錄中的「本機 Ollama 視覺模型」仍尚未接通。
- **隱私與標註：** 客戶影像預設不上雲。雲端預標沿用 `CloudPrelabelConsentStore`，依工程與端點分別記錄同意，變更端點會重新詢問。新模型的結果仍須人工審閱；內部標註格式不變，資料匯出沿用既有匯出功能。

### 授權原則（2026-12-30 更新）

VzAiStudio 以 AGPL-3.0 開源，僅於廠內自用，不商用、不對外交付。寬鬆授權、AGPL、非商用與研究授權的模型皆可評估與部署，但每個模型都必須明確記錄程式與權重的授權；日後若要對外，再重新調整。

目前程式中的 `SamWeightLocator.IsCommerciallyAllowed` 仍只接受 Apache-2.0、MIT、BSD-2-Clause、BSD-3-Clause，並拒絕含非商業條款的權重。接入其他授權的 SAM 模型時，需另行修改此檢查，並保留授權紀錄。

### SAM 系列

首選 **SAM 2.1 Hiera Large**，次選 **HQ-SAM 2 Large**。若需要較快的互動，可改用 SAM 2.1 Base+，速度仍不足時再考慮 EdgeTAM。

| 模型 | 授權（程式／權重） | 說明 |
|---|---|---|
| SAM 2.1 Hiera Large（首選） | Apache-2.0／Apache-2.0 | 224.4M 參數。沒有官方 ONNX，可用 [SAMExporter](https://github.com/vietanhdev/samexporter)（MIT）匯出 |
| HQ-SAM 2 Large（次選，beta） | Apache-2.0／Apache-2.0 | 224.7M 參數，主打精細邊界；架構與 SAM 2 相同，需自行調整並匯出 |
| SAM 3／SAM 3.1 | 自訂 [SAM License](https://github.com/facebookresearch/sam3/blob/main/LICENSE)，權重需向 Meta 申請 | SAM 3 為 848M 參數，支援文字、框、點提示；SAM 3.1 於 2026-03 發布。尚未確認能否在 RTX 2080 Ti 上執行 |
| EdgeTAM | Apache-2.0／Apache-2.0 | 輕量版，有[社群 ONNX](https://huggingface.co/onnx-community/EdgeTAM-ONNX) |
| EfficientTAM | Apache-2.0／Apache-2.0 | 輕量版，有 Ti、S 及 512×512 版本；未確認現成 ONNX |
| EfficientSAM3 | Hugging Face 標示 Apache-2.0 | 由 SAM 1／2／3 蒸餾而來，衍生權重是否受 SAM License 約束尚不確定 |
| EdgeSAM | S-Lab License 1.0（僅限非商業） | 9.6M 參數，提供官方分離式 ONNX，廠內可作為輕量候選評估 |

來源：[SAM 2](https://github.com/facebookresearch/sam2)、[SAM 2.1 Large 權重](https://huggingface.co/facebook/sam2.1-hiera-large)、[HQ-SAM 2](https://github.com/SysCV/sam-hq/blob/main/sam-hq2/README.md)、[SAM 3](https://github.com/facebookresearch/sam3)、[SAM 3.1](https://huggingface.co/facebook/sam3.1)、[EdgeTAM](https://github.com/facebookresearch/EdgeTAM)、[EfficientTAM](https://github.com/yformer/EfficientTAM)、[EdgeSAM](https://github.com/chongzhou96/EdgeSAM)。

整合要點：

- **微小缺陷：** SAM 2 的低解析遮罩為 256×256。以 782×582 原圖估算，一個遮罩格約對應原圖 3×2 像素，5 px 的重鏽容易失真。建議將框向外擴張後做局部裁切，放大送入模型，再把遮罩映射回原圖。這是依尺寸推算，仍待實測。[SAM 2 predictor](https://github.com/facebookresearch/sam2/blob/main/sam2/sam2_image_predictor.py)
- **C# 相容包裝：** 現有 `OnnxSamBackend.Encode` 只讀取 encoder 的第一個 float 輸出，而 SAM 2 encoder 輸出三個特徵，decoder 需要這三個輸入。建議自行匯出相容包裝，把三個特徵合併成單一張量，由 decoder 拆回，並沿用現有的輸入輸出名稱；另一種做法是讓 C# 支援多特徵。[SAMExporter 匯出程式](https://github.com/vietanhdev/samexporter/blob/main/samexporter/export_sam2.py)
- **座標與前處理：** SAMExporter 內部會把座標加 0.5 並補 padding 點，現有 `SamEngine` 也會將點座標加 0.5，需避免重複偏移。SAM 2 應設 `keepAspectRatio: false`；牙傷的單通道灰階圖要轉成模型需要的三通道輸入。
- **執行環境：** 沿用 ONNX Runtime 與 `VzAiStudio.SamWorker`，Python 只用在 repo 以外的環境匯出 ONNX。RTX 2080 Ti 使用 FP16 或 FP32，避開原生不支援的 BF16 與官方 [FlashAttention](https://github.com/Dao-AILab/flash-attention)。SAM 2 官方建議 Windows 使用 WSL，原生 Windows 匯出時可設 `SAM2_BUILD_CUDA=0` 略過 CUDA 擴充。[安裝說明](https://github.com/facebookresearch/sam2/blob/main/INSTALL.md)

### 本機 Ollama VLM（RTX 2080 Ti 11GB）

首選 **`qwen3-vl:8b-instruct`**，次選 **`qwen3.5:9b`**。下表大小是 Ollama 列出的檔案大小，實際顯示記憶體還需加上上下文、影像 token 與執行期開銷。

| 模型 | 授權 | Ollama tag 與大小 | 說明 |
|---|---|---|---|
| Qwen2.5-VL（現用） | 7B：Apache-2.0；3B：Qwen Research | `qwen2.5vl:7b` 6.0GB | 使用絕對像素座標 |
| Qwen3-VL（首選） | Apache-2.0（2B／4B／8B） | `qwen3-vl:8b-instruct` 6.2GB；顯示記憶體不足時用 `qwen3-vl:4b-instruct` 3.3GB | 必須明確指定 `instruct`；`qwen3-vl`（`latest`）、`4b`、`8b` 目前是 thinking 版。輸出 0–1000 相對座標，需換算成現有程式使用的像素座標 |
| Qwen3.5（次選） | Apache-2.0（4B／9B） | `qwen3.5:9b` 6.6–7.6GB；`qwen3.5:4b` 3.3–4.0GB | 預設開啟思考模式，用於標註時需關閉 thinking |
| Gemma 4 | Apache-2.0 | `gemma4:e2b` 4.6–7.5GB、`gemma4:e4b` 6.6–9.5GB、`gemma4:12b` 7.7–8.0GB | 支援物件檢測與指向 |
| Gemma 3 | 自訂 Gemma 條款 | `gemma3:4b` 3.4GB、`gemma3:12b` 8.2GB | 建議改用 Gemma 4 |
| MiniCPM-V 4.5／4.6 | Apache-2.0 | `minicpm-v4.5:8b` 6.1GB、`minicpm-v4.6:1b` 1.6GB | 4.6 模型卡未明確說明框輸出 |
| Molmo3（2026-12） | Apache-2.0 | `molmo3:4b` 4.5GB、`molmo3:8b` 7.4GB | 原生輸出點、分割遮罩與 3D 框；尚未確認能否透過 Ollama 文字介面取得 |
| InternVL3.5 | Apache-2.0 | Ollama 官方庫未找到，僅有社群 GGUF | 未確認社群版在 Ollama 下能否正常讀圖 |
| Qwen3.8-27B、Qwen4-35B-A3B | Apache-2.0 | `qwen3.8:27b` 18–19GB | 太大，不適合 11GB |

Qwen 系列也有自訂授權的型號（例如 Qwen3.8-Flash-Next），下載其他尺寸時需逐一確認。正式接入時，應依模型切換提示詞，並把各模型的座標換算成現有程式使用的像素座標。

來源：[Ollama Qwen3-VL](https://ollama.com/library/qwen3-vl/tags)、[Qwen3-VL 模型卡](https://huggingface.co/Qwen/Qwen3-VL-8B-Instruct)、[Qwen3-VL 座標說明](https://github.com/QwenLM/Qwen3-VL/blob/main/cookbooks/2d_grounding.ipynb)、[Ollama Qwen3.5](https://ollama.com/library/qwen3.5/tags)、[Qwen3.5 模型卡](https://huggingface.co/Qwen/Qwen3.5-9B)、[Gemma 4](https://huggingface.co/google/gemma-4-E4B-it)、[MiniCPM-V 4.5](https://huggingface.co/openbmb/MiniCPM-V-4_5)、[MiniCPM-V 4.6](https://huggingface.co/openbmb/MiniCPM-V-4.6)、[Molmo3](https://huggingface.co/allenai/Molmo3-8B)、[Ollama GPU 支援](https://docs.ollama.com/gpu)。

### 開放詞彙檢測

首選 **MM-Grounding-DINO**（先試 Base，必要時用 Large），次選 **YOLOE-26**。若 MM-Grounding-DINO 不易整合到 C#，改用 Grounding DINO 或 OWLv2。

| 模型 | 授權 | 說明 |
|---|---|---|
| [MM-Grounding-DINO](https://huggingface.co/openmmlab-community/mm_grounding_dino_tiny_o365v1_goldg) Tiny／Base／Large（首選） | Apache-2.0 | 有[社群 Tiny ONNX](https://huggingface.co/eyepop-ai/mm-grounding-dino-tiny-onnx)。部分權重的訓練資料含 Objects365；Objects365 網站標示該資料集僅供學術使用，需另行記錄 |
| [YOLOE／YOLOE-26](https://docs.ultralytics.com/models/yoloe)（次選） | [AGPL-3.0](https://github.com/ultralytics/ultralytics/blob/main/LICENSE) | 支援文字提示與視覺範例提示，直接輸出遮罩；可用已確認的牙傷、紅鏽樣本尋找相似缺陷。可將固定提示詞寫入權重後匯出 ONNX |
| [Grounding DINO](https://huggingface.co/IDEA-Research/grounding-dino-tiny) Tiny／Base | Apache-2.0 | 可在本機執行，有[社群 ONNX](https://huggingface.co/onnx-community/grounding-dino-tiny-ONNX) |
| [Grounding DINO 1.5／1.6](https://github.com/IDEA-Research/Grounding-DINO-1.5-API) | 雲端 API；僅範例程式為 Apache-2.0 | 需申請 API token |
| [Florence-2](https://huggingface.co/microsoft/Florence-2-large-ft) large／large-ft | MIT | 自迴歸輸出，C# 需實作 tokenizer 與解碼迴圈 |
| [OWLv2](https://huggingface.co/google/owlv2-base-patch16-ensemble) Base／Large | Apache-2.0 | 容易匯出的比較基準 |
| YOLO-World | [原版](https://github.com/AILab-CVC/YOLO-World) GPL-3.0；[Ultralytics 版](https://docs.ultralytics.com/models/yolo-world) AGPL-3.0 | v2 可匯出 ONNX |
| [LLMDet](https://github.com/iSEE-Laboratory/LLMDet) Swin-T／B／L | Apache-2.0 | 需自行匯出 ONNX |
| [WeDetect](https://github.com/WeChatCV/WeDetect) | GPL-3.0 | 2026-06 發布官方 ONNX 部署程式 |
| [OpusDet](https://github.com/Megvii-Algo-Team/OpusDet) | 程式 Apache-2.0；[權重](https://huggingface.co/Megvii-Algo-Team/OpusDet)在 Hugging Face 標示 other，詳情不明 | 其他候選 |
| [Rex-Omni](https://github.com/IDEA-Research/Rex-Omni/blob/main/LICENSE)、[LocateAnything-3B](https://huggingface.co/nvidia/LocateAnything-3B) | Rex-Omni：IDEA License 1.0；兩者皆限非商業／研究使用 | 廠內可評估 |

尚未找到這些模型在微小牙傷或紅鏽上可靠的公開零樣本數據，需用廠內影像確認。

### 雲端建議清單（2026-12）

2026-12-30 對照 [OpenRouter 公開清單](https://openrouter.ai/api/v1/models)，`src/VzAiStudio.Core/AutoLabeling/AutoLabelModels.cs` 中 `SuggestedFreeModels` 與 `SuggestedPaidModels` 的 5 個預設項目，有 4 個已不在清單上：

| 目前預設項目 | OpenRouter 公開清單 |
|---|---|
| `google/gemma-3-27b-it:free` | 未列出 |
| `meta-llama/llama-3.2-11b-vision-instruct:free` | 未列出 |
| `openai/gpt-4o-mini` | 仍列出 |
| `anthropic/claude-sonnet-4` | 未列出 |
| `x-ai/grok-2-vision-1212` | 未列出 |

建議改用以下清單。雲端首選 Gemini，次選 Claude Sonnet 5.6。本次文件更新未修改程式，設定頁目前仍顯示舊清單；實際使用前請再到 OpenRouter 確認模型名稱。

| 服務 | OpenRouter／模型名稱 | 授權或條款 | 說明 |
|---|---|---|---|
| Google Gemini（首選） | `google/gemini-helium`（一般用途）、`google/gemini-4-carbon`（高精度） | 專有雲端服務，依供應商條款 | [官方文件](https://ai.google.dev/gemini-api/docs/image-understanding)支援框與分割多邊形，使用 0–1000 座標 |
| Anthropic Claude（次選） | `anthropic/claude-sonnet-5.6` | 專有雲端服務，依供應商條款 | [可回傳像素框](https://platform.claude.com/docs/en/build-with-claude/vision-coordinates)；小目標建議先裁切 |
| OpenAI | `openai/gpt-6.3-astra`、`openai/gpt-6.2-sol`（較便宜） | 專有雲端服務，依供應商條款 | 可輸入影像，但[官方指出精確空間定位較弱](https://developers.openai.com/api/docs/guides/images-vision) |
| Grok | `x-ai/grok-4.7` | 專有雲端服務，依供應商條款 | [支援影像輸入](https://docs.x.ai/docs/models)；未確認專用定位能力 |
| Gemma 4（免費測試） | `google/gemma-4-31b-it:free`、`google/gemma-4-26b-a4b-it:free` | 模型權重 Apache-2.0；端點依 OpenRouter 與供應商條款 | 只用合成圖或可公開的測試影像 |
| [DINO-X API](https://github.com/IDEA-Research/DINO-X-API) | DINO-X、DINO-X Pro（DeepDataSpace） | 雲端 API，依供應商條款；範例程式 Apache-2.0 | 專用檢測 API，可回傳框與遮罩；需另寫轉接器，不能直接填入 OpenRouter 清單 |

**客戶影像預設不上雲。** 只有使用者明確選擇，且經 `CloudPrelabelConsentStore` 依工程與端點同意後，雲端預標才會送出影像。免費端點的資料使用政策尚未查證，**不可將客戶影像送到免費端點**。各雲端模型回傳的座標格式不同，需換算成現有程式使用的像素座標。

### 外部模型目錄配置

模型、權重與 Python 環境一律放在 repo 以外，不進 git。規劃如下：

```text
D:\Models\AutoLabel\
  README.md                    # 各模型來源、版本、程式與權重授權、SHA256
  SAM2.1\
    repo\
    weights\
    onnx\
      base_plus\               # encoder.onnx、decoder.onnx、sam.json
      large\                   # encoder.onnx、decoder.onnx、sam.json
  HQ-SAM2\
    repo\
    weights\
    onnx\large\
  MM-Grounding-DINO\
    repo\
    weights\
    onnx\
  YOLOE\
    repo\
    weights\
    onnx\
  Ollama\models\               # OLLAMA_MODELS 指向此目錄
  _envs\
    sam2\
    openvocab\
  _logs\
```

Windows 上以使用者環境變數設定 Ollama。先設定環境變數，再重新啟動 Ollama，之後下載模型：

```powershell
[Environment]::SetEnvironmentVariable("OLLAMA_MODELS", "D:\Models\AutoLabel\Ollama\models", "User")
# 結束並重新啟動 Ollama 後執行
ollama pull qwen3-vl:8b-instruct
```

變更 `OLLAMA_MODELS` 不會自動搬移原有的 Ollama 模型。若仍需使用現有的 `qwen2.5vl:7b`，請先將原有模型複製到新目錄。[Ollama FAQ](https://docs.ollama.com/faq)

SAM 目前只從一個目錄讀取模型。要讓 VzAiStudio 使用外部目錄，可將 `VZ_SAM_MODELS_DIR` 設為單一模型目錄，例如 `D:\Models\AutoLabel\SAM2.1\onnx\large`，再重新啟動 VzAiStudio。

### 整合與驗證順序

1. 先用同一批牙傷、紅鏽人工框，比較 SAM 2.1 Large 與 HQ-SAM 2 Large 的框轉遮罩品質和速度，分別測試整張圖與框外擴裁切，以現有 MobileSAM 為基準；其他模型先確認可執行。
2. SAM 沿用 ONNX Runtime，涉及 `Sam/OnnxSamBackend.cs`、`Core/Segmentation/Sam/SamEngine.cs`、`SamManifest.cs`、`SamManifestReader.cs` 與 `SamRuntime.cs`。
3. VLM 涉及 `VlmOpenAiClient.cs`、`CloudVisionPreLabelClient.cs`、`AutoLabelModels.cs` 與 `SegmentationPreLabelService.cs`；規劃將本機 Ollama 接到分割預標，再經 `ICloudBoxMaskRefiner` 轉成遮罩。
4. 開放詞彙檢測新增後端，接到 `AutoLabelProviderCatalog` 與 `SegmentationPreLabelService.GenerateDraftAsync`；可共用 ONNX Runtime，但需另寫 tokenizer 與後處理。
5. 所有新流程保留人工接受草稿的步驟，不改內部標註格式。

---

## 畫面（合成圖，無客戶影像、無金鑰）

供應者選擇：

![AI 不規則預標對話框：選擇供應者與批量範圍](images/autolabel/provider_select.png)

預標草稿（尚未寫入正式標注）：

![特徵貼邊預標草稿顯示於分割畫布](images/autolabel/prelabel_draft.png)

審閱列（接受或放棄）：

![草稿審閱：接受草稿與放棄草稿](images/autolabel/review_accept.png)

主機／連線設定（金鑰欄空白，預設端點 OpenRouter）：

![雲端預標設定，尚未設定 API 金鑰](images/autolabel/gateway_settings.png)

未填金鑰時按「測試連線」：

![測試連線提示尚未設定 API 金鑰](images/autolabel/cloud_test_no_key.png)

預標對話框選到雲端來源、尚未設定金鑰：

![預標對話框顯示尚未設定 API 金鑰並可開啟設定頁](images/autolabel/cloud_missing_key.png)

---

## 文件與程式不一致（僅記錄，本文件不改程式）

1. 本機 Ollama 分割預標仍尚未提供。選取後不會呼叫 Ollama。
2. 內網 Client 預標固定請主機跑特徵貼邊；主機也忽略請求中的其他 `ProviderId`，不會跑本機分割模型，也不代轉雲端。
3. `GET /api/providers` 有實作，但 App 預標流程沒有呼叫 `GetProvidersAsync`。
4. VLM 金鑰只存環境變數名稱。雲端預標金鑰改為 DPAPI，與 VLM 分開。
5. VLM 推理只顯示候選框，沒有寫回標注框的接受流程。
6. 綜合判定 LLM 說明寫金鑰可從「本機設定」讀取，實際 `TryLlmAsync` 只讀環境變數。
7. 設定對話框仍保留「由主機代轉雲端 API」的舊說明文字；目前雲端預標由本機直接呼叫設定的 Base URL。
