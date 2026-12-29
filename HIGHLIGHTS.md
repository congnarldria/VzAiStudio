# VzAiStudio 自動標註

語言： [繁體中文](HIGHLIGHTS.md) · [English](HIGHLIGHTS.en.md) · [日本語](HIGHLIGHTS.ja.md)

完整專案說明： [README.md](README.md)

分割標注最耗時的，往往是沿著刮傷、鏽斑、崩牙一筆一筆描邊。VzAiStudio 先幫你產生像素級遮罩草稿，人再審、再改，把大量描邊時間省下來。

草稿不會直接變成訓練標注。看過、按「接受草稿」、必要時用筆刷修正並保存之後，才能拿去訓練。

## 本地與付費雲端

| | 本地模型 | 付費雲端模型 |
|---|---|---|
| 費用 | 免費。用本機演算法或本專案已訓練權重。 | 使用者自備 API 金鑰，費用依雲端供應商與所選模型計算。 |
| 影像 | 不出這台電腦。 | 若端點在公網，影像會送出本機。客戶件請先確認合約與資安。 |
| 硬體 | CPU 也能跑。無可用 CUDA 時，Auto 會改走 CPU。 | 本機不必為雲端模型準備大顯存；仍需能連上網路。 |
| 目前實際能做的事 | **已接通：** 本機特徵貼邊預標（免訓練、純 CPU）、本機已訓練分割模型預標、內網閘道（主機目前只跑特徵貼邊）。SAM 可依點或框產生遮罩草稿。 | **分割自動預標的 OpenRouter 付費項尚未提供。** 下拉選得到，但不會呼叫雲端。VLM 檢測可另填 OpenAI-compatible 端點（含自備金鑰的雲端 URL）產生**候選框**，不會自動寫入標注框。 |

本地路徑適合現場件、不想讓影像離開產線的場合。雲端視覺模型的理解能力通常比較廣，但本倉庫目前沒有把付費雲端接到分割遮罩預標。細節與限制見 [`docs/AUTO_LABELING.md`](docs/AUTO_LABELING.md)。

## 從圖庫到上線

1. **匯入圖**：把影像匯入專案圖庫。
2. **自動預標**：開啟分割標注工作區，用「AI 不規則預標」對目前這張、指定編號或隨機抽樣產生遮罩草稿。
3. **人工審閱**：逐張看草稿，按「接受草稿」或「放棄草稿」，再用筆刷修正後保存。
4. **訓練**：用已審閱的標注訓練分割模型。之後可用同一套本機模型對新圖再預標。
5. **匯出單一 `.vzmodel`**：把整條流程的權重、視圖轉換與綜合判定打成一個檔。
6. **SDK 上線**：產線程式用 `VzAiStudio.Runtime` 載入該 `.vzmodel` 做推論。執行期不需 Python。

畫面使用合成圖，不含客戶影像與金鑰。

選擇供應者與預標範圍：

![選擇自動預標來源](docs/images/autolabel/provider_select.png)

預標草稿（尚未寫入正式標注）：

![畫布上的預標草稿](docs/images/autolabel/prelabel_draft.png)

審閱：接受或放棄草稿：

![接受草稿與放棄草稿](docs/images/autolabel/review_accept.png)

## 其他能力

- C# WPF 工作站，推論走 LibTorch 原生庫。
- 產品執行期不呼叫 Python。
- 「設定 → 硬體選擇」為 Auto 時，沒有可用 GPU 會自動改用 CPU。
- 兩段式流程：先定位工件，再對裁切區做缺陷分割，最後綜合判定。

推論速度只引用 [`docs/LATENCY.md`](docs/LATENCY.md) 已寫明的量測，不另估數字：

- 該文件所載環境為 Windows、CPU-only LibTorch、無 GPU。合成兩段流程、訓練輸入 96×96、8 張寬高皆不同的圖。預設方案（不補邊）在新尺寸第一次平均 **34.63 ms**、最大 **46.39 ms**；同尺寸第二次平均 **32.79 ms**、最大 **45.67 ms**。
- 同一文件的 FlowCli `bench --device cpu`：3 張不同尺寸、每張 2 次；預熱 26 次、898.1 ms；整體最大 **55.56 ms**；超過 1000 ms 的次數為 0。
- 文件也記載：先前在 RTX 2080 Ti 上兩個兩段式 `.vzmodel` 同時跑時，平均大約 43 ms，但單次最大曾到 1.15–1.27 秒。後續預設已關 cuDNN benchmark 與 JIT profiling。撰寫該文件的機器沒有 RTX 2080 Ti，CPU 數字不能代替現場 GPU 複驗。

## 快速開始

1. 安裝 .NET 10 SDK，並自行準備 LibTorch（可用 CPU 版）。
2. 建置：

```bat
dotnet build src\VzAiStudio.App\VzAiStudio.App.csproj -c Release
```

3. 啟動 `VzAiStudio.App`，新建專案並匯入影像。
4. **工具 → 分割**，選取該節點，再 **工具 → 開啟分割標注工作區**。
5. 按頂部「AI 不規則預標」。尚無模型時選「本機特徵貼邊預標（免訓練草稿）」。
6. 審閱草稿後再訓練、匯出 `.vzmodel`。

無顯卡說明：[`docs/CPU_ONLY_GUIDE.md`](docs/CPU_ONLY_GUIDE.md)。  
SDK：[`docs/SECONDARY_DEVELOPMENT.md`](docs/SECONDARY_DEVELOPMENT.md)。

## 文件

- 自動標註完整說明：[`docs/AUTO_LABELING.md`](docs/AUTO_LABELING.md)
- SAM 智能標注：[`docs/SAM_ANNOTATION.md`](docs/SAM_ANNOTATION.md)
- 本機說明頁：[`docs/help/index.html`](docs/help/index.html)
- 推論延遲：[`docs/LATENCY.md`](docs/LATENCY.md)
- 專案 README：[`README.md`](README.md)

請勿把現場影像、權重或 API 金鑰提交進 git。

## 授權

Copyright (C) 2026 仁杰 盧 (congnarldria)

本專案以 **GNU Affero General Public License v3.0（AGPL-3.0）** 釋出。完整條文見 [`LICENSE`](LICENSE)。第三方元件見 [`THIRD_PARTY_NOTICES`](THIRD_PARTY_NOTICES)。
