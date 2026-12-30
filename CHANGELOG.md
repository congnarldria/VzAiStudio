# 變更紀錄

本檔記錄已寫進程式與文件的變更。語氣維持工程筆記，不把規劃中的項目寫成已完成。

## 0.1.0.0

產品版號定為 0.1.0.0。`Version`、`AssemblyVersion`、`FileVersion`、`InformationalVersion` 由倉庫根目錄的 `Directory.Build.props` 統一設定。各 csproj 不再各自寫版號。`VzAiStudio.Runtime` 仍同時建置 `net472` 與 `net10.0`，沒有改 TargetFramework。

工作站標題列與關於畫面從組件讀取版號，顯示「VzAiStudio 0.1.0.0」。`studio.log` 啟動時寫入同一版號。

原生 `VzAiStudio.Native.dll` 先前沒有版本資源。這次補上 Windows 版本資源，數字同樣讀 `Directory.Build.props`。`vz_get_api_version` 仍是 C ABI 版本，與產品版號分開。`.vzmodel` 與專案檔的 `formatVersion` 仍是格式版本，沒有改成產品版號。

這一版工作站已包含的自動標註範圍如下。

- 本機已訓練分割模型可產生遮罩草稿。
- 本機特徵貼邊可在沒有模型時產生遮罩草稿。
- 內網閘道可接收影像。目前主機只跑特徵貼邊，不代轉雲端。
- OpenRouter 免付費與付費預標已接通。視覺模型只回傳框。有 SAM 權重時用框提示產生遮罩；沒有時在框內跑特徵貼邊。
- 草稿須人工按「接受草稿」才寫入標注。
- 本機 Ollama 分割預標尚未提供。

已知限制仍見 [`OVERVIEW.md`](OVERVIEW.md) 與 [`docs/AUTO_LABELING.md`](docs/AUTO_LABELING.md)。用已審閱標註微調視覺語言模型，以及在本地端做檢查或輔助判定，都還是規劃中、尚未實作。

公開文件改用描述性名稱：SAM 相關標註寫成「SAM 互動標註」，候選框工作區寫成「視覺語言模型候選框」。畫面按鈕文字這次沒有改。
